using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.TUI.Core;
using HPD.TUI.Flows;
using HPD.TUI.Models;
using HPD.TUI.Transcript;

namespace HPD.Agent.TUI;

/// <summary>
/// One agent thread shown in a terminal app: it observes the thread through the hosting services, applies its events
/// on the TUI dispatcher, and reconnects when observation fails. <see cref="Actions"/> writes to it.
/// </summary>
/// <remarks>
/// Events are read off the dispatcher and applied on it in batches: everything that arrived while a dispatcher turn
/// was pending is applied in that turn. History is read first (<see cref="AgentEventContext.IsLive"/> false), then live
/// events. After a reconnect, reading resumes after the last committed event; nothing is applied twice. A handler that
/// throws is disabled and reported through <see cref="Faulted"/>; the other handlers keep running.
/// </remarks>
public sealed class AgentThread : TuiModel, IAsyncDisposable
{
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);
    private const string MainThreadId = "main";

    private readonly HPDAgentHostingServices _services;
    private readonly ITuiDispatcher _dispatcher;
    private readonly AgentThreadOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly DispatchPump _pump;
    private readonly object _subscriptionGate = new();
    private Subscription[] _subscriptions = [];
    private BatchSubscription[] _batchSubscriptions = [];
    private volatile ThreadTarget _target;
    private int _generation;
    private int _startOnFirstHandler;
    private FeedRun? _feed;
    private int _disposed;

    // Dispatcher state.
    private IReadOnlyList<PendingAgentRequestDto> _pendingRequests = [];
    private string? _activeExecutionId;
    private volatile string? _lastMessageId;

    private AgentThread(HPDAgentHostingServices services, ITuiDispatcher dispatcher, ThreadTarget target, AgentThreadOptions options)
    {
        _services = services;
        _dispatcher = dispatcher;
        _target = target;
        _options = options;
        _pump = new DispatchPump(dispatcher, Drain, _lifetime.Token);
        Actions = new AgentActions(this);
    }

    /// <summary>
    /// Opens a thread. An existing thread is observed from the dispatcher turn after the first handler is attached
    /// (<see cref="On{TEvent}"/>, <see cref="OnBatch"/>, <see cref="MapTranscript"/>, <see cref="ShowRequestsWith"/>),
    /// so handlers attached together see its history; a draft is observed once its first submit creates it.
    /// </summary>
    /// <param name="services">The hosting services the thread reads and writes through.</param>
    /// <param name="dispatcher">The TUI dispatcher events are applied on.</param>
    /// <param name="target">The thread to show.</param>
    /// <param name="options">Observation settings.</param>
    /// <param name="cancellationToken">Cancels opening.</param>
    /// <exception cref="InvalidOperationException">The target thread does not exist.</exception>
    public static async Task<AgentThread> OpenAsync(
        HPDAgentHostingServices services,
        ITuiDispatcher dispatcher,
        ThreadTarget target,
        AgentThreadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(target);
        options ??= new AgentThreadOptions();
        if (!Enum.IsDefined(options.Hierarchy))
            throw new ArgumentOutOfRangeException(nameof(options), options.Hierarchy, "Unknown agent event hierarchy.");

        if (target.Key is { } key)
        {
            var found = await services.Threads.GetThreadAsync(key.SessionId, key.ThreadId, cancellationToken).ConfigureAwait(false);
            if (found.Status != AgentServiceStatus.Success)
                throw new InvalidOperationException($"Thread '{key.SessionId}/{key.ThreadId}' was not found.");
        }

        var thread = new AgentThread(services, dispatcher, target, options);
        // Observation starts once handlers are attached, so the first ones see the thread's history.
        if (target.Key is not null)
            thread._startOnFirstHandler = 1;
        return thread;
    }

    /// <summary>The thread shown: a draft until the first submit, then the existing thread.</summary>
    public ThreadTarget Target => _target;

    /// <summary>The thread's key; null while it is a draft.</summary>
    public ThreadKey? Key => _target.Key;

    /// <summary>Whether an execution is running on the thread.</summary>
    public bool IsRunning => _activeExecutionId is not null;

    /// <summary>Requests waiting for an answer: those restored when the thread was opened, and those raised since.</summary>
    public IReadOnlyList<PendingAgentRequestDto> PendingRequests => _pendingRequests;

    /// <summary>Writes to the thread: submit, cancel, answer, and thread changes.</summary>
    public AgentActions Actions { get; }

    /// <summary>Raised on the dispatcher when a handler, the observation or a request fails.</summary>
    public event Action<AgentThreadFault>? Faulted;

    internal HPDAgentHostingServices Services => _services;

    internal ITuiDispatcher Dispatcher => _dispatcher;

    /// <summary>The latest message committed on the thread itself, if seen.</summary>
    internal string? LastMessageId => _lastMessageId;

    /// <summary>Raised on the dispatcher when the thread is switched; its history starts again.</summary>
    internal event Action? Switched;

    /// <summary>Raised on the dispatcher when pending requests are loaded from the thread's state.</summary>
    internal event Action<IReadOnlyList<PendingAgentRequestDto>>? RequestsRestored;

    /// <summary>Raised on the dispatcher before a batch's events are handled.</summary>
    internal event Action? BatchStarting;

    /// <summary>Raised on the dispatcher after a batch's events are handled.</summary>
    internal event Action? BatchEnded;

    /// <summary>Raised once when the thread is disposed.</summary>
    internal event Action? Disposing;

    internal CancellationToken Lifetime => _lifetime.Token;

    /// <summary>Calls <paramref name="handler"/> on the dispatcher for every event of type <typeparamref name="TEvent"/>.</summary>
    /// <param name="handler">The handler; if it throws it is disabled and the failure reported through <see cref="Faulted"/>.</param>
    /// <returns>Dispose to stop handling.</returns>
    public IDisposable On<TEvent>(Action<TEvent, AgentEventContext> handler)
        where TEvent : AgentEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        var subscription = new Subscription(this, (evt, context) =>
        {
            if (evt is not TEvent typed)
                return;
            handler(typed, context);
        });
        lock (_subscriptionGate)
            _subscriptions = [.. _subscriptions, subscription];
        StartOnFirstHandler();
        return subscription;
    }

    /// <summary>Calls <paramref name="handler"/> on the dispatcher after each batch's events are handled.</summary>
    /// <param name="handler">The handler; if it throws it is disabled and the failure reported through <see cref="Faulted"/>.</param>
    /// <returns>Dispose to stop handling.</returns>
    public IDisposable OnBatch(Action<AgentEventBatch> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var subscription = new BatchSubscription(this, handler);
        lock (_subscriptionGate)
            _batchSubscriptions = [.. _batchSubscriptions, subscription];
        StartOnFirstHandler();
        return subscription;
    }

    /// <summary>
    /// Shows the thread in <paramref name="transcript"/>: messages, reasoning and tool calls. Dispose the mapping to
    /// stop. Create it on the dispatcher, or before the application runs.
    /// </summary>
    /// <param name="transcript">The transcript to write to.</param>
    /// <param name="options">What to show and how.</param>
    public AgentTranscriptMapping MapTranscript(TranscriptModel transcript, AgentTranscriptOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        return new AgentTranscriptMapping(this, transcript, options ?? new AgentTranscriptOptions());
    }

    /// <summary>
    /// Shows the thread's requests with <paramref name="dialogs"/>, one at a time in arrival order, and sends the
    /// answers to the agent that asked. Create the dialog service with the application's dispatcher.
    /// </summary>
    /// <param name="dialogs">The dialog service to show requests with.</param>
    /// <param name="options">How requests are shown.</param>
    public AgentRequests ShowRequestsWith(DialogService dialogs, AgentRequestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        return new AgentRequests(this, dialogs, options ?? new AgentRequestOptions());
    }

    /// <summary>Stops observing the thread. Execution is not affected.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            Disposing?.Invoke();
        }
        catch (Exception)
        {
            // Disposal continues whatever a listener does.
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _switchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopFeedLocked().ConfigureAwait(false);
        }
        finally
        {
            _switchGate.Release();
        }
        lock (_subscriptionGate)
        {
            _subscriptions = [];
            _batchSubscriptions = [];
        }
    }

    /// <summary>Returns the thread's key, creating its session and thread first when it is a draft.</summary>
    internal async Task<AgentServiceResult<ThreadKey>> EnsureThreadAsync(CancellationToken cancellationToken)
    {
        if (_target.Key is { } existing)
            return AgentServiceResult<ThreadKey>.Success(existing);
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var target = _target;
            if (target.Key is { } key)
                return AgentServiceResult<ThreadKey>.Success(key);
            var created = await CreateSessionThreadAsync(cancellationToken).ConfigureAwait(false);
            if (created.Status != AgentServiceStatus.Success || created.Value is null)
                return AgentResults.Fail<ThreadDto, ThreadKey>(created);
            var thread = created.Value;
            StartFeedLocked(ThreadTarget.Existing(thread.SessionId, thread.Id, target.AgentId), reset: false);
            return AgentServiceResult<ThreadKey>.Success(new ThreadKey(thread.SessionId, thread.Id));
        }
        finally
        {
            _switchGate.Release();
        }
    }

    /// <summary>Creates a session and returns its main thread.</summary>
    internal async Task<AgentServiceResult<ThreadDto>> CreateSessionThreadAsync(CancellationToken cancellationToken)
    {
        var session = await _services.Sessions.CreateSessionAsync(null, cancellationToken).ConfigureAwait(false);
        var main = await _services.Threads.GetThreadAsync(session.Id, MainThreadId, cancellationToken).ConfigureAwait(false);
        if (main.Status == AgentServiceStatus.Success && main.Value is not null)
            return main;
        // A session service that does not create the main thread with the session.
        return await _services.Threads.CreateThreadAsync(
                session.Id,
                new CreateThreadRequest(MainThreadId, MainThreadId, null, null),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Shows another thread: stops the feed, starts a new history epoch and observes the new thread.</summary>
    internal async Task<AgentServiceResult> SwitchAsync(ThreadTarget target, CancellationToken cancellationToken)
    {
        if (target.Key is { } key)
        {
            var found = await _services.Threads.GetThreadAsync(key.SessionId, key.ThreadId, cancellationToken).ConfigureAwait(false);
            if (found.Status != AgentServiceStatus.Success)
                return new AgentServiceResult(found.Status, found.ErrorCode, found.ErrorMessage, found.ErrorMessages);
        }

        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await StopFeedLocked().ConfigureAwait(false);
            StartFeedLocked(target, reset: true);
        }
        finally
        {
            _switchGate.Release();
        }
        return AgentServiceResult.Success;
    }

    /// <summary>Runs <paramref name="action"/> on the dispatcher after everything queued before it.</summary>
    internal Task RunOnDispatcherAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pump.Enqueue(new ActionItem(-1, () =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }));
        return completion.Task;
    }

    /// <summary>Reports a failure on the dispatcher.</summary>
    internal void ReportFault(AgentThreadFault fault)
    {
        if (_dispatcher.CheckAccess())
            RaiseFault(fault);
        else
            _pump.Enqueue(new ActionItem(-1, () => RaiseFault(fault)));
    }

    private void RaiseFault(AgentThreadFault fault)
    {
        try
        {
            Faulted?.Invoke(fault);
        }
        catch (Exception)
        {
            // A failing fault listener must not stop the thread.
        }
    }

    // Starts observing an opened thread in the dispatcher turn after the first handler is attached: every handler
    // attached before that turn, such as a transcript mapping and request dialogs set up together, sees the history.
    private void StartOnFirstHandler()
    {
        if (Interlocked.Exchange(ref _startOnFirstHandler, 0) == 0)
            return;
        var generation = Volatile.Read(ref _generation);
        _pump.Enqueue(new ActionItem(generation, () => _ = StartDeferredAsync(generation)));
    }

    private async Task StartDeferredAsync(int generation)
    {
        try
        {
            await _switchGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (Volatile.Read(ref _disposed) == 0 && _feed is null && Volatile.Read(ref _generation) == generation &&
                _target.Key is not null)
                StartFeedLocked(_target, reset: false);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private void StartFeedLocked(ThreadTarget target, bool reset)
    {
        Volatile.Write(ref _startOnFirstHandler, 0);
        var generation = Interlocked.Increment(ref _generation);
        _target = target;
        _pump.Enqueue(new ActionItem(generation, () =>
        {
            if (reset)
            {
                _pendingRequests = [];
                _activeExecutionId = null;
                _lastMessageId = null;
                Switched?.Invoke();
            }
            OnChanged();
        }));
        if (target.Key is not { } key)
            return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _feed = new FeedRun(cancellation, Task.Run(() => RunFeedAsync(key, generation, cancellation.Token)));
    }

    private async Task StopFeedLocked()
    {
        if (_feed is not { } feed)
            return;
        _feed = null;
        await feed.Cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            await feed.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The feed reports its own failures.
        }
        feed.Cancellation.Dispose();
    }

    private async Task RunFeedAsync(ThreadKey key, int generation, CancellationToken cancellationToken)
    {
        var cursor = new FeedCursor(_options.LoadHistory);
        var delay = InitialBackoff;
        while (!cancellationToken.IsCancellationRequested)
        {
            IThreadSetObservation? observation = null;
            try
            {
                var opened = await _services.Streaming
                    .ObserveThreadEventsAsync(key, _options.Hierarchy, cancellationToken)
                    .ConfigureAwait(false);
                if (opened.Status == AgentServiceStatus.NotFound)
                {
                    ReportFault(new AgentThreadFault(
                        AgentThreadFaultKind.Feed,
                        new InvalidOperationException($"Thread '{key.SessionId}/{key.ThreadId}' was not found.")));
                    return;
                }
                if (opened.Status != AgentServiceStatus.Success || opened.Value is null)
                    throw new InvalidOperationException(opened.ErrorMessage ?? $"Observing the thread failed: {opened.Status}.");
                observation = opened.Value;
                await LoadStateAsync(key, generation, cancellationToken).ConfigureAwait(false);
                await foreach (var delivery in observation.ReadAsync(cursor.ResumeFrom(), cancellationToken).ConfigureAwait(false))
                {
                    delay = InitialBackoff;
                    if (!cursor.Accept(delivery))
                        continue;
                    await _pump.WaitForRoomAsync(cancellationToken).ConfigureAwait(false);
                    _pump.Enqueue(new DeliveryItem(generation, key, delivery));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (ThreadSetObservationFellBehindException)
            {
                // Resume after the last event read.
            }
            catch (Exception exception)
            {
                ReportFault(new AgentThreadFault(AgentThreadFaultKind.Feed, exception));
            }
            finally
            {
                if (observation is not null)
                {
                    try
                    {
                        await observation.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The observation is abandoned either way.
                    }
                }
            }

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private async Task LoadStateAsync(ThreadKey key, int generation, CancellationToken cancellationToken)
    {
        var state = await _services.Streaming
            .GetThreadStateAsync(key, _options.Hierarchy, cancellationToken)
            .ConfigureAwait(false);
        if (state.Status != AgentServiceStatus.Success || state.Value is not { } value)
        {
            ReportFault(new AgentThreadFault(
                AgentThreadFaultKind.Feed,
                new InvalidOperationException(state.ErrorMessage ?? $"Reading the thread's state failed: {state.Status}.")));
            return;
        }

        _pump.Enqueue(new ActionItem(generation, () =>
        {
            _pendingRequests = value.PendingRequests.ToArray();
            _activeExecutionId = value.ActiveExecution?.ThreadExecutionId;
            RequestsRestored?.Invoke(_pendingRequests);
            OnChanged();
        }));
    }

    private void Drain(IReadOnlyList<object> items)
    {
        var run = new List<DeliveryItem>();
        foreach (var item in items)
        {
            switch (item)
            {
                case ActionItem action:
                    Flush(run);
                    if (action.Generation < 0 || action.Generation == Volatile.Read(ref _generation))
                        action.Action();
                    break;
                case DeliveryItem delivery:
                    if (delivery.Generation != Volatile.Read(ref _generation))
                        break;
                    if (run.Count > 0 && run[^1].Delivery.IsLive != delivery.Delivery.IsLive)
                        Flush(run);
                    run.Add(delivery);
                    break;
            }
        }
        Flush(run);
    }

    private void Flush(List<DeliveryItem> run)
    {
        if (run.Count == 0)
            return;
        var events = new AgentEvent[run.Count];
        var contexts = new AgentEventContext[run.Count];
        for (var index = 0; index < run.Count; index++)
        {
            events[index] = run[index].Delivery.Delivery.Event;
            contexts[index] = CreateContext(run[index]);
        }
        var isLive = run[0].Delivery.IsLive;
        run.Clear();

        var changed = false;
        BatchStarting?.Invoke();
        try
        {
            for (var index = 0; index < events.Length; index++)
            {
                changed |= Track(events[index], contexts[index]);
                foreach (var subscription in Volatile.Read(ref _subscriptions))
                    subscription.Invoke(events[index], contexts[index]);
            }

            var batch = new AgentEventBatch(events, isLive, contexts[^1].Cursor);
            foreach (var subscription in Volatile.Read(ref _batchSubscriptions))
                subscription.Invoke(batch);
        }
        finally
        {
            BatchEnded?.Invoke();
        }
        if (changed)
            OnChanged();
    }

    private static AgentEventContext CreateContext(DeliveryItem item)
    {
        var route = item.Delivery.Delivery.Route;
        var path = route.Path;
        var anchor = -1;
        for (var index = 0; index < path.Count; index++)
        {
            if (path[index] == item.Anchor)
            {
                anchor = index;
                break;
            }
        }
        var depth = anchor < 0 ? Math.Max(0, path.Count - 1) : path.Count - 1 - anchor;
        return new AgentEventContext(item.Delivery.IsLive, item.Delivery.Cursor, route.Origin, depth);
    }

    // Keeps the thread's own state: the running execution, the latest message and the pending requests.
    private bool Track(AgentEvent evt, AgentEventContext context)
    {
        var changed = false;
        if (context.Depth == 0)
        {
            switch (evt)
            {
                case ThreadExecutionStartedEvent started:
                    changed = !string.Equals(_activeExecutionId, started.ThreadExecutionId, StringComparison.Ordinal);
                    _activeExecutionId = started.ThreadExecutionId;
                    break;
                case ThreadExecutionFinishedEvent finished
                    when string.Equals(_activeExecutionId, finished.ThreadExecutionId, StringComparison.Ordinal):
                    _activeExecutionId = null;
                    changed = true;
                    break;
                case UserMessageEvent user:
                    _lastMessageId = user.MessageId;
                    break;
                case TextMessageEndEvent end:
                    _lastMessageId = end.MessageId;
                    break;
            }
        }

        switch (evt)
        {
            case IAgentRequestEvent request when context.IsLive && !IsPending(request.RequestId):
                _pendingRequests = [.. _pendingRequests, new PendingAgentRequestDto(evt, evt.Timestamp, context.Thread)];
                changed = true;
                break;
            case IAgentResponseEvent response when IsPending(response.RequestId):
                _pendingRequests = _pendingRequests.Where(pending => RequestId(pending) != response.RequestId).ToArray();
                changed = true;
                break;
            case AgentRequestTerminatedEvent terminated when IsPending(terminated.RequestId):
                _pendingRequests = _pendingRequests.Where(pending => RequestId(pending) != terminated.RequestId).ToArray();
                changed = true;
                break;
        }
        return changed;
    }

    private bool IsPending(string requestId)
        => _pendingRequests.Any(pending => string.Equals(RequestId(pending), requestId, StringComparison.Ordinal));

    internal static string? RequestId(PendingAgentRequestDto pending)
        => (pending.Request as IAgentRequestEvent)?.RequestId;

    private void Remove(Subscription subscription)
    {
        lock (_subscriptionGate)
            _subscriptions = _subscriptions.Where(candidate => !ReferenceEquals(candidate, subscription)).ToArray();
    }

    private void Remove(BatchSubscription subscription)
    {
        lock (_subscriptionGate)
            _batchSubscriptions = _batchSubscriptions.Where(candidate => !ReferenceEquals(candidate, subscription)).ToArray();
    }

    private sealed record FeedRun(CancellationTokenSource Cancellation, Task Task);

    private sealed record ActionItem(int Generation, Action Action);

    private sealed record DeliveryItem(int Generation, ThreadKey Anchor, ThreadSetDelivery Delivery);

    private sealed class Subscription(AgentThread owner, Action<AgentEvent, AgentEventContext> handler) : IDisposable
    {
        private bool _disabled;

        public void Invoke(AgentEvent evt, AgentEventContext context)
        {
            if (_disabled)
                return;
            try
            {
                handler(evt, context);
            }
            catch (Exception exception)
            {
                _disabled = true;
                owner.RaiseFault(new AgentThreadFault(AgentThreadFaultKind.Handler, exception, evt));
            }
        }

        public void Dispose()
        {
            _disabled = true;
            owner.Remove(this);
        }
    }

    private sealed class BatchSubscription(AgentThread owner, Action<AgentEventBatch> handler) : IDisposable
    {
        private bool _disabled;

        public void Invoke(AgentEventBatch batch)
        {
            if (_disabled)
                return;
            try
            {
                handler(batch);
            }
            catch (Exception exception)
            {
                _disabled = true;
                owner.RaiseFault(new AgentThreadFault(AgentThreadFaultKind.Handler, exception));
            }
        }

        public void Dispose()
        {
            _disabled = true;
            owner.Remove(this);
        }
    }

    /// <summary>
    /// What the feed has handed to the dispatcher. A reconnect resumes after it, except that a message still open is
    /// read again from its start: the observation then sends the message's stored text whole, and the events between
    /// its start and the last one handed over are skipped, so nothing is applied twice.
    /// </summary>
    private sealed class FeedCursor(bool loadHistory)
    {
        private readonly Dictionary<(ThreadKey Thread, string MessageId), long> _open = [];
        private ThreadSetCursor _delivered = ThreadSetCursor.Start;
        private bool _hasPosition = loadHistory;

        public ThreadSetReadStart ResumeFrom()
        {
            if (!_hasPosition)
                return ThreadSetReadStart.Live;
            var from = _delivered;
            foreach (var ((thread, _), before) in _open)
            {
                if (before < from[thread].SequenceNumber)
                    from = from.With(thread, new ThreadJournalCursor(before));
            }
            return ThreadSetReadStart.After(from);
        }

        public bool Accept(ThreadSetDelivery delivery)
        {
            var evt = delivery.Delivery.Event;
            var sequence = evt.ThreadSequenceNumber;
            if (sequence <= 0)
                return true;
            var origin = delivery.Delivery.Route.Origin;
            if (_hasPosition && sequence <= _delivered[origin].SequenceNumber)
                return false;
            switch (evt)
            {
                case TextMessageStartEvent start:
                    _open.TryAdd((origin, start.MessageId), sequence - 1);
                    break;
                case ReasoningMessageStartEvent start:
                    _open.TryAdd((origin, start.MessageId), sequence - 1);
                    break;
                case TextMessageEndEvent end:
                    _open.Remove((origin, end.MessageId));
                    break;
                case ReasoningMessageEndEvent end:
                    _open.Remove((origin, end.MessageId));
                    break;
                case ThreadExecutionFinishedEvent:
                    foreach (var open in _open.Keys.Where(key => key.Thread == origin).ToArray())
                        _open.Remove(open);
                    break;
            }
            _delivered = _delivered.With(origin, new ThreadJournalCursor(sequence));
            _hasPosition = true;
            return true;
        }
    }
}

/// <summary>Converts hosting results.</summary>
internal static class AgentResults
{
    internal static AgentServiceResult<TOut> Fail<TIn, TOut>(AgentServiceResult<TIn> result)
        => new(result.Status == AgentServiceStatus.Success ? AgentServiceStatus.NotFound : result.Status,
            default, result.ErrorCode, result.ErrorMessage, result.ErrorMessages);

    internal static AgentServiceResult<TOut> Fail<TOut>(AgentServiceResult result)
        => new(result.Status, default, result.ErrorCode, result.ErrorMessage, result.ErrorMessages);
}
