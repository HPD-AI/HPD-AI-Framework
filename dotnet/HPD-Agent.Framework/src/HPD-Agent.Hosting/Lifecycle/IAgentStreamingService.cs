using HPD.Agent;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public interface IAgentStreamingService
{
    /// <summary>Opens an observation of one thread and the hierarchy selected beneath it.</summary>
    /// <param name="anchor">The complete session/thread key selecting the exact thread or hierarchy root.</param>
    /// <param name="hierarchy">The threads selected relative to <paramref name="anchor"/>; omission selects only the anchor.</param>
    /// <param name="cancellationToken">Cancels opening without affecting agent execution.</param>
    /// <remarks>
    /// Reading the observation replays every selected thread from a <see cref="ThreadSetCursor"/>, child threads
    /// included, and then follows their live events. Disposing it stops observation without stopping execution.
    /// </remarks>
    Task<AgentServiceResult<IThreadSetObservation>> ObserveThreadEventsAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        CancellationToken cancellationToken = default);

    /// <summary>Submits input to a thread. The input names the agent that runs it; none runs the default agent.</summary>
    Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default);

    Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default);

    Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(
        string sessionId,
        string threadId,
        AgentRunConfig? runConfig,
        CancellationToken cancellationToken = default);

    AgentInputEvent ApplyRouteScope(
        AgentInputEvent input,
        string sessionId,
        string threadId,
        string? threadExecutionId = null);
}
