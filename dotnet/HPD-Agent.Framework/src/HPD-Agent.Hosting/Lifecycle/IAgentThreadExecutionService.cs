using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public interface IAgentThreadExecutionService
{
    Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default);

    Task<AgentServiceResult<ThreadExecutionDto>> GetExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default);

    Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default);

    Task<AgentServiceResult<ThreadExecutionDto>> StartQueuedWorkAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default);
}
