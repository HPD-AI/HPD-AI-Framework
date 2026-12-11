using HPD.Agent.Hosting.Data;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Threads;

/// <summary>
/// A thread's state folded from its events: the timeline of messages, turns' work and requests, the transcript, the
/// tools running, the requests waiting, the execution, the context usage, errors and extension state. Apply events with
/// <see cref="Apply"/>; <see cref="Changed"/> says what changed, by id.
/// </summary>
/// <remarks>
/// The projection is not thread-safe: apply events and read it on one thread (an <see cref="AgentThread"/> does both
/// on its dispatcher). Its objects are changed in place; copy what you keep (<see cref="ThreadMessage.Clone"/>).
/// Events of subagents' threads (<see cref="ThreadEventContext.Depth"/> above 0) go to <see cref="Children"/>, except
/// requests, which are kept here with the thread that asked, so they can be answered from one place.
/// Each event is applied to the timeline first, then to the extensions, so rows they write sit after what the event added.
/// </remarks>
public sealed class ThreadProjection
{
    private const string WorkCurrentId = "work:current";

    private readonly ThreadEventExtension[] _extensions;
    private readonly object?[] _extensionState;
    private readonly bool[] _extensionFaulted;
    private readonly ThreadChangeRecorder _recorder;
    private readonly List<ThreadTimelineItem> _timeline = [];
    private readonly Dictionary<string, ThreadTimelineItem> _items = new(StringComparer.Ordinal);
    private readonly List<ThreadWorkGroup> _workGroups = [];
    private readonly HashSet<ThreadWorkGroup> _working = [];
    private readonly List<ThreadMessage> _transcript = [];
    private readonly Dictionary<string, ThreadMessage> _transcriptById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(ThreadWorkGroup Work, ThreadAssistantDraftPart Part)>> _drafts = new(StringComparer.Ordinal);
    private readonly HashSet<ThreadMessage> _streaming = [];
    private readonly Dictionary<string, (ThreadWorkGroup Work, ThreadToolPart Part)> _toolParts = new(StringComparer.Ordinal);
    private readonly List<ToolCall> _activeTools = [];
    private readonly List<RuntimeRequest> _pending = [];
    private readonly Dictionary<string, RuntimeRequest> _requests = new(StringComparer.Ordinal);
    private readonly List<SubAgentInvocation> _subAgents = [];
    private readonly Dictionary<ThreadKey, ThreadProjection> _children = [];
    private readonly Dictionary<(string Key, string Id), ThreadExtensionRow> _extensionRows = [];
    private readonly Dictionary<string, string> _claims = new(StringComparer.Ordinal);
    private readonly List<ThreadProjection> _childOrder = [];
    private string? _currentTurnId;
    private string? _currentExecutionId;
    private ThreadExecutionView? _execution;
    private ContextUsageView? _contextUsage;
    private string? _error;
    private ThreadActivityState _activity = ThreadActivityState.Idle;
    private bool _activityDirty;
    private IReadOnlyList<ThreadErrorInfo>? _errors;
    private int _batchDepth;
    private long _version;
    private bool _flushing;

    /// <summary>Creates a projection.</summary>
    /// <param name="options">Its extensions.</param>
    /// <exception cref="ArgumentException">Two extensions have the same key.</exception>
    public ThreadProjection(ThreadProjectionOptions? options = null)
    {
        var extensions = (options ?? new ThreadProjectionOptions()).Extensions ?? [];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extension in extensions)
        {
            ArgumentNullException.ThrowIfNull(extension);
            if (!keys.Add(extension.Key))
                throw new ArgumentException($"Duplicate thread event extension '{extension.Key}'.", nameof(options));
        }
        _extensions = [.. extensions];
        _extensionState = _extensions.Select(static extension => extension.CreateInitial()).ToArray();
        _extensionFaulted = new bool[_extensions.Length];
        _recorder = new ThreadChangeRecorder();
    }

    private ThreadProjection(ThreadProjection parent, ThreadKey thread, int depth)
    {
        Parent = parent;
        Thread = thread;
        Depth = depth;
        _extensions = [];
        _extensionState = [];
        _extensionFaulted = [];
        _recorder = parent._recorder;
    }

    /// <summary>
    /// Raised after events were applied, once per <see cref="Apply"/> or per <see cref="BeginBatch"/> scope, with what
    /// changed. Raised by the thread's projection only; a subagent's changes come through it.
    /// </summary>
    public event Action<ThreadChangeSet>? Changed;

    /// <summary>Raised when an extension's reducer throws. The extension is disabled; its state stays as it was.</summary>
    public event Action<ThreadEventExtension, Exception>? ExtensionFaulted;

    /// <summary>Counts the notifications raised; it grows each time <see cref="Changed"/> is raised.</summary>
    public long Version => Root._version;

    /// <summary>The thread the projection shows, when known.</summary>
    public ThreadKey? Thread { get; set; }

    /// <summary>The projection of the thread this subagent's thread is beneath; null for the thread's own.</summary>
    public ThreadProjection? Parent { get; }

    /// <summary>0 for the thread's own projection, plus one for each subagent level beneath it.</summary>
    public int Depth { get; }

    /// <summary>The thread, when a snapshot carried it.</summary>
    public ThreadDto? ThreadInfo { get; private set; }

    /// <summary>The subagents' threads seen, in the order first seen.</summary>
    public IReadOnlyList<ThreadProjection> Children => _childOrder;

    /// <summary>Messages, work, requests and notices, in order.</summary>
    public IReadOnlyList<ThreadTimelineItem> Timeline => _timeline;

    /// <summary>Each turn's work, in order.</summary>
    public IReadOnlyList<ThreadWorkGroup> WorkGroups => _workGroups;

    /// <summary>The messages shown outside turns' work: user input, and each turn's reply once it finished.</summary>
    public IReadOnlyList<ThreadMessage> Transcript => _transcript;

    /// <summary>The tool calls running.</summary>
    public IReadOnlyList<ToolCall> ActiveTools => _activeTools;

    /// <summary>The requests waiting for an answer, the subagents' included, oldest first.</summary>
    public IReadOnlyList<RuntimeRequest> PendingRequests => _pending;

    /// <summary>The delegations to subagents, in the order started.</summary>
    public IReadOnlyList<SubAgentInvocation> SubAgentInvocations => _subAgents;

    /// <summary>The current or latest execution.</summary>
    public ThreadExecutionView? Execution => _execution;

    /// <summary>The tokens the latest turn used.</summary>
    public ContextUsageView? ContextUsage => _contextUsage;

    /// <summary>The thread's error: set by an error event or a failed turn or execution; cleared when work starts again.</summary>
    public string? Error => _error;

    /// <summary>The turn running, if any.</summary>
    public string? CurrentTurnId => _currentTurnId;

    /// <summary>The execution running, if any.</summary>
    public string? CurrentExecutionId => _currentExecutionId;

    /// <summary>What the thread is doing.</summary>
    public ThreadActivityState Activity
    {
        get
        {
            if (_activityDirty)
            {
                _activity = ComputeActivity();
                _activityDirty = false;
            }
            return _activity;
        }
    }

    /// <summary>
    /// Whether text can be sent: while the agent runs (the message joins the running turn), but not while a request
    /// waits for an answer or the thread is in error.
    /// </summary>
    public bool CanSend => Activity.Status != ThreadActivityStatus.Requesting && _error is null;

    /// <summary>Whether text can be sent, and why not.</summary>
    public TextSubmissionState TextSubmission
    {
        get
        {
            if (_error is not null)
                return new TextSubmissionState(false, TextSubmissionBlockedReason.Error);
            if (_pending.Count > 0)
                return new TextSubmissionState(false, TextSubmissionBlockedReason.RuntimeRequest);
            return CanSend
                ? new TextSubmissionState(true, null)
                : new TextSubmissionState(false, TextSubmissionBlockedReason.NotSendable);
        }
    }

    /// <summary>The errors of the execution, turns, tool calls and the thread, for an error list.</summary>
    public IReadOnlyList<ThreadErrorInfo> Errors => _errors ??= ThreadSelectors.CollectErrors(this);

    private ThreadProjection Root => Parent?.Root ?? this;

    /// <summary>The state an extension keeps.</summary>
    /// <param name="extension">The extension, as added to the projection.</param>
    /// <exception cref="KeyNotFoundException">The extension is not in the projection.</exception>
    public TState GetExtensionState<TState>(ThreadEventExtension<TState> extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        return GetExtensionState<TState>(extension.Key);
    }

    /// <summary>The state <paramref name="extension"/> keeps, matched by instance.</summary>
    /// <param name="extension">The extension, as added to the projection.</param>
    /// <exception cref="KeyNotFoundException">The extension is not in the projection.</exception>
    public TState GetState<TState>(ThreadEventExtension<TState> extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var root = Root;
        var index = Array.IndexOf(root._extensions, extension);
        if (index < 0)
            throw new KeyNotFoundException($"The thread event extension '{extension.Key}' is not in this projection.");
        return (TState)root._extensionState[index]!;
    }

    /// <summary>The state the extension with <paramref name="key"/> keeps.</summary>
    /// <param name="key">The extension's key.</param>
    /// <exception cref="KeyNotFoundException">No extension has the key.</exception>
    /// <exception cref="InvalidCastException">The state is not a <typeparamref name="TState"/>.</exception>
    public TState GetExtensionState<TState>(string key)
    {
        if (!TryGetExtensionState<TState>(key, out var state))
            throw new KeyNotFoundException($"No thread event extension '{key}' keeps a {typeof(TState).Name}.");
        return state;
    }

    /// <summary>Reads the state the extension with <paramref name="key"/> keeps.</summary>
    /// <param name="key">The extension's key.</param>
    /// <param name="state">The state.</param>
    /// <returns>Whether an extension has the key and keeps a <typeparamref name="TState"/>.</returns>
    public bool TryGetExtensionState<TState>(string key, out TState state)
    {
        var root = Root;
        for (var index = 0; index < root._extensions.Length; index++)
        {
            if (root._extensions[index].Key == key && root._extensionState[index] is TState value)
            {
                state = value;
                return true;
            }
            if (root._extensions[index].Key == key && root._extensionState[index] is null && default(TState) is null)
            {
                state = default!;
                return true;
            }
        }
        state = default!;
        return false;
    }

    /// <summary>Finds a timeline item by id.</summary>
    /// <param name="itemId">The item's id.</param>
    public ThreadTimelineItem? FindItem(string itemId) => _items.GetValueOrDefault(itemId);

    /// <summary>Finds a request by id, pending or not.</summary>
    /// <param name="requestId">The request's id.</param>
    public RuntimeRequest? FindRequest(string requestId) => Root._requests.GetValueOrDefault(requestId);

    /// <summary>Finds a transcript message by id.</summary>
    /// <param name="messageId">The message's id.</param>
    public ThreadMessage? FindMessage(string messageId) => _transcriptById.GetValueOrDefault(messageId);

    /// <summary>
    /// Holds <see cref="Changed"/> until the returned scope is disposed, so changes from many events are raised as one
    /// set. Scopes nest.
    /// </summary>
    public IDisposable BeginBatch()
    {
        var root = Root;
        root._batchDepth++;
        return new BatchScope(root);
    }

    /// <summary>Applies one event.</summary>
    /// <param name="event">The event.</param>
    /// <param name="context">Where it came from; null for a live event of this thread.</param>
    public void Apply(AgentEvent @event, ThreadEventContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(@event);
        context ??= ThreadEventContext.Live;
        using var batch = BeginBatch();
        ThreadProjection? owner = null;
        if (context.Depth > 0 && Parent is null && IsRequestEvent(@event))
            ApplyRequest(@event, context);
        else if (context.Depth > 0 && Parent is null && ChildFor(@event, context) is { } child)
            (owner = child).ApplyCore(@event, context);
        else
            (owner = this).ApplyCore(@event, context);
        ApplyExtensions(@event, context, owner);
    }

    /// <summary>
    /// Starts again from <paramref name="snapshot"/>: its events are applied as if live, then its pending requests and
    /// its execution. Raises one <see cref="ThreadChangeKind.Reset"/>.
    /// </summary>
    /// <param name="snapshot">The thread's history and state.</param>
    public void Rehydrate(ThreadSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var batch = BeginBatch();
        ResetState(keepExtensionState: false);
        ThreadInfo = snapshot.Thread;
        var execution = SelectExecution(snapshot.ActiveExecution, snapshot.Executions);
        _execution = execution;
        _currentExecutionId = execution?.Status == ThreadExecutionViewStatus.Active ? execution.ThreadExecutionId : null;
        _error = execution?.Status == ThreadExecutionViewStatus.Failed ? execution.ErrorMessage ?? "Thread execution failed" : null;

        foreach (var item in snapshot.Events)
        {
            Apply(item.Event, new ThreadEventContext
            {
                Phase = ThreadEventPhase.Rehydrate,
                Thread = item.Thread,
                Depth = item.Depth
            });
        }
        if (snapshot.PendingRequests is { } pending)
            RestorePending(pending, ThreadEventPhase.Rehydrate, reconcile: true);

        if (SelectExecution(snapshot.ActiveExecution, snapshot.Executions) is { } replayed)
        {
            _execution = replayed;
            if (replayed.Status == ThreadExecutionViewStatus.Active)
                _currentExecutionId ??= replayed.ThreadExecutionId;
            if (replayed.Status == ThreadExecutionViewStatus.Failed)
                _error = replayed.ErrorMessage ?? "Thread execution failed";
        }
        MarkActivity();
        _recorder.Flag(ThreadStateChanges.Execution | ThreadStateChanges.Errors);
        _recorder.Reset(this);
    }

    /// <summary>
    /// Applies a thread's state read while observing: its running execution, and its pending requests. With
    /// <paramref name="reconcile"/>, a request this projection holds as pending that the state does not list ends as
    /// <see cref="RuntimeRequestStatus.Ended"/>.
    /// </summary>
    /// <param name="state">The thread's state.</param>
    /// <param name="reconcile">Whether requests the state does not list are no longer pending.</param>
    public void ApplyState(ThreadRuntimeStateDto state, bool reconcile = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var batch = BeginBatch();
        if (state.ActiveExecution is { } active)
        {
            var view = ThreadExecutionView.From(active);
            if (_execution != view)
            {
                _execution = view;
                if (view.Status == ThreadExecutionViewStatus.Active)
                    _currentExecutionId ??= view.ThreadExecutionId;
                _recorder.Flag(ThreadStateChanges.Execution);
                MarkActivity();
            }
        }
        else if (reconcile && _execution is { Status: ThreadExecutionViewStatus.Active } running)
        {
            // The state says nothing runs: the execution ended without its end being seen.
            _execution = running with { Status = ThreadExecutionViewStatus.Interrupted };
            _currentExecutionId = null;
            _recorder.Flag(ThreadStateChanges.Execution);
            MarkActivity();
        }
        RestorePending(state.PendingRequests, ThreadEventPhase.Replay, reconcile);
    }

    /// <summary>Clears <see cref="Error"/>.</summary>
    public void ClearError()
    {
        if (_error is null)
            return;
        using var batch = BeginBatch();
        _error = null;
        _recorder.Flag(ThreadStateChanges.Errors);
        MarkActivity();
    }

    /// <summary>Starts again empty, extension state included. Raises one <see cref="ThreadChangeKind.Reset"/>.</summary>
    public void Reset()
    {
        using var batch = BeginBatch();
        ResetState(keepExtensionState: false);
        _recorder.Reset(this);
    }

    /// <summary>
    /// Shows a user message sent from this client before the runtime confirms it. The runtime's message replaces it,
    /// matched by <paramref name="clientInputId"/> or by its text.
    /// </summary>
    /// <param name="clientInputId">The id the input was sent with.</param>
    /// <param name="contents">The message's content.</param>
    /// <param name="additionalProperties">Application data sent with the message.</param>
    /// <param name="authorName">Who sent it.</param>
    /// <returns>The message.</returns>
    public ThreadMessage AddOptimisticUserMessage(
        string clientInputId,
        IEnumerable<AIContent> contents,
        AdditionalPropertiesDictionary? additionalProperties = null,
        string? authorName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientInputId);
        ArgumentNullException.ThrowIfNull(contents);
        using var batch = BeginBatch();
        var message = new ThreadMessage("optimistic:user:" + clientInputId, "user")
        {
            Placement = MessagePlacement.Optimistic,
            ClientInputId = clientInputId,
            Source = AgentMessageSource.UserInput,
            Visibility = AgentMessageVisibility.Transcript,
            Persistence = AgentMessagePersistence.ThreadHistory,
            AdditionalProperties = additionalProperties,
            AuthorName = authorName,
            Timestamp = DateTimeOffset.UtcNow,
            TurnId = _currentTurnId,
            ExecutionId = _currentExecutionId ?? _execution?.ThreadExecutionId
        };
        foreach (var content in contents)
        {
            if (content is TextContent text)
                message.AppendText(text.Text ?? string.Empty);
            else
                message.AddContent(content);
        }
        PutTranscriptMessage(message);
        return message;
    }

    /// <summary>Removes an optimistic message whose input was not accepted.</summary>
    /// <param name="clientInputId">The id the input was sent with.</param>
    /// <returns>Whether it was still shown.</returns>
    public bool RemoveOptimisticUserMessage(string clientInputId)
    {
        var message = _transcript.Find(candidate =>
            candidate.Placement == MessagePlacement.Optimistic && candidate.ClientInputId == clientInputId);
        if (message is null)
            return false;
        using var batch = BeginBatch();
        _transcript.Remove(message);
        _transcriptById.Remove(message.Id);
        SetStreaming(message, false);
        RemoveItem("message:" + message.Id);
        return true;
    }

    private void ApplyCore(AgentEvent @event, ThreadEventContext context)
    {
        switch (@event)
        {
            case ContentAddedEvent content:
                OnContentAdded(content);
                break;
            case UserMessageEvent user:
                OnUserMessage(user);
                break;
            case TextMessageStartEvent start:
                StartMessage(start, start.MessageId, start.Role, start.Source, start.Visibility, start.Persistence,
                    start.ClientInputId, start.AuthorName, start.AdditionalProperties, start.CreatedAt, streaming: true,
                    replaceExisting: true);
                break;
            case TextDeltaEvent delta:
                OnTextDelta(delta.MessageId, delta.Text, delta.ThreadSequenceNumber > 0);
                break;
            case TextMessageEndEvent end:
                EndMessage(end.MessageId);
                break;
            case ThreadMessageReplacedEvent replaced:
                OnMessageReplaced(replaced);
                break;
            case ReasoningMessageStartEvent start:
                OnReasoning(start, start.MessageId, null, committed: false, starting: true);
                break;
            case ReasoningDeltaEvent delta:
                OnReasoning(delta, delta.MessageId, delta.Text, delta.ThreadSequenceNumber > 0, starting: false);
                break;
            case ReasoningMessageEndEvent end:
                OnReasoningEnd(end.MessageId);
                break;
            case ToolCallStartEvent start:
                OnToolCallStart(start);
                break;
            case ToolCallArgsEvent args:
                OnToolCallArgs(args.CallId, args.ArgsJson);
                break;
            case ToolCallResultEvent result:
                OnToolCallResult(result);
                break;
            case ToolCallEndEvent end:
                OnToolCallEnd(end);
                break;
            case MessageTurnStartedEvent started:
                StartWorkGroup(new Ctx(started.MessageTurnId, _currentExecutionId,
                    Sequence(started), started.Timestamp), started.AgentName, started.Timestamp);
                break;
            case AgentTurnFinishedEvent finished:
                RecordAgentTurnUsage(finished.Usage, finished.Timestamp);
                break;
            case MessageTurnFinishedEvent finished:
                FinishWorkGroup(finished.MessageTurnId, ThreadWorkStatus.Worked, finished.Timestamp, null,
                    AggregateUsage(finished.Usage));
                _currentTurnId = null;
                MarkActivity();
                break;
            case MessageTurnErrorEvent error:
            {
                // A turn ended by a stop carries its cancellation: it was stopped, not failed, and blocks nothing.
                var cancelled = error.Cancellation is not null;
                FinishWorkGroup(
                    _currentTurnId ?? (string.IsNullOrEmpty(error.MessageTurnId) ? null : error.MessageTurnId),
                    cancelled ? ThreadWorkStatus.Cancelled : ThreadWorkStatus.Failed,
                    error.Timestamp,
                    cancelled ? null : error.ErrorMessage,
                    AggregateUsage(error.Usage));
                if (!cancelled)
                    SetError(error.ErrorMessage);
                MarkActivity();
                break;
            }
            case ThreadExecutionStartedEvent started:
                _execution = new ThreadExecutionView(started.ThreadExecutionId, started.AgentId, ThreadExecutionViewStatus.Active,
                    started.StartedAt);
                _currentExecutionId = started.ThreadExecutionId;
                SetError(null);
                _recorder.Flag(ThreadStateChanges.Execution);
                MarkActivity();
                break;
            case ThreadExecutionFinishedEvent finished:
                OnExecutionFinished(finished);
                break;
            case SubAgentInvocationStartedEvent started:
                PutSubAgent(new SubAgentInvocation(started.InvocationId, SubAgentInvocationStatus.Active, started.ParentToolCallId,
                    started.ChildAgentId, started.ChildSessionId, started.ChildThreadId, started.RoleName, started.Mode,
                    StartedAt: started.Timestamp));
                break;
            case SubAgentInvocationCompletedEvent completed:
                CompleteSubAgent(completed.InvocationId, invocation => invocation with
                {
                    Status = SubAgentInvocationStatus.Completed,
                    Summary = completed.Summary,
                    CompletedAt = completed.Timestamp
                });
                break;
            case SubAgentInvocationFailedEvent failed:
                CompleteSubAgent(failed.InvocationId, invocation => invocation with
                {
                    Status = SubAgentInvocationStatus.Failed,
                    ErrorType = failed.ErrorType,
                    ErrorMessage = failed.Message,
                    CompletedAt = failed.Timestamp
                });
                break;
            case SubAgentInvocationCancelledEvent cancelled:
                CompleteSubAgent(cancelled.InvocationId, invocation => invocation with
                {
                    Status = SubAgentInvocationStatus.Cancelled,
                    ErrorMessage = cancelled.Reason,
                    CompletedAt = cancelled.Timestamp
                });
                break;
            case ThreadHistoryCompactionCheckpointEvent compaction:
                OnCompaction(compaction);
                break;
            default:
                if (IsRequestEvent(@event))
                    Root.ApplyRequest(@event, context);
                else if (@event is IErrorEvent error)
                {
                    SetError(error.ErrorMessage);
                    MarkActivity();
                }
                break;
        }
    }

    // ---------------------------------------------------------------- extensions and children

    // Runs after the event was applied, so a row an extension writes goes after what the event added. The owner is the
    // projection the event went to; null when not known yet (a subagent's request, kept here).
    private void ApplyExtensions(AgentEvent @event, ThreadEventContext context, ThreadProjection? owner)
    {
        ThreadExtensionItems? writer = null;
        ThreadEventContext? reduceContext = null;
        for (var index = 0; index < _extensions.Length; index++)
        {
            if (_extensionFaulted[index])
                continue;
            var extension = _extensions[index];
            ThreadExtensionItems.Write[] writes;
            try
            {
                if (!extension.MatchesEvent(@event))
                    continue;
                writer ??= new ThreadExtensionItems();
                reduceContext ??= context with { Writer = writer };
                writer.Begin(extension.Key);
                object? after;
                try
                {
                    after = extension.ReduceState(_extensionState[index], @event, reduceContext);
                    writes = writer.End(keep: true);
                }
                catch
                {
                    writer.End(keep: false);
                    throw;
                }
                // State changed in place returns the same instance: a reducer that ran may have changed it.
                _extensionState[index] = after;
                _recorder.Flag(ThreadStateChanges.Extensions);
            }
            catch (Exception exception)
            {
                _extensionFaulted[index] = true;
                ExtensionFaulted?.Invoke(extension, exception);
                continue;
            }
            if (writes.Length == 0)
                continue;
            owner ??= context.Depth > 0 && Parent is null ? ChildFor(@event, context) ?? this : this;
            foreach (var write in writes)
            {
                switch (write.Kind)
                {
                    case ThreadExtensionItems.WriteKind.Upsert:
                        owner.UpsertExtensionRow(write.Key, write.Id, write.Payload!, @event, context);
                        break;
                    case ThreadExtensionItems.WriteKind.Remove:
                        owner.RemoveExtensionRow(write.Key, write.Id);
                        break;
                    case ThreadExtensionItems.WriteKind.Claim:
                        Claim(write.Key, write.Id);
                        break;
                }
            }
        }
    }

    private void UpsertExtensionRow(string key, string id, object payload, AgentEvent @event, ThreadEventContext context)
    {
        if (_extensionRows.TryGetValue((key, id), out var row) && IsPlaced(row))
        {
            row.Payload = payload;
            row.Version++;
            if (row is { Work: { } owner, Part: { } placed })
                _recorder.Add(new ThreadChange(ThreadChangeKind.PartUpdated, this, WorkItemId(owner), placed.Id));
            else
                _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, row.ItemId));
            return;
        }

        var created = CreateContext(@event);
        row = new ThreadExtensionRow(key, id, payload, context.Thread ?? Thread, context.Depth, created.TurnId, created.ExecutionId);
        _extensionRows[(key, id)] = row;
        // Into the running turn's work, when a turn runs; otherwise onto the timeline.
        if (FindWorkGroup(created.TurnId) is { Status: ThreadWorkStatus.Working } work)
        {
            var part = new ThreadExtensionPart(row);
            row.Work = work;
            row.Part = part;
            work.PartList.Add(part);
            _recorder.Add(new ThreadChange(ThreadChangeKind.PartAdded, this, WorkItemId(work), part.Id));
        }
        else
        {
            var item = new ThreadExtensionItem(row);
            row.Item = item;
            UpsertItem(item);
        }
    }

    private void RemoveExtensionRow(string key, string id)
    {
        if (!_extensionRows.Remove((key, id), out var row) || !IsPlaced(row))
            return;
        if (row is { Work: { } work, Part: { } part })
        {
            work.PartList.Remove(part);
            _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, WorkItemId(work)));
        }
        else
        {
            RemoveItem(row.ItemId);
        }
    }

    // Whether the row is still where it was put: a turn read again from its start drops its parts.
    private bool IsPlaced(ThreadExtensionRow row)
        => row is { Work: { } work, Part: { } part }
            ? _workGroups.Contains(work) && work.PartList.Contains(part)
            : row.Item is { } item && _items.TryGetValue(item.Id, out var current) && ReferenceEquals(current, item);

    // A claim is kept by the thread's projection, so it reaches a call in any subagent's thread, and one made before the
    // call started applies when it does.
    private void Claim(string key, string callId)
    {
        var root = Root;
        if (!root._claims.TryAdd(callId, key))
            return;
        foreach (var projection in root._childOrder.Prepend(root))
        {
            if (projection._toolParts.TryGetValue(callId, out var located) && located.Part.Tool.ClaimedBy is null)
            {
                located.Part.Tool.ClaimedBy = key;
                projection._recorder.Add(new ThreadChange(ThreadChangeKind.PartUpdated, projection,
                    WorkItemId(located.Work), located.Part.Id));
            }
            foreach (var tool in projection._activeTools)
            {
                if (tool.CallId == callId)
                    tool.ClaimedBy ??= key;
            }
        }
    }

    private ThreadProjection? ChildFor(AgentEvent @event, ThreadEventContext context)
    {
        var thread = context.Thread ??
            (!string.IsNullOrWhiteSpace(@event.SessionId) && !string.IsNullOrWhiteSpace(@event.ThreadId)
                ? new ThreadKey(@event.SessionId, @event.ThreadId)
                : (ThreadKey?)null);
        if (thread is not { } key || key == Thread)
            return null;
        if (!_children.TryGetValue(key, out var child))
        {
            child = new ThreadProjection(this, key, context.Depth);
            _children[key] = child;
            _childOrder.Add(child);
        }
        _recorder.Flag(ThreadStateChanges.Children);
        return child;
    }

    // ---------------------------------------------------------------- messages

    private void OnUserMessage(UserMessageEvent user)
    {
        var optimistic = _transcript.Find(message => message.Placement == MessagePlacement.Optimistic &&
            message.Role == "user" && message.Text == user.Text);
        StartMessage(user, user.MessageId, "user", AgentMessageSource.UserInput, AgentMessageVisibility.Transcript,
            AgentMessagePersistence.ThreadHistory, optimistic?.ClientInputId, user.AuthorName, null, null, streaming: false,
            replaceExisting: false);
        AppendUniqueText(user.MessageId, user.Text);
        EndMessage(user.MessageId);
    }

    private void OnContentAdded(ContentAddedEvent added)
    {
        if (!MessageExists(added.MessageId))
        {
            StartMessage(added, added.MessageId, added.Role, added.Source, added.Visibility, added.Persistence,
                added.ClientInputId, added.AuthorName, added.AdditionalProperties, added.CreatedAt, streaming: false,
                replaceExisting: false);
        }
        switch (added.Content)
        {
            case TextContent text:
                AppendUniqueText(added.MessageId, text.Text ?? string.Empty);
                break;
            case TextReasoningContent reasoning:
                if (!string.IsNullOrEmpty(reasoning.Text))
                {
                    ForEachMessage(added.MessageId, (message, work, part) =>
                    {
                        var current = message.Reasoning ?? string.Empty;
                        message.Reasoning = AppendUnique(current, reasoning.Text);
                        message.IsThinking = false;
                        MessageChanged(message, work, part);
                    });
                }
                break;
            case { } content:
                ForEachMessage(added.MessageId, (message, work, part) =>
                {
                    message.AddContent(content);
                    MessageChanged(message, work, part);
                });
                break;
        }
    }

    private void StartMessage(
        AgentEvent @event,
        string messageId,
        string role,
        AgentMessageSource source,
        AgentMessageVisibility visibility,
        AgentMessagePersistence persistence,
        string? clientInputId,
        string? authorName,
        AdditionalPropertiesDictionary? additionalProperties,
        DateTimeOffset? createdAt,
        bool streaming,
        bool replaceExisting)
    {
        if (!replaceExisting && MessageExists(messageId))
            return;
        if (visibility == AgentMessageVisibility.Hidden)
            return;

        var context = CreateContext(@event);
        var placement = source == AgentMessageSource.AssistantOutput && context.TurnId is not null
            ? MessagePlacement.Work
            : MessagePlacement.Transcript;
        var message = new ThreadMessage(messageId, string.IsNullOrWhiteSpace(role) ? "assistant" : role.ToLowerInvariant())
        {
            Source = source,
            Visibility = visibility,
            Persistence = persistence,
            ClientInputId = clientInputId,
            AuthorName = authorName,
            AdditionalProperties = additionalProperties,
            Timestamp = createdAt ?? @event.Timestamp,
            TurnId = context.TurnId,
            ExecutionId = context.ExecutionId,
            SequenceNumber = context.Sequence,
            Placement = placement
        };

        if (placement == MessagePlacement.Transcript)
        {
            if (_transcriptById.TryGetValue(messageId, out var existing))
            {
                // Started again (read again from its start after a reconnect): its text comes again.
                existing.SetText(string.Empty);
                existing.SetContents([]);
                existing.Reasoning = null;
                existing.HasUncommittedText = false;
                existing.IsThinking = false;
                SetStreaming(existing, streaming);
                MessageChanged(existing, null, null);
            }
            else
            {
                SetStreaming(message, streaming);
                PutTranscriptMessage(message);
            }
        }
        else
        {
            var work = FindWorkGroup(context.TurnId);
            if (work?.FindPart("draft:" + messageId) is ThreadAssistantDraftPart { Message: var draft })
            {
                draft.SetText(string.Empty);
                draft.SetContents([]);
                draft.HasUncommittedText = false;
                draft.IsThinking = false;
                SetStreaming(draft, streaming);
                PutWorkPart(context, work.FindPart("draft:" + messageId)!);
            }
            else
            {
                SetStreaming(message, streaming);
                var part = new ThreadAssistantDraftPart("draft:" + messageId, message);
                var owner = PutWorkPart(context, part);
                if (!_drafts.TryGetValue(messageId, out var list))
                    _drafts[messageId] = list = [];
                list.Add((owner, part));
            }
        }
        SetError(null);
        MarkActivity();
    }

    private void PutTranscriptMessage(ThreadMessage message)
    {
        if (message.ClientInputId is { } clientInputId)
        {
            var optimistic = _transcript.Find(item => item.ClientInputId == clientInputId &&
                item.Placement == MessagePlacement.Optimistic && item.Id != message.Id);
            if (optimistic is not null)
            {
                if (message.Placement != MessagePlacement.Optimistic)
                    message.Placement = MessagePlacement.Transcript;
                var index = _transcript.IndexOf(optimistic);
                _transcript[index] = message;
                _transcriptById.Remove(optimistic.Id);
                _transcriptById[message.Id] = message;
                SetStreaming(optimistic, false);
                var previousId = "message:" + optimistic.Id;
                if (_items.Remove(previousId, out var item) && item is ThreadMessageItem messageItem)
                {
                    messageItem.Message = message;
                    messageItem.Id = "message:" + message.Id;
                    _items[messageItem.Id] = messageItem;
                    _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, messageItem.Id, PreviousItemId: previousId));
                }
                else
                {
                    UpsertItem(new ThreadMessageItem(message));
                }
                return;
            }
        }

        if (_transcriptById.TryGetValue(message.Id, out var existing))
        {
            _transcript[_transcript.IndexOf(existing)] = message;
            _transcriptById[message.Id] = message;
        }
        else
        {
            _transcript.Add(message);
            _transcriptById[message.Id] = message;
        }
        UpsertItem(new ThreadMessageItem(message));
    }

    private void OnTextDelta(string messageId, string text, bool committed)
    {
        if (text.Length == 0)
            return;
        ForEachMessage(messageId, (message, work, part) =>
        {
            if (committed && message.HasUncommittedText)
            {
                // The stored text after live text read before a reconnect: it is the message whole.
                message.HasUncommittedText = false;
                var shown = message.Text;
                if (text.StartsWith(shown, StringComparison.Ordinal))
                {
                    var rest = text[shown.Length..];
                    message.AppendText(rest);
                    TextAppended(message, work, part, rest);
                }
                else
                {
                    message.SetText(text);
                    MessageChanged(message, work, part);
                }
                return;
            }
            if (!committed)
                message.HasUncommittedText = true;
            message.AppendText(text);
            TextAppended(message, work, part, text);
        });
        MarkActivity();
    }

    private void AppendUniqueText(string messageId, string text)
    {
        if (text.Length == 0)
            return;
        ForEachMessage(messageId, (message, work, part) =>
        {
            if (message.TextLength > 0 && message.TextEndsWith(text))
                return;
            message.AppendText(text);
            TextAppended(message, work, part, text);
        });
        MarkActivity();
    }

    private void EndMessage(string messageId)
    {
        ForEachMessage(messageId, (message, work, part) =>
        {
            if (!message.IsStreaming)
                return;
            SetStreaming(message, false);
            MessageChanged(message, work, part);
        });
        MarkActivity();
    }

    private void OnMessageReplaced(ThreadMessageReplacedEvent replaced)
    {
        var replacement = replaced.Replacement;
        if (replacement is null || (replacement.MessageId ?? replaced.MessageId) != replaced.MessageId ||
            !MessageExists(replaced.MessageId))
            return;
        var text = string.Concat(replacement.Contents.OfType<TextContent>().Select(static content => content.Text));
        var reasoning = string.Concat(replacement.Contents.OfType<TextReasoningContent>().Select(static content => content.Text));
        var others = replacement.Contents.Where(static content => content is not TextContent and not TextReasoningContent).ToArray();
        ForEachMessage(replaced.MessageId, (message, work, part) =>
        {
            message.Role = replacement.Role.Value;
            message.SetText(text);
            message.Reasoning = reasoning.Length > 0 ? reasoning : null;
            message.SetContents(others);
            message.AdditionalProperties = replacement.AdditionalProperties;
            message.AuthorName = replacement.AuthorName;
            if (replacement.CreatedAt is { } createdAt)
                message.Timestamp = createdAt;
            message.HasUncommittedText = false;
            message.IsThinking = false;
            SetStreaming(message, false);
            MessageChanged(message, work, part);
        });
        MarkActivity();
    }

    // ---------------------------------------------------------------- reasoning

    private void OnReasoning(AgentEvent @event, string messageId, string? text, bool committed, bool starting)
    {
        var context = CreateContext(@event);
        var id = "reasoning:" + messageId;
        var work = FindWorkGroup(context.TurnId);
        if (work?.FindPart(id) is ThreadReasoningPart existing)
        {
            if (starting)
            {
                existing.SetText(string.Empty);
                existing.HasUncommittedText = false;
            }
            var wasStreaming = existing.IsStreaming;
            existing.IsStreaming = true;
            existing.TurnId = context.TurnId ?? existing.TurnId;
            existing.SequenceNumber = context.Sequence ?? existing.SequenceNumber;
            if (text is { Length: > 0 })
            {
                if (committed && existing.HasUncommittedText)
                {
                    existing.HasUncommittedText = false;
                    var shown = existing.Text;
                    if (text.StartsWith(shown, StringComparison.Ordinal) && wasStreaming)
                    {
                        var rest = text[shown.Length..];
                        existing.AppendText(rest);
                        PartTextAppended(work, existing, rest);
                    }
                    else
                    {
                        existing.SetText(text);
                        PutWorkPart(context, existing);
                    }
                }
                else
                {
                    if (!committed)
                        existing.HasUncommittedText = true;
                    existing.AppendText(text);
                    if (wasStreaming && !starting)
                        PartTextAppended(work, existing, text);
                    else
                        PutWorkPart(context, existing);
                }
            }
            else
            {
                PutWorkPart(context, existing);
            }
        }
        else
        {
            var part = new ThreadReasoningPart(id, messageId)
            {
                IsStreaming = true,
                TurnId = context.TurnId,
                SequenceNumber = context.Sequence,
                HasUncommittedText = text is { Length: > 0 } && !committed
            };
            if (text is not null)
                part.AppendText(text);
            PutWorkPart(context, part);
        }
        if (starting)
            SetError(null);
        MarkActivity();
    }

    private void OnReasoningEnd(string messageId)
    {
        var id = "reasoning:" + messageId;
        foreach (var work in _workGroups)
        {
            if (work.FindPart(id) is ThreadReasoningPart { IsStreaming: true } part)
            {
                part.IsStreaming = false;
                _recorder.Add(new ThreadChange(ThreadChangeKind.PartUpdated, this, WorkItemId(work), part.Id));
            }
        }
        MarkActivity();
    }

    // ---------------------------------------------------------------- tools

    private void OnToolCallStart(ToolCallStartEvent start)
    {
        var context = CreateContext(start);
        var tool = new ToolCall(start.CallId, start.Name, start.MessageId)
        {
            Status = ToolCallStatus.Pending,
            StartTime = start.Timestamp,
            ToolHarnessName = start.ToolHarnessName,
            CallType = start.CallType,
            TurnId = context.TurnId,
            ExecutionId = context.ExecutionId,
            SequenceNumber = context.Sequence,
            GroupKey = start.ToolHarnessName ?? start.CallType?.ToString() ?? start.Name,
            ClaimedBy = Root._claims.GetValueOrDefault(start.CallId)
        };
        _activeTools.RemoveAll(candidate => candidate.CallId == start.CallId);
        _activeTools.Add(tool);
        _recorder.Flag(ThreadStateChanges.ActiveTools);

        var part = new ThreadToolPart("tool:" + start.CallId, tool);
        var work = PutWorkPart(context, part);
        _toolParts[start.CallId] = (work, part);
        ForEachMessage(start.MessageId, (message, owner, draft) =>
        {
            message.PutToolCall(tool);
            MessageChanged(message, owner, draft);
        });
        MarkActivity();
    }

    private void OnToolCallArgs(string callId, string argsJson)
    {
        var arguments = ToolCallArguments.Parse(argsJson);
        UpdateTool(callId, tool =>
        {
            tool.Arguments = arguments;
            if (arguments.IsValidJson)
            {
                tool.Status = ToolCallStatus.Executing;
                tool.Error = null;
            }
            else
            {
                tool.Status = ToolCallStatus.Failed;
                tool.Error = "Invalid arguments";
                _errors = null;
                _recorder.Flag(ThreadStateChanges.Errors);
            }
        });
    }

    private void OnToolCallResult(ToolCallResultEvent result)
    {
        var text = FormatResult(result.Result);
        UpdateTool(result.CallId, tool =>
        {
            tool.Name = result.Name ?? tool.Name;
            tool.Result = result.Result;
            tool.ResultText = text;
            // The disposition says how the call ended; the result text is only what the model was given.
            var failed = result.Disposition.IsError();
            tool.Status = failed ? ToolCallStatus.Failed : ToolCallStatus.Completed;
            if (failed)
            {
                tool.Error = text.Length > 0 ? text : "The tool failed.";
                _errors = null;
                _recorder.Flag(ThreadStateChanges.Errors);
            }
            tool.EndTime = result.Timestamp;
            tool.ToolHarnessName = result.ToolHarnessName ?? tool.ToolHarnessName;
            tool.CallType = result.CallType ?? tool.CallType;
        });
        RemoveActiveTool(result.CallId);
    }

    private void OnToolCallEnd(ToolCallEndEvent end)
    {
        UpdateTool(end.CallId, tool =>
        {
            if (tool.Status is not (ToolCallStatus.Completed or ToolCallStatus.Failed))
                tool.Status = ToolCallStatus.Completed;
            tool.EndTime ??= end.Timestamp;
            if (tool.Arguments.RawJson.Length == 0 && !string.IsNullOrWhiteSpace(end.ArgsJson))
                tool.Arguments = ToolCallArguments.Parse(end.ArgsJson);
        });
        RemoveActiveTool(end.CallId);
    }

    private void UpdateTool(string callId, Action<ToolCall> change)
    {
        if (!_toolParts.TryGetValue(callId, out var located))
        {
            var active = _activeTools.Find(tool => tool.CallId == callId);
            if (active is not null)
                change(active);
            return;
        }
        var tool = located.Part.Tool;
        change(tool);
        _recorder.Add(new ThreadChange(ThreadChangeKind.PartUpdated, this, WorkItemId(located.Work), located.Part.Id));
        foreach (var message in _transcript)
        {
            if (message.ToolCalls.Any(candidate => ReferenceEquals(candidate, tool)))
                MessageChanged(message, null, null);
        }
        MarkActivity();
    }

    private void RemoveActiveTool(string callId)
    {
        if (_activeTools.RemoveAll(tool => tool.CallId == callId) > 0)
        {
            _recorder.Flag(ThreadStateChanges.ActiveTools);
            MarkActivity();
        }
    }

    private static string FormatResult(ToolResultPayload? result)
    {
        if (result is null)
            return string.Empty;
        if (!string.IsNullOrEmpty(result.Text))
            return result.Text;
        if (result.Json is { ValueKind: not System.Text.Json.JsonValueKind.Undefined } json)
            return json.GetRawText();
        if (result.Content is { Count: > 0 } content)
        {
            return string.Join("\n", content.Select(static item => item switch
            {
                ClientTools.TextContent text => text.Text,
                ClientTools.JsonContent json => json.Value.GetRawText(),
                _ => item.GetType().Name
            }));
        }
        return string.Empty;
    }

    // ---------------------------------------------------------------- work

    private readonly record struct Ctx(
        string? TurnId,
        string? ExecutionId,
        long? Sequence,
        DateTimeOffset? Timestamp);

    private Ctx CreateContext(AgentEvent? @event)
    {
        var turnId = @event is null ? null : MessageTurnIdOf(@event);
        return new Ctx(
            turnId ?? _currentTurnId,
            (string.IsNullOrEmpty(@event?.ThreadExecutionId) ? null : @event.ThreadExecutionId) ??
                _currentExecutionId ?? _execution?.ThreadExecutionId,
            @event is null ? null : Sequence(@event),
            @event?.Timestamp);
    }

    // The message turn a content event names, if it names one.
    private static string? MessageTurnIdOf(AgentEvent @event)
    {
        var turnId = @event switch
        {
            ContentAddedEvent e => e.MessageTurnId,
            TextMessageStartEvent e => e.MessageTurnId,
            TextDeltaEvent e => e.MessageTurnId,
            TextMessageEndEvent e => e.MessageTurnId,
            UserMessageEvent e => e.MessageTurnId,
            ReasoningMessageStartEvent e => e.MessageTurnId,
            ReasoningDeltaEvent e => e.MessageTurnId,
            ReasoningMessageEndEvent e => e.MessageTurnId,
            ToolCallStartEvent e => e.MessageTurnId,
            ToolCallArgsEvent e => e.MessageTurnId,
            ToolCallEndEvent e => e.MessageTurnId,
            ToolCallResultEvent e => e.MessageTurnId,
            MessageTurnStartedEvent e => e.MessageTurnId,
            MessageTurnFinishedEvent e => e.MessageTurnId,
            MessageTurnErrorEvent e => e.MessageTurnId,
            _ => null
        };
        return string.IsNullOrEmpty(turnId) ? null : turnId;
    }

    private static long? Sequence(AgentEvent @event) => @event.ThreadSequenceNumber > 0 ? @event.ThreadSequenceNumber : null;

    private static string WorkId(string? turnId, string? executionId)
        => turnId is not null ? "turn:" + turnId : executionId is not null ? "execution:" + executionId : WorkCurrentId;

    private static string WorkItemId(ThreadWorkGroup work) => "timeline:" + work.Id;

    private ThreadWorkGroup? FindWorkGroup(string? turnId)
    {
        if (turnId is not null)
            return _workGroups.Find(work => work.TurnId == turnId);
        return _workGroups.Find(work => work.Status == ThreadWorkStatus.Working);
    }

    private ThreadWorkGroup CreateWorkGroup(Ctx context, string? agentName, DateTimeOffset? startedAt)
        => new(WorkId(context.TurnId, context.ExecutionId))
        {
            TurnId = context.TurnId,
            ExecutionId = context.ExecutionId,
            Status = ThreadWorkStatus.Working,
            Label = agentName ?? "Work",
            OpenByDefault = true,
            StartedAt = startedAt
        };

    private void StartWorkGroup(Ctx context, string? agentName, DateTimeOffset startedAt)
    {
        var created = CreateWorkGroup(context, agentName, startedAt);
        var existing = _workGroups.Find(work => work.Id == created.Id);
        if (existing is not null)
        {
            // Started again: the turn's work is read again from its start.
            existing.PartList.Clear();
            existing.TurnId = created.TurnId;
            existing.ExecutionId = created.ExecutionId;
            existing.Label = created.Label;
            existing.OpenByDefault = true;
            existing.StartedAt = startedAt;
            existing.CompletedAt = null;
            existing.Error = null;
            existing.FinalMessageId = null;
            existing.Usage = null;
            SetWorkStatus(existing, ThreadWorkStatus.Working);
            UpsertItem(_items.GetValueOrDefault(WorkItemId(existing)) ?? new ThreadWorkItem(existing));
        }
        else
        {
            AddWorkGroup(created);
        }
        _currentTurnId = context.TurnId;
        _currentExecutionId = context.ExecutionId;
        SetError(null);
        MarkActivity();
    }

    private void AddWorkGroup(ThreadWorkGroup work)
    {
        _workGroups.Add(work);
        if (work.Status == ThreadWorkStatus.Working)
            _working.Add(work);
        UpsertItem(new ThreadWorkItem(work));
    }

    private void SetWorkStatus(ThreadWorkGroup work, ThreadWorkStatus status)
    {
        work.Status = status;
        if (status == ThreadWorkStatus.Working)
            _working.Add(work);
        else
            _working.Remove(work);
        _errors = null;
    }

    private ThreadWorkGroup PutWorkPart(Ctx context, ThreadWorkPart part)
    {
        var work = FindWorkGroup(context.TurnId);
        if (work is null)
        {
            work = CreateWorkGroup(context, null, context.Timestamp);
            AddWorkGroup(work);
        }

        var itemId = WorkItemId(work);
        var index = work.PartList.FindIndex(candidate => candidate.Id == part.Id);
        if (index >= 0)
        {
            work.PartList[index] = part;
            _recorder.Add(new ThreadChange(ThreadChangeKind.PartUpdated, this, itemId, part.Id));
        }
        else
        {
            work.PartList.Add(part);
            _recorder.Add(new ThreadChange(ThreadChangeKind.PartAdded, this, itemId, part.Id));
        }

        var previous = work.Status;
        if (previous == ThreadWorkStatus.Worked)
        {
            SetWorkStatus(work, ThreadWorkStatus.Working);
        }
        if (previous != ThreadWorkStatus.Working && !work.OpenByDefault)
        {
            work.OpenByDefault = true;
        }
        if (previous != work.Status)
            _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, itemId));

        _currentTurnId = context.TurnId ?? _currentTurnId;
        _currentExecutionId = context.ExecutionId ?? _currentExecutionId;
        MarkActivity();
        return work;
    }

    private void FinishWorkGroup(string? turnId, ThreadWorkStatus status, DateTimeOffset? completedAt, string? error, UsageDetails? usage)
    {
        var work = FindWorkGroup(turnId);
        if (work is null)
            return;

        var final = FindFinalDraft(work);
        var settledAt = completedAt ?? DateTimeOffset.UtcNow;
        if (status != ThreadWorkStatus.Worked)
        {
            // A run that ends without finishing (stopped, or failed) leaves its unfinished calls and reply settled.
            foreach (var part in work.PartList)
            {
                switch (part)
                {
                    case ThreadToolPart { Tool: { IsActive: true } tool }:
                        tool.Status = ToolCallStatus.Cancelled;
                        tool.EndTime ??= settledAt;
                        RemoveActiveTool(tool.CallId);
                        break;
                    case ThreadAssistantDraftPart { Message: { IsStreaming: true } message }:
                        SetStreaming(message, false);
                        message.IsThinking = false;
                        message.WasCutOff = true;
                        break;
                    case ThreadReasoningPart { IsStreaming: true } reasoning:
                        reasoning.IsStreaming = false;
                        break;
                }
            }
        }

        SetWorkStatus(work, status);
        work.OpenByDefault = false;
        work.CompletedAt = settledAt;
        work.Error = error;
        work.FinalMessageId = final?.Id ?? work.FinalMessageId;
        work.Usage = usage ?? work.Usage;
        _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, WorkItemId(work)));
        _recorder.Flag(ThreadStateChanges.Errors);

        if (final is not null && status == ThreadWorkStatus.Worked)
        {
            var promoted = final.Clone();
            promoted.IsThinking = false;
            promoted.IsStreaming = false;
            promoted.Placement = MessagePlacement.Final;
            PutTranscriptMessage(promoted);
        }

        if (usage is not null)
        {
            _contextUsage = new ContextUsageView(usage, work.TurnId, work.ExecutionId, completedAt);
            _recorder.Flag(ThreadStateChanges.ContextUsage);
        }
        MarkActivity();
    }

    private static ThreadMessage? FindFinalDraft(ThreadWorkGroup work)
    {
        for (var index = work.PartList.Count - 1; index >= 0; index--)
        {
            if (work.PartList[index] is ThreadAssistantDraftPart { Message: { Role: "assistant" } message })
                return message;
        }
        return null;
    }

    private void RecordAgentTurnUsage(UsageDetails? usage, DateTimeOffset updatedAt)
    {
        if (usage is null || FindWorkGroup(_currentTurnId) is not { } work)
            return;
        var accumulated = ThreadUsage.Add(work.Usage, usage);
        work.Usage = accumulated;
        _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, WorkItemId(work)));
        _contextUsage = new ContextUsageView(accumulated, work.TurnId, work.ExecutionId, updatedAt);
        _recorder.Flag(ThreadStateChanges.ContextUsage);
    }

    private static UsageDetails? AggregateUsage(MessageTurnUsageSummary? summary)
    {
        UsageDetails? total = null;
        foreach (var operation in summary?.Operations ?? [])
        {
            if (operation.Usage is { } usage)
                total = ThreadUsage.Add(total, usage);
        }
        return total;
    }

    private void OnExecutionFinished(ThreadExecutionFinishedEvent finished)
    {
        var status = finished.Outcome switch
        {
            ThreadExecutionOutcome.Failed => ThreadExecutionViewStatus.Failed,
            ThreadExecutionOutcome.Cancelled => ThreadExecutionViewStatus.Cancelled,
            _ => ThreadExecutionViewStatus.Succeeded
        };
        // Only work still running ends with the execution; a turn that already ended keeps its own outcome.
        if (status is ThreadExecutionViewStatus.Failed or ThreadExecutionViewStatus.Cancelled &&
            FindWorkGroup(_currentTurnId) is { Status: ThreadWorkStatus.Working })
        {
            FinishWorkGroup(_currentTurnId, status == ThreadExecutionViewStatus.Failed ? ThreadWorkStatus.Failed : ThreadWorkStatus.Cancelled,
                finished.FinishedAt, finished.Error?.Message);
        }
        if (status != ThreadExecutionViewStatus.Succeeded)
        {
            // Messages outside a turn that were still streaming stop with the execution.
            foreach (var message in _streaming.Where(message => _transcriptById.ContainsKey(message.Id)).ToArray())
            {
                SetStreaming(message, false);
                message.WasCutOff = true;
                MessageChanged(message, null, null);
            }
        }
        var current = _execution;
        _execution = new ThreadExecutionView(
            finished.ThreadExecutionId,
            finished.AgentId,
            status,
            current is not null && current.ThreadExecutionId == finished.ThreadExecutionId ? current.StartedAt : null,
            finished.FinishedAt,
            finished.Error?.Type,
            finished.Error?.Message,
            current is not null && current.ThreadExecutionId == finished.ThreadExecutionId ? current.Operations : null);
        _currentExecutionId = null;
        // A stopped run is not an error to show, even when it carries the cancellation's message.
        if (status == ThreadExecutionViewStatus.Failed)
            SetError(finished.Error?.Message ?? _error);
        _recorder.Flag(ThreadStateChanges.Execution | ThreadStateChanges.Errors);
        MarkActivity();
    }

    private void OnCompaction(ThreadHistoryCompactionCheckpointEvent compaction)
    {
        var count = compaction.CompactedMessageIds.Count;
        ClearTimeline();
        var id = "compaction:" + compaction.CompactionId;
        var item = new ThreadProgressItem(id, count == 1 ? "History compacted (1 message)" : $"History compacted ({count} messages)", compaction);
        _timeline.Add(item);
        _items[id] = item;
        _recorder.Reset(this);
    }

    private void FinishWorkGroup(string? turnId, ThreadWorkStatus status, DateTimeOffset? completedAt, string? error)
        => FinishWorkGroup(turnId, status, completedAt, error, null);

    // ---------------------------------------------------------------- sub-agents

    private void PutSubAgent(SubAgentInvocation invocation)
    {
        var index = _subAgents.FindIndex(candidate => candidate.InvocationId == invocation.InvocationId);
        if (index >= 0)
            _subAgents[index] = invocation;
        else
            _subAgents.Add(invocation);
        _recorder.Flag(ThreadStateChanges.SubAgents);
    }

    private void CompleteSubAgent(string invocationId, Func<SubAgentInvocation, SubAgentInvocation> complete)
    {
        var existing = _subAgents.Find(candidate => candidate.InvocationId == invocationId) ??
            new SubAgentInvocation(invocationId, SubAgentInvocationStatus.Active);
        PutSubAgent(complete(existing));
    }

    // ---------------------------------------------------------------- requests

    private static bool IsRequestEvent(AgentEvent @event)
        => @event is IAgentRequestEvent or IAgentResponseEvent or AgentRequestTerminatedEvent;

    private void ApplyRequest(AgentEvent @event, ThreadEventContext context)
    {
        switch (@event)
        {
            case AgentRequestTerminatedEvent terminated:
                Settle(terminated.RequestId, request =>
                {
                    request.Status = RuntimeRequestStatus.Terminated;
                    request.Termination = terminated;
                });
                break;
            case IAgentResponseEvent response:
                Settle(response.RequestId, request =>
                {
                    request.Status = RuntimeRequestStatus.Answered;
                    request.Response = @event;
                });
                break;
            case PermissionRequestEvent permission:
                AddRequest(new PermissionRuntimeRequest(permission), @event, context);
                break;
            case UserQuestionRequestEvent question:
                if (question.Questions is { Length: > 0 })
                    AddRequest(new QuestionRuntimeRequest(question), @event, context);
                break;
            case ClientTools.ClientToolInvokeRequestEvent clientTool:
                AddRequest(new ClientToolRuntimeRequest(clientTool), @event, context);
                break;
            case IAgentRequestEvent custom:
                AddRequest(new CustomRuntimeRequest(@event, custom.RequestId, custom.SourceName), @event, context);
                break;
        }
    }

    private void AddRequest(RuntimeRequest request, AgentEvent @event, ThreadEventContext context)
    {
        var root = Root;
        if (root._requests.TryGetValue(request.Id, out var known) && known.Status != RuntimeRequestStatus.Pending)
        {
            // Read again after its answer or end (a replay): it stays settled.
            return;
        }
        request.Thread = context.Thread ??
            (!string.IsNullOrWhiteSpace(@event.SessionId) && !string.IsNullOrWhiteSpace(@event.ThreadId)
                ? new ThreadKey(@event.SessionId, @event.ThreadId)
                : Thread);
        request.Depth = context.Depth;
        request.IsRestored = context.Phase != ThreadEventPhase.Live;
        request.Status = RuntimeRequestStatus.Pending;
        root._requests[request.Id] = request;
        root._pending.RemoveAll(candidate => candidate.Id == request.Id);
        root._pending.Add(request);
        root._recorder.Flag(ThreadStateChanges.PendingRequests);

        var owner = context.Depth == 0 ? this : root;
        var created = owner.CreateContext(@event);
        var id = "request:" + request.Id;
        if (owner._items.TryGetValue(id, out var existing) && existing is ThreadRequestItem item)
        {
            item.Request = request;
            owner._recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, owner, id));
        }
        else
        {
            owner.UpsertItem(new ThreadRequestItem(request, created.TurnId, created.ExecutionId));
        }
        root.MarkActivity();
    }

    private void Settle(string requestId, Action<RuntimeRequest> settle)
    {
        var root = Root;
        if (!root._requests.TryGetValue(requestId, out var request))
            return;
        var wasPending = request.Status == RuntimeRequestStatus.Pending;
        settle(request);
        if (wasPending && root._pending.Remove(request))
            root._recorder.Flag(ThreadStateChanges.PendingRequests);
        root.RequestItemChanged(request);
        root.MarkActivity();
    }

    private void RequestItemChanged(RuntimeRequest request)
    {
        var id = "request:" + request.Id;
        if (_items.ContainsKey(id))
            _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, id));
    }

    private void RestorePending(IReadOnlyList<PendingAgentRequestDto> pending, ThreadEventPhase phase, bool reconcile)
    {
        var root = Root;
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in pending)
        {
            if (item.Request is not IAgentRequestEvent request)
                continue;
            listed.Add(request.RequestId);
            if (root._requests.TryGetValue(request.RequestId, out var known) && known.Status == RuntimeRequestStatus.Pending)
            {
                known.Thread ??= item.Thread;
                continue;
            }
            if (known is not null)
                continue;
            var depth = root.Thread is { } anchor && item.Thread != anchor
                ? Math.Max(1, root._children.GetValueOrDefault(item.Thread)?.Depth ?? 1)
                : 0;
            root.ApplyRequest(item.Request, new ThreadEventContext { Phase = phase, Thread = item.Thread, Depth = depth });
        }
        if (!reconcile)
            return;
        foreach (var stale in root._pending.Where(request => !listed.Contains(request.Id)).ToArray())
        {
            root.Settle(stale.Id, request => request.Status = RuntimeRequestStatus.Ended);
        }
    }

    // ---------------------------------------------------------------- timeline

    private void UpsertItem(ThreadTimelineItem item)
    {
        if (_items.TryGetValue(item.Id, out var existing))
        {
            var index = _timeline.IndexOf(existing);
            _timeline[index] = item;
            _items[item.Id] = item;
            _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, item.Id));
            return;
        }

        _items[item.Id] = item;
        // The journal starts a turn before recording the user message it answers, so a user message that arrives
        // while its turn has no work yet goes ahead of that work. Input sent after the turn has worked stays after it.
        if (item is ThreadMessageItem { Message: { Role: "user", TurnId: { } turnId } })
        {
            var work = _timeline.FindIndex(candidate => candidate is ThreadWorkItem { Work: var group } &&
                group.TurnId == turnId && group.PartList.Count == 0);
            if (work >= 0)
            {
                _timeline.Insert(work, item);
                _recorder.Add(new ThreadChange(ThreadChangeKind.ItemAdded, this, item.Id));
                return;
            }
        }
        _timeline.Add(item);
        _recorder.Add(new ThreadChange(ThreadChangeKind.ItemAdded, this, item.Id));
    }

    private void RemoveItem(string itemId)
    {
        if (!_items.Remove(itemId, out var item))
            return;
        _timeline.Remove(item);
        _recorder.Add(new ThreadChange(ThreadChangeKind.ItemRemoved, this, itemId));
    }

    private void MessageChanged(ThreadMessage message, ThreadWorkGroup? work, ThreadAssistantDraftPart? part)
    {
        if (work is not null && part is not null)
            _recorder.Add(new ThreadChange(ThreadChangeKind.PartUpdated, this, WorkItemId(work), part.Id));
        else if (_items.ContainsKey("message:" + message.Id))
            _recorder.Add(new ThreadChange(ThreadChangeKind.ItemUpdated, this, "message:" + message.Id));
    }

    private void TextAppended(ThreadMessage message, ThreadWorkGroup? work, ThreadAssistantDraftPart? part, string text)
    {
        if (text.Length == 0)
            return;
        if (work is not null && part is not null)
            _recorder.Add(new ThreadChange(ThreadChangeKind.TextAppended, this, WorkItemId(work), part.Id, text));
        else
            _recorder.Add(new ThreadChange(ThreadChangeKind.TextAppended, this, "message:" + message.Id, Text: text));
    }

    private void PartTextAppended(ThreadWorkGroup work, ThreadWorkPart part, string text)
    {
        if (text.Length > 0)
            _recorder.Add(new ThreadChange(ThreadChangeKind.TextAppended, this, WorkItemId(work), part.Id, text));
    }

    private static string AppendUnique(string existing, string next)
    {
        if (next.Length == 0)
            return existing;
        if (existing.Length == 0)
            return next;
        return existing.EndsWith(next, StringComparison.Ordinal) ? existing : existing + next;
    }

    private bool MessageExists(string messageId)
        => _transcriptById.ContainsKey(messageId) || _drafts.ContainsKey(messageId);

    private void ForEachMessage(string messageId, Action<ThreadMessage, ThreadWorkGroup?, ThreadAssistantDraftPart?> action)
    {
        if (_transcriptById.TryGetValue(messageId, out var message))
            action(message, null, null);
        if (_drafts.TryGetValue(messageId, out var drafts))
        {
            foreach (var (work, part) in drafts.ToArray())
            {
                if (work.PartList.Contains(part))
                    action(part.Message, work, part);
            }
        }
    }

    private void SetStreaming(ThreadMessage message, bool streaming)
    {
        message.IsStreaming = streaming;
        if (streaming)
            _streaming.Add(message);
        else
            _streaming.Remove(message);
    }

    private void SetError(string? error)
    {
        if (_error == error)
            return;
        _error = error;
        _errors = null;
        _recorder.Flag(ThreadStateChanges.Errors);
        MarkActivity();
    }

    private void MarkActivity()
    {
        _activityDirty = true;
        _errors = null;
        if (Parent is not null)
            _recorder.Flag(ThreadStateChanges.Children);
    }

    private void ClearTimeline()
    {
        _timeline.Clear();
        _items.Clear();
        _workGroups.Clear();
        _working.Clear();
        _transcript.Clear();
        _transcriptById.Clear();
        _drafts.Clear();
        _streaming.Clear();
        _toolParts.Clear();
        _activeTools.Clear();
        _extensionRows.Clear();
        _recorder.Flag(ThreadStateChanges.ActiveTools | ThreadStateChanges.Errors);
        MarkActivity();
    }

    private void ResetState(bool keepExtensionState)
    {
        ClearTimeline();
        _pending.Clear();
        _requests.Clear();
        _subAgents.Clear();
        _children.Clear();
        _childOrder.Clear();
        _claims.Clear();
        _currentTurnId = null;
        _currentExecutionId = null;
        _execution = null;
        _contextUsage = null;
        _error = null;
        ThreadInfo = null;
        if (!keepExtensionState)
        {
            for (var index = 0; index < _extensions.Length; index++)
            {
                _extensionState[index] = _extensions[index].CreateInitial();
                _extensionFaulted[index] = false;
            }
        }
        _recorder.Flag(ThreadStateChanges.PendingRequests | ThreadStateChanges.Execution | ThreadStateChanges.ContextUsage |
            ThreadStateChanges.SubAgents | ThreadStateChanges.Extensions | ThreadStateChanges.Activity);
    }

    private ThreadActivityState ComputeActivity()
    {
        var working = _working.Count > 0 || _execution?.Status == ThreadExecutionViewStatus.Active || _activeTools.Count > 0;
        var reasoning = _working.Any(static work => work.PartList.Any(static part => part is ThreadReasoningPart { IsStreaming: true }));
        var failed = _error is not null || _execution?.Status == ThreadExecutionViewStatus.Failed;
        var cancelled = _execution?.Status == ThreadExecutionViewStatus.Cancelled;
        var pending = Parent is null ? _pending.Count : 0;
        var status = failed
            ? ThreadActivityStatus.Failed
            : cancelled
                ? ThreadActivityStatus.Cancelled
                : pending > 0
                    ? ThreadActivityStatus.Requesting
                    : working ? ThreadActivityStatus.Working : ThreadActivityStatus.Idle;

        ThreadActivityPhase phase;
        if (status == ThreadActivityStatus.Requesting || pending > 0)
            phase = ThreadActivityPhase.Waiting;
        else if (status != ThreadActivityStatus.Working)
            phase = ThreadActivityPhase.Idle;
        else if (_activeTools.Count > 0)
            phase = ThreadActivityPhase.Tool;
        else if (reasoning)
            phase = ThreadActivityPhase.Reasoning;
        else if (working && HasStreamingReplyText())
            phase = ThreadActivityPhase.Responding;
        else
            phase = ThreadActivityPhase.Thinking;

        return new ThreadActivityState(status, working, reasoning, _activeTools.Count, pending, phase);
    }

    // A reply is streaming and has text to show; a draft opened with nothing in it yet still reads as thinking.
    private bool HasStreamingReplyText()
        => _streaming.Any(static message => message.Role == "assistant" && !string.IsNullOrWhiteSpace(message.Text));

    private static ThreadExecutionView? SelectExecution(ThreadExecutionDto? active, IReadOnlyList<ThreadExecutionDto>? executions)
    {
        if (active is not null)
            return ThreadExecutionView.From(active);
        return executions is { Count: > 0 } ? ThreadExecutionView.From(executions[^1]) : null;
    }

    private void EndBatch()
    {
        if (--_batchDepth > 0 || _flushing)
            return;
        _flushing = true;
        try
        {
            while (true)
            {
                if (_activityDirty || _childOrder.Count > 0)
                {
                    var before = _activity;
                    var after = Activity;
                    if (before != after)
                        _recorder.Flag(ThreadStateChanges.Activity);
                }
                if (_recorder.IsEmpty)
                    return;
                var (changes, state) = _recorder.Take();
                _version++;
                Changed?.Invoke(new ThreadChangeSet(this, changes, state, _version));
                if (_batchDepth > 0)
                    return;
            }
        }
        finally
        {
            _flushing = false;
        }
    }

    private sealed class BatchScope(ThreadProjection root) : IDisposable
    {
        private ThreadProjection? _root = root;

        public void Dispose() => Interlocked.Exchange(ref _root, null)?.EndBatch();
    }
}
