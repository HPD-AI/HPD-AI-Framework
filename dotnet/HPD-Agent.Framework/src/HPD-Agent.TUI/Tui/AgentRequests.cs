using System.Text.Json;
using System.Threading.Channels;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Flows;
using HPD.TUI.Models;

namespace HPD.Agent.TUI;

/// <summary>How <see cref="AgentThreadTui.ShowRequestsWith"/> shows requests.</summary>
public sealed record AgentRequestOptions
{
    /// <summary>Builds the text of the permission dialog; null shows the reason, the function, the target and the risk.</summary>
    public Func<PermissionRequestEvent, string>? PermissionTitle { get; init; }

    /// <summary>Where request dialogs are shown; null uses the dialog service's default.</summary>
    public DialogPresentation? Presentation { get; init; }
}

/// <summary>What a request handler gets besides the request.</summary>
public sealed class AgentRequestContext
{
    internal AgentRequestContext(DialogService dialogs, RuntimeRequest request, DialogPresentation? presentation)
    {
        Dialogs = dialogs;
        Request = request;
        Presentation = presentation;
    }

    /// <summary>The dialog service to ask with.</summary>
    public DialogService Dialogs { get; }

    /// <summary>The request as the projection holds it: kind, summary, asking thread and depth.</summary>
    public RuntimeRequest Request { get; }

    /// <summary>The request's id. Use it as the dialog key so the dialog closes when the request ends.</summary>
    public string RequestId => Request.Id;

    /// <summary>The thread that raised the request; the answer goes to it. Null when the thread is not known.</summary>
    public ThreadKey? Asker => Request.Thread;

    /// <summary>Whether the request was read from history or the thread's state, rather than raised live.</summary>
    public bool IsRestored => Request.IsRestored;

    /// <summary>Where request dialogs are shown; null uses the dialog service's default.</summary>
    public DialogPresentation? Presentation { get; }

    internal bool IsMinimized { get; private set; }

    /// <summary>
    /// Keeps the request pending without an answer and lists it in <see cref="AgentRequests.Minimized"/>; return
    /// null from the handler after calling it.
    /// </summary>
    public void Minimize() => IsMinimized = true;

    /// <summary>Dialog options keyed by <see cref="RequestId"/>, so the dialog closes when the request ends.</summary>
    /// <param name="title">The dialog's navigation title.</param>
    public DialogShowOptions DialogOptions(string? title = null)
        => new() { Key = RequestId, Title = title, Presentation = Presentation };
}

/// <summary>A request minimized without an answer. It stays pending until reopened or answered elsewhere.</summary>
/// <param name="Request">The request.</param>
public sealed record MinimizedAgentRequest(RuntimeRequest Request)
{
    /// <summary>The request's id; pass it to <see cref="AgentRequests.ReopenAsync"/>.</summary>
    public string RequestId => Request.Id;

    /// <summary>What the request asks, for a list of waiting requests.</summary>
    public string Description => Request.Summary;
}

/// <summary>
/// Shows the requests pending in an <see cref="AgentThread"/>'s projection as dialogs, one at a time in arrival order,
/// and sends each answer to the thread that asked. Requests restored from history or the thread's state are shown too.
/// Dispose to stop.
/// </summary>
/// <remarks>
/// Built in: a permission is a choice among its options; questions are asked one step per question, and Escape
/// minimizes them (they stay pending, listed in <see cref="Minimized"/>, until <see cref="ReopenAsync"/>); a client
/// tool runs the handler registered with <see cref="ClientTool"/>, or is declined as unavailable. A request that leaves
/// the projection's pending requests (answered elsewhere, ended, or another thread shown) closes its dialog.
/// </remarks>
public sealed class AgentRequests : TuiModel, IDisposable
{
    private readonly AgentThread _thread;
    private readonly DialogService _dialogs;
    private readonly AgentRequestOptions _options;
    private readonly CancellationTokenSource _lifetime;
    private readonly Channel<Item> _queue = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<Type, RequestHandler> _handlers = [];
    private readonly Dictionary<string, Func<ClientToolInvokeRequestEvent, CancellationToken, ValueTask<object?>>> _clientTools =
        new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly HashSet<string> _answered = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _active = new(StringComparer.Ordinal);
    private IReadOnlyList<MinimizedAgentRequest> _minimized = [];
    private int _epoch;
    private int _disposed;

    internal AgentRequests(AgentThread thread, DialogService dialogs, AgentRequestOptions options)
    {
        _thread = thread;
        _dialogs = dialogs;
        _options = options;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(thread.Lifetime);
        thread.Changed += OnChanged;
        thread.Disposing += Dispose;
        _ = Task.Run(ProcessAsync);
        // Requests already pending are shown from the dispatcher's next turn, after handlers registered with
        // Handle and ClientTool right after this call.
        thread.Dispatcher.Post(Reconcile);
    }

    private delegate ValueTask<IAgentResponseEvent?> RequestHandler(
        AgentEvent request,
        AgentRequestContext context,
        CancellationToken cancellationToken);

    /// <summary>Requests minimized without an answer; they stay pending until reopened or answered elsewhere.</summary>
    public IReadOnlyList<MinimizedAgentRequest> Minimized => _minimized;

    /// <summary>
    /// Handles requests of type <typeparamref name="TRequest"/>, replacing the built-in handling. Return the answer, or
    /// null to leave the request pending (call <see cref="AgentRequestContext.Minimize"/> to list it in
    /// <see cref="Minimized"/>). Register handlers in the same dispatcher turn as
    /// <see cref="AgentThreadTui.ShowRequestsWith"/>, so requests already pending reach them.
    /// </summary>
    /// <param name="handler">Shows the request and returns the answer.</param>
    /// <returns>This instance.</returns>
    public AgentRequests Handle<TRequest>(
        Func<TRequest, AgentRequestContext, CancellationToken, ValueTask<IAgentResponseEvent?>> handler)
        where TRequest : AgentEvent, IAgentRequestEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
            _handlers[typeof(TRequest)] = (request, context, cancellationToken) => handler((TRequest)request, context, cancellationToken);
        return this;
    }

    /// <summary>
    /// Runs the client tool <paramref name="name"/> when the agent calls it. The result is sent as the tool's output:
    /// a string as text, tool result content as is, a <see cref="JsonElement"/> as JSON, null as no content, anything
    /// else as its text. An exception is sent as a failed call.
    /// </summary>
    /// <param name="name">The client tool's name.</param>
    /// <param name="run">Runs the tool.</param>
    /// <returns>This instance.</returns>
    public AgentRequests ClientTool(string name, Func<ClientToolInvokeRequestEvent, CancellationToken, ValueTask<object?>> run)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(run);
        lock (_gate)
            _clientTools[name] = run;
        return this;
    }

    /// <summary>
    /// Shows a minimized request again. Completes when it is answered, minimized again or ends; at once when no
    /// minimized request has the id.
    /// </summary>
    /// <param name="requestId">The request's id.</param>
    /// <param name="cancellationToken">Stops waiting; the request is still shown.</param>
    public Task ReopenAsync(string requestId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        MinimizedAgentRequest? minimized;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            minimized = _minimized.FirstOrDefault(candidate => candidate.RequestId == requestId);
            if (minimized is null)
                return Task.CompletedTask;
            _minimized = _minimized.Where(candidate => !ReferenceEquals(candidate, minimized)).ToArray();
            if (!TryQueue(minimized.Request, done))
                done.TrySetResult();
        }
        NotifyChanged();
        return done.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Stops showing requests and closes the open request dialog.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _thread.Changed -= OnChanged;
        _thread.Disposing -= Dispose;
        _queue.Writer.TryComplete();
        _lifetime.Cancel();
        CloseActive();
    }

    private void OnChanged(ThreadChangeSet changes)
    {
        if (changes.IsReset)
        {
            // Another thread is shown, or its history started again: start over from its pending requests.
            lock (_gate)
            {
                _epoch++;
                _queued.Clear();
                _answered.Clear();
                _minimized = [];
            }
            CloseActive();
            OnChanged();
        }
        if (changes.IsReset || (changes.State & ThreadStateChanges.PendingRequests) != 0)
            Reconcile();
    }

    // Runs on the dispatcher: shows requests that became pending and closes those no longer pending.
    private void Reconcile()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        var pending = _thread.Projection.PendingRequests;
        var ids = new HashSet<string>(pending.Select(static request => request.Id), StringComparer.Ordinal);
        var closing = new List<string>();
        var minimizedChanged = false;
        lock (_gate)
        {
            foreach (var request in pending)
            {
                if (_answered.Contains(request.Id) || _queued.Contains(request.Id) ||
                    _minimized.Any(candidate => candidate.RequestId == request.Id))
                    continue;
                TryQueue(request, null);
            }
            foreach (var (requestId, cancellation) in _active)
            {
                if (ids.Contains(requestId))
                    continue;
                cancellation.Cancel();
                closing.Add(requestId);
            }
            _queued.RemoveWhere(requestId => !ids.Contains(requestId) && !_active.ContainsKey(requestId));
            _answered.RemoveWhere(requestId => !ids.Contains(requestId));
            var kept = _minimized.Where(candidate => ids.Contains(candidate.RequestId)).ToArray();
            if (kept.Length != _minimized.Count)
            {
                _minimized = kept;
                minimizedChanged = true;
            }
        }
        foreach (var requestId in closing)
            _dialogs.Close(requestId);
        if (minimizedChanged)
            OnChanged();
    }

    private bool TryQueue(RuntimeRequest request, TaskCompletionSource? done)
    {
        if (!_queue.Writer.TryWrite(new Item(request, done, _epoch)))
            return false;
        _queued.Add(request.Id);
        return true;
    }

    private void CloseActive()
    {
        string[] closing;
        lock (_gate)
        {
            closing = _active.Keys.ToArray();
            foreach (var cancellation in _active.Values)
                cancellation.Cancel();
        }
        foreach (var requestId in closing)
            _dialogs.Close(requestId);
    }

    private async Task ProcessAsync()
    {
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                await ProcessAsync(item).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ProcessAsync(Item item)
    {
        var request = item.Request;
        CancellationTokenSource cancellation;
        lock (_gate)
        {
            if (item.Epoch != _epoch || !_queued.Contains(request.Id) || request.Status != RuntimeRequestStatus.Pending)
            {
                if (item.Epoch == _epoch)
                    _queued.Remove(request.Id);
                item.Done?.TrySetResult();
                return;
            }
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _active[request.Id] = cancellation;
        }

        var context = new AgentRequestContext(_dialogs, request, _options.Presentation);
        var keepQueued = false;
        try
        {
            if (Resolve(request.Event) is not { } handler)
                return;
            var response = await handler(request.Event, context, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (response is null)
            {
                if (context.IsMinimized)
                    Minimize(item);
                else
                    keepQueued = true; // Left pending on purpose: not shown again until it leaves and comes back.
                return;
            }

            var answered = await _thread.Actions.AnswerAsync(response, request.Thread, cancellation.Token).ConfigureAwait(false);
            if (answered.Status == AgentServiceStatus.Success && answered.Value is { Accepted: true })
            {
                lock (_gate)
                {
                    if (item.Epoch == _epoch)
                        _answered.Add(request.Id);
                }
                return;
            }
            _thread.ReportFault(new AgentThreadFault(
                AgentThreadFaultKind.Request,
                new InvalidOperationException(
                    $"The answer to request '{request.Id}' was not accepted: " +
                    $"{answered.Value?.Status.ToString() ?? answered.Status.ToString()}" +
                    $"{((answered.Value?.Message ?? answered.ErrorMessage) is { } detail ? $" ({detail})" : string.Empty)}."),
                request.Event));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The request ended, was answered elsewhere, or the thread changed.
        }
        catch (Exception exception)
        {
            _thread.ReportFault(new AgentThreadFault(AgentThreadFaultKind.Request, exception, request.Event));
        }
        finally
        {
            lock (_gate)
            {
                _active.Remove(request.Id);
                if (item.Epoch == _epoch && !keepQueued)
                    _queued.Remove(request.Id);
            }
            cancellation.Dispose();
            item.Done?.TrySetResult();
        }
    }

    private void Minimize(Item item)
    {
        lock (_gate)
        {
            if (item.Epoch != _epoch || item.Request.Status != RuntimeRequestStatus.Pending)
                return;
            _minimized = [.. _minimized, new MinimizedAgentRequest(item.Request)];
        }
        NotifyChanged();
    }

    private void NotifyChanged() => _ = _thread.RunOnDispatcherAsync(() =>
    {
        OnChanged();
        return true;
    });

    private RequestHandler? Resolve(AgentEvent request)
    {
        lock (_gate)
        {
            if (_handlers.TryGetValue(request.GetType(), out var custom))
                return custom;
        }
        return request switch
        {
            PermissionRequestEvent => (evt, context, cancellationToken) =>
                AskPermissionAsync((PermissionRequestEvent)evt, context, cancellationToken),
            UserQuestionRequestEvent => (evt, context, cancellationToken) =>
                AskQuestionsAsync((UserQuestionRequestEvent)evt, context, cancellationToken),
            ClientToolInvokeRequestEvent => (evt, context, cancellationToken) =>
                RunClientToolAsync((ClientToolInvokeRequestEvent)evt, cancellationToken),
            _ => null
        };
    }

    private async ValueTask<IAgentResponseEvent?> AskPermissionAsync(
        PermissionRequestEvent request,
        AgentRequestContext context,
        CancellationToken cancellationToken)
    {
        var title = _options.PermissionTitle?.Invoke(request) ?? RequestText.Permission(request);
        var picked = await context.Dialogs
            .ShowAsync(PromptFlow.Select(title, request.Choices, static choice => choice.Label), context.DialogOptions("Permission"), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!picked.IsSubmitted || picked.Value is not { } choice)
        {
            // Closing the dialog declines, as a dialog the user turned away from.
            return request.Choices.FirstOrDefault(static candidate => candidate.Kind == HPD.Agent.Permissions.PermissionDecisionKind.Deny) is { } deny
                ? new PermissionResponseEvent(request.RequestId, request.SourceName, deny.Id, "The permission dialog was closed.")
                : null;
        }

        if (choice.Kind != HPD.Agent.Permissions.PermissionDecisionKind.Feedback)
            return new PermissionResponseEvent(request.RequestId, request.SourceName, choice.Id);
        var feedback = await context.Dialogs
            .ShowAsync(PromptFlow.Text("Tell the agent what to do instead"), context.DialogOptions("Feedback"), cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new PermissionResponseEvent(
            request.RequestId,
            request.SourceName,
            choice.Id,
            feedback.IsSubmitted && !string.IsNullOrWhiteSpace(feedback.Value) ? feedback.Value : "No instructions were given.");
    }

    private static async ValueTask<IAgentResponseEvent?> AskQuestionsAsync(
        UserQuestionRequestEvent request,
        AgentRequestContext context,
        CancellationToken cancellationToken)
    {
        var questions = request.Questions;
        var answers = new QuestionAnswer?[questions.Length];
        var minimize = false;
        var result = await context.Dialogs.RunStepsAsync(answers, steps =>
        {
            for (var index = 0; index < questions.Length; index++)
            {
                var position = index;
                steps.Step(async (dialogs, state, stepCancellation) =>
                {
                    var step = await AskQuestionAsync(dialogs, context, questions[position], position, questions.Length, stepCancellation)
                        .ConfigureAwait(false);
                    if (step.Status == PromptResultStatus.Dismissed)
                    {
                        minimize = true;
                        return FlowStep.Cancel;
                    }
                    if (step.IsSubmitted)
                        state[position] = step.Value;
                    return step.ToStep();
                });
            }
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (result.IsSubmitted && answers.All(static answer => answer is not null))
        {
            var response = new QuestionResponseEvent(request.RequestId, request.SourceName, QuestionOutcome.Answered, answers!);
            QuestionValidation.ValidateResponse(questions, response);
            return response;
        }
        if (minimize || result.IsBack || result.IsDismissed)
            context.Minimize();
        return null;
    }

    private static async Task<PromptResult<QuestionAnswer>> AskQuestionAsync(
        DialogService dialogs,
        AgentRequestContext context,
        AgentQuestion question,
        int index,
        int count,
        CancellationToken cancellationToken)
    {
        var prompt = RequestText.Question(question, index, count);
        var options = context.DialogOptions(count == 1 ? "Question" : $"Question {index + 1}/{count}");
        if (question.Options is { Length: > 0 } choices)
        {
            if (question.Multiple)
            {
                var selected = await dialogs
                    .ShowAsync(PromptFlow.MultiSelect(prompt, choices, option => RequestText.Option(question, option)), options, cancellationToken)
                    .ConfigureAwait(false);
                if (!selected.IsSubmitted)
                    return new PromptResult<QuestionAnswer>(selected.Status, null, selected.Error);
                if (selected.Value is { Count: > 0 } picked)
                    return PromptResult<QuestionAnswer>.Submitted(new QuestionAnswer(question.Id, picked.Select(static option => option.Id).ToArray()));
            }
            else
            {
                var other = new QuestionOption("\u0000other", "Other…");
                var selected = await dialogs
                    .ShowAsync(PromptFlow.Select<QuestionOption>(prompt, [.. choices, other], option => RequestText.Option(question, option)), options, cancellationToken)
                    .ConfigureAwait(false);
                if (!selected.IsSubmitted || selected.Value is null)
                    return new PromptResult<QuestionAnswer>(selected.Status, null, selected.Error);
                if (!ReferenceEquals(selected.Value, other))
                    return PromptResult<QuestionAnswer>.Submitted(new QuestionAnswer(question.Id, [selected.Value.Id]));
            }
        }

        var text = await dialogs.ShowAsync(PromptFlow.Text(prompt), options, cancellationToken).ConfigureAwait(false);
        return text.IsSubmitted && text.Value is { } value
            ? PromptResult<QuestionAnswer>.Submitted(new QuestionAnswer(question.Id, [], value))
            : new PromptResult<QuestionAnswer>(text.Status, null, text.Error);
    }

    private async ValueTask<IAgentResponseEvent?> RunClientToolAsync(
        ClientToolInvokeRequestEvent request,
        CancellationToken cancellationToken)
    {
        Func<ClientToolInvokeRequestEvent, CancellationToken, ValueTask<object?>>? run;
        lock (_gate)
            _clientTools.TryGetValue(request.ToolName, out run);
        if (run is null)
        {
            // A request that names its client is that client's to answer.
            if (request.Target is { } target &&
                (!string.IsNullOrWhiteSpace(target.ResponderId) ||
                 !string.IsNullOrWhiteSpace(target.ResponderGroup) ||
                 target.RequiredCapabilities.Count > 0))
                return null;
            return new ClientToolInvokeOutcomeEvent
            {
                RequestId = request.RequestId,
                Outcome = ClientToolInvokeOutcomeKind.Rejected,
                ErrorMessage = $"The client tool '{request.ToolName}' is not available in this app."
            };
        }

        object? value;
        try
        {
            value = await run(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ClientToolInvokeOutcomeEvent
            {
                RequestId = request.RequestId,
                Outcome = ClientToolInvokeOutcomeKind.Failed,
                ErrorMessage = exception.Message
            };
        }

        return new ClientToolInvokeOutcomeEvent
        {
            RequestId = request.RequestId,
            Outcome = ClientToolInvokeOutcomeKind.Completed,
            Content = ToContent(value)
        };
    }

    private static IReadOnlyList<IToolResultContent> ToContent(object? value) => value switch
    {
        null => [],
        string text => [new HPD.Agent.ClientTools.TextContent(text)],
        IToolResultContent content => [content],
        IEnumerable<IToolResultContent> contents => contents.ToArray(),
        JsonElement json => [new HPD.Agent.ClientTools.JsonContent(json)],
        _ => [new HPD.Agent.ClientTools.TextContent(value.ToString() ?? string.Empty)]
    };

    private sealed record Item(RuntimeRequest Request, TaskCompletionSource? Done, int Epoch);
}
