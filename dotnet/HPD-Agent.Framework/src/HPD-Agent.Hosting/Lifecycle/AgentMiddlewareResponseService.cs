namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentMiddlewareResponseService : IAgentMiddlewareResponseService
{
    private readonly HPDAgentHost _host;

    public AgentMiddlewareResponseService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<AgentServiceResult<AgentRespondResult>> AnswerRequestAsync(
        string sessionId,
        string threadId,
        IAgentResponseEvent response,
        CancellationToken cancellationToken = default)
    {
        if (await _host.Store.LoadSessionAsync(sessionId, cancellationToken) == null)
            return AgentServiceResult<AgentRespondResult>.NotFoundWith(
                ThreadServiceErrorCodes.SessionNotFound,
                $"Session '{sessionId}' was not found.");
        if (await _host.Store.GetThreadAsync(new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false) == null)
            return AgentServiceResult<AgentRespondResult>.NotFoundWith(
                ThreadServiceErrorCodes.ThreadNotFound,
                $"Thread '{threadId}' was not found in session '{sessionId}'.");

        if (response is not AgentEvent agentResponse)
            throw new ArgumentException("Hosted request responses must be AgentEvents.", nameof(response));

        var scopedResponse = (IAgentResponseEvent)(agentResponse with
        {
            SessionId = string.IsNullOrWhiteSpace(agentResponse.SessionId) ? sessionId : agentResponse.SessionId,
            ThreadId = string.IsNullOrWhiteSpace(agentResponse.ThreadId) ? threadId : agentResponse.ThreadId
        });
        // The runtime finds the waiter on whichever of its agents raised the request.
        var answered = await _host.Runtime.RunAsync(new RespondInputEvent { Response = (AgentEvent)scopedResponse }, cancellationToken)
            .ConfigureAwait(false);
        var result = ((AgentInputResult.Responded)answered).Result;

        if (result.Status == AgentRespondStatus.NotFound)
        {
            return AgentServiceResult<AgentRespondResult>.Success(
                await ClassifyUnavailableResponseAsync(
                    sessionId, threadId, response.RequestId, cancellationToken).ConfigureAwait(false));
        }

        return AgentServiceResult<AgentRespondResult>.Success(result);
    }

    private async Task<AgentRespondResult> ClassifyUnavailableResponseAsync(
        string sessionId,
        string threadId,
        string requestId,
        CancellationToken cancellationToken)
    {
        var journal = await _host.Store.CollectThreadEventsAsync(
            new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false) ?? [];
        var active = await _host.Runtime.Executions
            .GetActiveAsync(new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false);
        var activeExecutionId = active.IsActive ? active.ThreadExecutionId : null;
        return AgentRequestProjector.ClassifyResponseAttempt(
            journal,
            requestId,
            activeExecutionId);
    }
}
