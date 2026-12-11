namespace HPD.Agent;

/// <summary>
/// Thrown when a run, channel input or <see cref="AgentRuntime.OpenSessionAsync"/> names no thread and the session has
/// no first thread to use: it was deleted, or the session was stored without one and already has threads. The caller
/// names the thread.
/// </summary>
public class AmbiguousThreadException : InvalidOperationException
{
    /// <summary>The session that has no first thread to use.</summary>
    public string SessionId { get; }

    /// <summary>The thread IDs available in the session.</summary>
    public List<string> AvailableThreads { get; }

    public AmbiguousThreadException(string sessionId, List<string> threads)
        : base(threads.Count == 0
            ? $"Session '{sessionId}' has no first thread and no other threads. Create a thread and name it."
            : $"Session '{sessionId}' has no first thread; its threads are {string.Join(", ", threads)}. " +
              "Specify threadId to choose one.")
    {
        SessionId = sessionId;
        AvailableThreads = threads;
    }
}
