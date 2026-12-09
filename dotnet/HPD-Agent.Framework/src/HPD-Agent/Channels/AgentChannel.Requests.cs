using HPD.Events;

namespace HPD.Agent.Channels;

public sealed partial class AgentChannel
{
    // An interrupt with no target records the execution it resolved to under this key, so a repeat cancels that one.
    private const string InterruptTargetReceiptPrefix = "channel-interrupt:";

    /// <summary>
    /// Answers a pending request in the channel's conversation, such as a permission or a question. The request's own
    /// session, thread and execution are used, and <paramref name="by"/> is stored with the response as who answered,
    /// unless the response names a responder of its own.
    /// </summary>
    /// <remarks>
    /// Build <paramref name="response"/> with the request's <see cref="ChannelRequestPrompt.CreateChoiceResponse"/> or
    /// <see cref="ChannelRequestPrompt.CreateAnswersResponse"/>, or as the response event the request expects.
    /// </remarks>
    /// <param name="requestId">The request to answer.</param>
    /// <param name="response">The response event; it must implement <see cref="IAgentResponseEvent"/>.</param>
    /// <param name="by">Who answered.</param>
    /// <param name="cancellationToken">Cancels the answer.</param>
    /// <returns>
    /// The result. <see cref="AgentRespondStatus.NotFound"/> when no request with <paramref name="requestId"/> is
    /// pending in the channel's scope (see <see cref="GetPendingRequests"/>), including one already answered.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="response"/> is not a response event, or it answers another request.
    /// </exception>
    public async ValueTask<AgentRespondResult> RespondAsync(
        string requestId,
        AgentEvent response,
        ChannelParticipant by,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(by);
        if (response is not IAgentResponseEvent answer)
            throw new ArgumentException(
                $"'{response.GetType().Name}' is not a response event. Build the response with the request prompt's " +
                "CreateChoiceResponse or CreateAnswersResponse.",
                nameof(response));
        if (!string.Equals(answer.RequestId, requestId, StringComparison.Ordinal))
            throw new ArgumentException(
                $"The response answers request '{answer.RequestId}', not '{requestId}'. Build the response from the " +
                "prompt of the request you answer.",
                nameof(response));

        var pending = GetPendingRequests().FirstOrDefault(pending =>
            string.Equals(pending.RequestId, requestId, StringComparison.Ordinal));
        if (pending?.Snapshot.Request is not AgentEvent request)
            return new AgentRespondResult(
                AgentRespondStatus.NotFound,
                requestId,
                $"No request '{requestId}' is pending in channel '{Key}'. It was answered or ended, or it belongs to " +
                "another conversation.");

        var result = await _runtime.RunAsync(
                new RespondInputEvent
                {
                    Response = response,
                    SessionId = request.SessionId,
                    ThreadId = request.ThreadId,
                    ThreadExecutionId = request.ThreadExecutionId,
                    ResponderId = by.Id
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ((AgentInputResult.Responded)result).Result;
    }

    /// <summary>
    /// The requests pending in the channel's conversation: on any thread of its session, or, for a channel attached
    /// to a thread, on that thread and the threads beneath it, such as a subagent's. Each comes with the prompt a
    /// reader gets in <see cref="ChannelOutput.Request"/>, so an adapter that attaches or resumes can show it and answer
    /// it with <see cref="RespondAsync"/>.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    public IReadOnlyList<ChannelPendingRequest> GetPendingRequests()
    {
        ThrowIfClosed();
        var pending = Scope is ChannelScope.Thread attached
            ? _runtime.GetPendingRequests(attached.Key, AgentEventHierarchy.ThreadAndDescendants)
            : _runtime.GetPendingRequests(Scope.SessionId);
        return pending
            .Select(snapshot => new ChannelPendingRequest(
                snapshot.Session.RequestId,
                snapshot,
                snapshot.Request is IAgentRequestEvent request ? _owner.CreatePrompt(request) : null))
            .ToArray();
    }

    /// <summary>
    /// Cancels a turn of the channel's conversation, such as when a caller talks over the reply. It cancels
    /// <paramref name="threadExecutionId"/>, or the turn running on the conversation thread (see
    /// <see cref="ResolveAsync"/>) when null.
    /// </summary>
    /// <remarks>
    /// Repeating an interrupt with the same <paramref name="interruptId"/> answers with the first result and cancels
    /// nothing new. Without a target, the first call records the turn it found before cancelling it, so a repeat
    /// never cancels a turn that started later.
    /// </remarks>
    /// <param name="interruptId">The interrupt's own ID, unique per interrupt; a retry passes the same one.</param>
    /// <param name="threadExecutionId">The turn to cancel; null cancels the turn running now.</param>
    /// <param name="reason">Why it was interrupted; recorded with the cancellation.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The disposition and the turn: <see cref="AgentInputDisposition.Accepted"/> when it was cancelled,
    /// <see cref="AgentInputDisposition.NoActiveExecution"/> when nothing ran, and
    /// <see cref="AgentInputDisposition.ActiveExecutionMismatch"/> when another turn runs than the one named.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    public async ValueTask<AgentInputResult.Control> InterruptAsync(
        string interruptId,
        string? threadExecutionId = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(interruptId);
        var thread = (await ResolveAsync(null, cancellationToken).ConfigureAwait(false)).Thread;
        var target = threadExecutionId
            ?? await ResolveInterruptTargetAsync(thread, interruptId, cancellationToken).ConfigureAwait(false);
        if (target is null)
            return new AgentInputResult.Control(AgentInputDisposition.NoActiveExecution, null);

        var result = await _runtime.RunAsync(
                new CancelInputEvent
                {
                    ClientInputId = interruptId,
                    SessionId = thread.SessionId,
                    ThreadId = thread.ThreadId,
                    ThreadExecutionId = target,
                    Reason = reason
                },
                cancellationToken)
            .ConfigureAwait(false);
        return (AgentInputResult.Control)result;
    }

    // The turn running on the thread when the interrupt first arrived, or null when none ran. The first call records
    // it, and a repeat reads the recorded one instead of whatever runs now.
    private async ValueTask<string?> ResolveInterruptTargetAsync(
        ThreadKey thread,
        string interruptId,
        CancellationToken cancellationToken)
    {
        var active = await _runtime.Executions.GetActiveAsync(thread, cancellationToken).ConfigureAwait(false);
        var recording = await _runtime.SessionStore.RecordInputReceiptAsync(
                thread.SessionId,
                new InputReceipt(
                    InterruptTargetReceiptPrefix + interruptId,
                    DateTimeOffset.UtcNow,
                    active.IsActive ? active.ThreadExecutionId : null),
                _runtime.SessionStoreOptions.InputReceipts,
                cancellationToken)
            .ConfigureAwait(false);
        return recording.Receipt.Result;
    }
}
