using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Agent.ClientTools;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.TUI.Flows;
using HPD.TUI.Models;

namespace HPD.Agent.TUI;

/// <summary>
/// Shows an <see cref="AgentThread"/>'s requests as dialogs, one at a time in arrival order, and sends each answer to
/// the thread that asked. Requests pending when the thread is opened are shown too. Dispose to stop.
/// </summary>
/// <remarks>
/// Built in: a permission is a choice among its options; questions are asked one step per question, and Escape
/// minimizes them (they stay pending, listed in <see cref="Minimized"/>, until <see cref="ReopenAsync"/>); a client
/// tool runs the handler registered with <see cref="ClientTool"/>, or is declined as unavailable. A request that ends
/// without an answer, or is answered elsewhere, closes its dialog.
/// </remarks>
public sealed class AgentRequests : TuiModel, IDisposable
{
    private readonly AgentThread _thread;
    private readonly DialogService _dialogs;
    private readonly AgentRequestOptions _options;
    private readonly IDisposable _events;
    private readonly CancellationTokenSource _lifetime;
    private readonly Channel<Item> _queue = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Type, RequestHandler> _handlers = new();
    private readonly ConcurrentDictionary<string, Func<ClientToolInvokeRequestEvent, CancellationToken, ValueTask<object?>>> _clientTools =
        new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private readonly HashSet<string> _settled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _active = new(StringComparer.Ordinal);
    private IReadOnlyList<PendingAgentRequestDto> _minimized = [];
    private int _epoch;
    private int _disposed;

    internal AgentRequests(AgentThread thread, DialogService dialogs, AgentRequestOptions options)
    {
        _thread = thread;
        _dialogs = dialogs;
        _options = options;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(thread.Lifetime);
        _events = thread.On<AgentEvent>(OnEvent);
        thread.RequestsRestored += OnRestored;
        thread.Switched += OnSwitched;
        thread.Disposing += Dispose;
        foreach (var pending in thread.PendingRequests)
            Enqueue(pending.Request, AskerOf(pending.Request), restored: true);
        _ = Task.Run(ProcessAsync);
    }

    private delegate ValueTask<IAgentResponseEvent?> RequestHandler(
        AgentEvent request,
        AgentRequestContext context,
        CancellationToken cancellationToken);

    /// <summary>Requests minimized without an answer; they stay pending until reopened or answered elsewhere.</summary>
    public IReadOnlyList<PendingAgentRequestDto> Minimized => _minimized;

    /// <summary>
    /// Handles requests of type <typeparamref name="TRequest"/>, replacing the built-in handling. Return the answer, or
    /// null to leave the request pending (call <see cref="AgentRequestContext.Minimize"/> to list it in
    /// <see cref="Minimized"/>).
    /// </summary>
    /// <param name="handler">Shows the request and returns the answer.</param>
    /// <returns>This instance.</returns>
    public AgentRequests Handle<TRequest>(
        Func<TRequest, AgentRequestContext, CancellationToken, ValueTask<IAgentResponseEvent?>> handler)
        where TRequest : AgentEvent, IAgentRequestEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[typeof(TRequest)] = (request, context, cancellationToken) =>
            handler((TRequest)request, context, cancellationToken);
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
        PendingAgentRequestDto? pending;
        lock (_gate)
        {
            pending = _minimized.FirstOrDefault(candidate => AgentThread.RequestId(candidate) == requestId);
            if (pending is null)
                return Task.CompletedTask;
            _minimized = _minimized.Where(candidate => !ReferenceEquals(candidate, pending)).ToArray();
        }
        NotifyChanged();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(pending.Request, AskerOf(pending.Request), restored: false, done);
        return done.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Stops showing requests and closes the open request dialog.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _events.Dispose();
        _thread.RequestsRestored -= OnRestored;
        _thread.Switched -= OnSwitched;
        _thread.Disposing -= Dispose;
        _queue.Writer.TryComplete();
        _lifetime.Cancel();
        CancelActive();
    }

    private void OnEvent(AgentEvent evt, AgentEventContext context)
    {
        switch (evt)
        {
            case IAgentRequestEvent when context.IsLive:
                Enqueue(evt, context.Thread, restored: false);
                break;
            case IAgentResponseEvent response:
                Settle(response.RequestId);
                break;
            case AgentRequestTerminatedEvent terminated:
                Settle(terminated.RequestId);
                break;
        }
    }

    private void OnRestored(IReadOnlyList<PendingAgentRequestDto> pending)
    {
        foreach (var request in pending)
            Enqueue(request.Request, AskerOf(request.Request), restored: true);
    }

    private void OnSwitched()
    {
        lock (_gate)
        {
            _epoch++;
            _queued.Clear();
            _settled.Clear();
            _minimized = [];
        }
        CancelActive();
        OnChanged();
    }

    private void CancelActive()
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

    private void Enqueue(AgentEvent request, ThreadKey asker, bool restored, TaskCompletionSource? done = null)
    {
        if (request is not IAgentRequestEvent { RequestId: { Length: > 0 } requestId })
        {
            done?.TrySetResult();
            return;
        }
        lock (_gate)
        {
            if (_settled.Contains(requestId) || _queued.Contains(requestId) ||
                _minimized.Any(candidate => AgentThread.RequestId(candidate) == requestId) ||
                !_queue.Writer.TryWrite(new Item(request, requestId, asker, restored, done, _epoch)))
            {
                done?.TrySetResult();
                return;
            }
            _queued.Add(requestId);
        }
    }

    private void Settle(string requestId)
    {
        bool open;
        bool minimized;
        lock (_gate)
        {
            _settled.Add(requestId);
            minimized = _minimized.Any(candidate => AgentThread.RequestId(candidate) == requestId);
            if (minimized)
                _minimized = _minimized.Where(candidate => AgentThread.RequestId(candidate) != requestId).ToArray();
            open = _active.TryGetValue(requestId, out var cancellation);
            cancellation?.Cancel();
        }
        if (open)
            _dialogs.Close(requestId);
        if (minimized)
            NotifyChanged();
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
        CancellationTokenSource cancellation;
        lock (_gate)
        {
            if (item.Epoch != _epoch || _settled.Contains(item.RequestId))
            {
                if (item.Epoch == _epoch)
                    _queued.Remove(item.RequestId);
                item.Done?.TrySetResult();
                return;
            }
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _active[item.RequestId] = cancellation;
        }

        var context = new AgentRequestContext(_dialogs, item.RequestId, item.Asker, item.Restored, _options.Presentation);
        try
        {
            if (Resolve(item.Request) is not { } handler)
                return;
            var response = await handler(item.Request, context, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (response is null)
            {
                if (context.IsMinimized)
                    Minimize(item);
                return;
            }

            var answered = await _thread.Actions.AnswerAsync(response, item.Asker, cancellation.Token).ConfigureAwait(false);
            if (answered.Status == AgentServiceStatus.Success && answered.Value is { Accepted: true })
            {
                lock (_gate)
                    _settled.Add(item.RequestId);
                return;
            }
            _thread.ReportFault(new AgentThreadFault(
                AgentThreadFaultKind.Request,
                new InvalidOperationException(
                    $"The answer to request '{item.RequestId}' was not accepted: " +
                    $"{answered.Value?.Status.ToString() ?? answered.Status.ToString()}" +
                    $"{((answered.Value?.Message ?? answered.ErrorMessage) is { } detail ? $" ({detail})" : string.Empty)}."),
                item.Request));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The request ended, was answered elsewhere, or the thread changed.
        }
        catch (Exception exception)
        {
            _thread.ReportFault(new AgentThreadFault(AgentThreadFaultKind.Request, exception, item.Request));
        }
        finally
        {
            lock (_gate)
            {
                _active.Remove(item.RequestId);
                if (item.Epoch == _epoch)
                    _queued.Remove(item.RequestId);
            }
            cancellation.Dispose();
            item.Done?.TrySetResult();
        }
    }

    private void Minimize(Item item)
    {
        lock (_gate)
        {
            if (item.Epoch != _epoch || _settled.Contains(item.RequestId))
                return;
            _minimized = [.. _minimized, new PendingAgentRequestDto(item.Request, item.Request.Timestamp, item.Asker)];
        }
        NotifyChanged();
    }

    private void NotifyChanged() => _ = _thread.RunOnDispatcherAsync(() => OnChanged());

    private RequestHandler? Resolve(AgentEvent request)
    {
        if (_handlers.TryGetValue(request.GetType(), out var custom))
            return custom;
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

    private ThreadKey AskerOf(AgentEvent request)
        => !string.IsNullOrWhiteSpace(request.SessionId) && !string.IsNullOrWhiteSpace(request.ThreadId)
            ? new ThreadKey(request.SessionId, request.ThreadId)
            : _thread.Key ?? default;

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
        if (!_clientTools.TryGetValue(request.ToolName, out var run))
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

    private sealed record Item(
        AgentEvent Request,
        string RequestId,
        ThreadKey Asker,
        bool Restored,
        TaskCompletionSource? Done,
        int Epoch);
}
