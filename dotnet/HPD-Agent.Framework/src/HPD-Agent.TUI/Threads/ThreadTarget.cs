namespace HPD.Agent.TUI.Threads;

/// <summary>
/// The thread an <see cref="AgentThread"/> shows: a draft that has no session yet, or an existing session's thread.
/// </summary>
public sealed record ThreadTarget
{
    private ThreadTarget(string? agentId, string? sessionId, string? threadId)
    {
        AgentId = agentId;
        SessionId = sessionId;
        ThreadId = threadId;
    }

    /// <summary>
    /// A thread that does not exist yet. The first submit creates its session and thread, then the target becomes
    /// <see cref="Existing"/>.
    /// </summary>
    /// <param name="agentId">The agent that runs the thread's input; null runs the default agent.</param>
    public static ThreadTarget Draft(string? agentId = null) =>
        new(string.IsNullOrWhiteSpace(agentId) ? null : agentId, null, null);

    /// <summary>An existing thread.</summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="threadId">The thread id.</param>
    /// <param name="agentId">The agent that runs submitted input; null runs the thread's running or default agent.</param>
    public static ThreadTarget Existing(string sessionId, string threadId, string? agentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        return new(string.IsNullOrWhiteSpace(agentId) ? null : agentId, sessionId, threadId);
    }

    /// <summary>The agent that runs submitted input; null for the default agent.</summary>
    public string? AgentId { get; }

    /// <summary>The session id; null for a draft.</summary>
    public string? SessionId { get; }

    /// <summary>The thread id; null for a draft.</summary>
    public string? ThreadId { get; }

    /// <summary>Whether the thread does not exist yet.</summary>
    public bool IsDraft => SessionId is null;

    /// <summary>The thread's key; null for a draft.</summary>
    public ThreadKey? Key => SessionId is { } session && ThreadId is { } thread ? new ThreadKey(session, thread) : null;
}
