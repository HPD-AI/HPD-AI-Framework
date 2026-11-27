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
/// Reads thread executions through <see cref="Agent.Executions"/>, the same owner standalone runs,
/// subagents, goals, and parent questions use.
/// </summary>
internal static class HostedThreadExecutions
{
    internal static async ValueTask<ThreadExecutionState?> FindActiveAsync(
        Agent runtime,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken)
    {
        var active = await runtime.Executions
            .GetActiveAsync(new ThreadKey(sessionId, threadId), cancellationToken)
            .ConfigureAwait(false);
        return ToState(active, sessionId, threadId);
    }

    internal static ThreadExecutionState? ToState(ActiveThreadExecutionLookup active, string sessionId, string threadId) =>
        active is { IsActive: true, ThreadExecutionId: { } executionId, Agent: { } agent }
            ? new ThreadExecutionState(executionId, agent.AgentId, sessionId, threadId, active.StartedAt ?? DateTimeOffset.UtcNow)
            {
                Agent = agent
            }
            : null;
}
