namespace HPD.Agent;

/// <summary>
/// Thrown when a run names no thread and the session has threads but no main thread, for
/// example after main was deleted. The caller chooses the thread explicitly.
/// </summary>
public class AmbiguousThreadException : InvalidOperationException
{
    /// <summary>The session without a main thread.</summary>
    public string SessionId { get; }

    /// <summary>The thread IDs available in the session.</summary>
    public List<string> AvailableThreads { get; }

    public AmbiguousThreadException(string sessionId, List<string> threads)
        : base($"Session '{sessionId}' has no 'main' thread; its threads are {string.Join(", ", threads)}. " +
               $"Specify threadId to choose one.")
    {
        SessionId = sessionId;
        AvailableThreads = threads;
    }
}
