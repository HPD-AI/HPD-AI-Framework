namespace HPD.Agent.TUI.Threads;

/// <summary>
/// The thread an <see cref="AgentThread"/> applies its events on: an application's UI thread or event loop.
/// </summary>
public interface IThreadDispatcher
{
    /// <summary>Whether the caller is on the dispatcher.</summary>
    bool CheckAccess();

    /// <summary>Runs <paramref name="action"/> on the dispatcher later, in order.</summary>
    /// <param name="action">The work.</param>
    /// <exception cref="InvalidOperationException">The dispatcher is not running yet; the post is retried.</exception>
    void Post(Action action);
}

/// <summary>Settings for <see cref="AgentThread.OpenAsync"/>.</summary>
public sealed record AgentThreadOptions
{
    /// <summary>The threads observed beneath the target thread. Defaults to the thread alone.</summary>
    public AgentEventHierarchy Hierarchy { get; init; } = AgentEventHierarchy.ExactThread;

    /// <summary>Whether the thread's history is read before its live events. Defaults to true.</summary>
    public bool LoadHistory { get; init; } = true;

    /// <summary>The extensions the thread's projection runs.</summary>
    public IReadOnlyList<ThreadEventExtension> Extensions { get; init; } = [];
}

/// <summary>Whether an <see cref="AgentThread"/> is receiving its thread's events.</summary>
public enum AgentThreadFeed
{
    /// <summary>There is nothing to observe yet: the target is a draft that the first message creates.</summary>
    Idle,

    /// <summary>The thread is being opened; its history and state are on the way.</summary>
    Connecting,

    /// <summary>The thread's events are arriving.</summary>
    Live,

    /// <summary>Observing failed and is retried with backoff; the failure was reported through <see cref="AgentThread.Faulted"/>.</summary>
    Reconnecting,

    /// <summary>The thread no longer exists; nothing more arrives.</summary>
    Stopped
}

/// <summary>What failed in an <see cref="AgentThread"/>.</summary>
public enum AgentThreadFaultKind
{
    /// <summary>
    /// A listener of <see cref="AgentThread.Changed"/> or an extension threw; it was disabled and the others keep
    /// running.
    /// </summary>
    Handler,

    /// <summary>Observing the thread failed; the thread reconnects unless it no longer exists.</summary>
    Feed,

    /// <summary>Showing or answering a request failed; the request stays pending.</summary>
    Request
}

/// <summary>A failure reported by <see cref="AgentThread.Faulted"/>.</summary>
/// <param name="Kind">What failed.</param>
/// <param name="Exception">The failure.</param>
/// <param name="Event">The event being applied, when there was one.</param>
public sealed record AgentThreadFault(AgentThreadFaultKind Kind, Exception Exception, AgentEvent? Event = null);
