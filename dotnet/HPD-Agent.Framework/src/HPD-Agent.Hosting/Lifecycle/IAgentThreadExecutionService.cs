using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public interface IAgentThreadExecutionService
{
    Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists one agent's executions across sessions, newest first.</summary>
    /// <param name="agentId">The agent whose executions to list.</param>
    /// <param name="sessionId">Limits the list to one session, or null for every session.</param>
    /// <param name="limit">The most executions to return, or null for all.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> QueryExecutionsAsync(
        string agentId,
        string? sessionId,
        int? limit,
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

}
