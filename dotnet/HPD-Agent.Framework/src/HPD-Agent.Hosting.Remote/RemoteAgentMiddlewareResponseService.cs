using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Middleware responses over the server's middleware response routes. Not implemented yet.</summary>
internal sealed class RemoteAgentMiddlewareResponseService(RemoteContext context) : IAgentMiddlewareResponseService
{
    private readonly RemoteContext _context = context;

    public Task<AgentServiceResult<AgentRespondResult>> AnswerRequestAsync(
        string sessionId,
        string threadId,
        IAgentResponseEvent response,
        CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();
}
