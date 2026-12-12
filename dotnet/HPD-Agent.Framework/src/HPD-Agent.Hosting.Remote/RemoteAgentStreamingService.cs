using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Streaming over the server's <c>/inputs</c>, <c>/state</c>, <c>/events</c> and <c>/context-usage</c> routes. Not implemented yet.</summary>
internal sealed class RemoteAgentStreamingService(RemoteContext context) : IAgentStreamingService
{
    private readonly RemoteContext _context = context;

    public Task<AgentServiceResult<IThreadSetObservation>> ObserveThreadEventsAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(
        string sessionId,
        string threadId,
        AgentRunConfig? runConfig,
        CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public AgentInputEvent ApplyRouteScope(
        AgentInputEvent input,
        string sessionId,
        string threadId,
        string? threadExecutionId = null) =>
        throw new NotImplementedException();
}
