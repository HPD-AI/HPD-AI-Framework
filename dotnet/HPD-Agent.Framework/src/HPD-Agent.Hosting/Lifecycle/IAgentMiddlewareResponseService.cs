namespace HPD.Agent.Hosting.Lifecycle;

public interface IAgentMiddlewareResponseService
{
    Task<AgentServiceResult<AgentRespondResult>> AnswerRequestAsync(
        string sessionId,
        string threadId,
        IAgentResponseEvent response,
        CancellationToken cancellationToken = default);
}
