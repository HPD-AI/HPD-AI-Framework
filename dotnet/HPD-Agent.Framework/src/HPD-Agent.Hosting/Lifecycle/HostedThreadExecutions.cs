namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>The live execution of one thread.</summary>
public sealed record ThreadExecutionState(
    string ThreadExecutionId,
    string AgentId,
    string SessionId,
    string ThreadId,
    DateTimeOffset StartedAt)
{
    /// <summary>The agent running the execution.</summary>
    internal Agent? Agent { get; init; }
}

/// <summary>
/// Reads and admits thread executions through the store's one <see cref="IThreadExecutionController"/>,
/// the same owner standalone runs, subagents, goals, and parent questions use.
/// </summary>
internal static class HostedThreadExecutions
{
    internal static async ValueTask<ThreadExecutionState?> FindActiveAsync(
        ISessionStore store,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken)
    {
        var active = await ThreadExecutionControllerRegistry.For(store)
            .FindActiveAsync(new ThreadKey(sessionId, threadId), cancellationToken)
            .ConfigureAwait(false);
        return active is { IsActive: true, ThreadExecutionId: { } executionId, Agent: { } agent }
            ? new ThreadExecutionState(executionId, agent.AgentId, sessionId, threadId, active.StartedAt ?? DateTimeOffset.UtcNow)
            {
                Agent = agent
            }
            : null;
    }

    /// <summary>
    /// Acquires the thread for new work and returns the reservation the agent runs it under, or the
    /// active execution's id when the thread is busy. The lease commits the execution's start now and
    /// its finish when the run ends.
    /// </summary>
    internal static async ValueTask<(CoordinatorWorkReservation? Reservation, ThreadExecutionState? Execution, string? ActiveThreadExecutionId)> TryAdmitAsync(
        ISessionStore store,
        Agent agent,
        string agentId,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken)
    {
        var controller = ThreadExecutionControllerRegistry.For(store);
        var thread = new ThreadKey(sessionId, threadId);
        var executionId = Guid.NewGuid().ToString("N");
        var acquired = await controller.TryAcquireAsync(new ThreadExecutionStartRequest(thread, executionId, agent), cancellationToken)
            .ConfigureAwait(false);
        if (!acquired.Acquired || acquired.Lease is not { } lease)
            return (null, null, acquired.ActiveThreadExecutionId);

        var reservation = new CoordinatorWorkReservation(agentId, sessionId, threadId, executionId);
        reservation.BindPromotion(
            static _ => ValueTask.CompletedTask,
            (outcome, error, token) => controller.ReleaseAsync(
                lease,
                new ThreadExecutionTerminalResult(outcome, error?.GetType().Name, error?.Message),
                token));
        return (reservation, new ThreadExecutionState(executionId, agentId, sessionId, threadId, lease.StartedAt) { Agent = agent }, null);
    }

    internal static ValueTask ReleaseUnstartedAsync(
        ISessionStore store,
        CoordinatorWorkReservation reservation,
        Exception error) =>
        reservation.FinishAsync(ThreadExecutionOutcome.Failed, error, CancellationToken.None);
}
