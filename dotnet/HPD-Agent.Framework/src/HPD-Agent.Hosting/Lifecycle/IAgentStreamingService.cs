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
    /// <remarks>
    /// A <see cref="CancelInputEvent"/> cancels work of this thread only and completes within the call. Naming no
    /// execution or operation cancels the execution running on the thread, or answers
    /// <see cref="AgentInputDisposition.NoActiveExecution"/>; a repeat with the same
    /// <see cref="AgentInputEvent.ClientInputId"/> never cancels an execution that started later. Naming both is
    /// refused as <c>CancelTargetAmbiguous</c>, and an operation not running on the thread is not found.
    /// </remarks>
    Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
        string sessionId,
        string threadId,
        AgentInputEvent input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a thread's state: its journal head and active execution, and the requests pending on the threads
    /// <paramref name="hierarchy"/> selects, so a caller that observes a hierarchy restores the requests of every
    /// thread it observes, a subagent's included.
    /// </summary>
    /// <param name="anchor">The thread whose head and active execution are read, and the hierarchy's root.</param>
    /// <param name="hierarchy">
    /// The threads whose pending requests are returned, as in <see cref="ObserveThreadEventsAsync"/>; omission selects
    /// only the anchor. Each request carries the thread that asked it, where its answer goes.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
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
