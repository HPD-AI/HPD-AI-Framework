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
/// Reads thread executions from the store's one <see cref="IThreadExecutionController"/>,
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
}
