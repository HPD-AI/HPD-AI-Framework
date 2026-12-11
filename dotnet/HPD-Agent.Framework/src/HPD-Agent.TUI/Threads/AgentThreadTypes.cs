namespace HPD.Agent.TUI;

/// <summary>Settings for <see cref="AgentThread.OpenAsync"/>.</summary>
public sealed record AgentThreadOptions
{
    /// <summary>The threads observed beneath the target thread. Defaults to the thread alone.</summary>
    public AgentEventHierarchy Hierarchy { get; init; } = AgentEventHierarchy.ExactThread;

    /// <summary>Whether the thread's history is read before its live events. Defaults to true.</summary>
    public bool LoadHistory { get; init; } = true;
}

/// <summary>Events applied together in one dispatcher turn.</summary>
/// <param name="Events">The events, oldest first.</param>
/// <param name="IsLive">False for history read before the observation followed live events, or caught up after a reconnect.</param>
/// <param name="Cursor">The position after the last event.</param>
public sealed record AgentEventBatch(IReadOnlyList<AgentEvent> Events, bool IsLive, ThreadSetCursor Cursor);

/// <summary>Where one event came from.</summary>
/// <param name="IsLive">False for history; true for events that happened while observed.</param>
/// <param name="Cursor">The position after the event.</param>
/// <param name="Thread">The thread that raised the event; answers to its requests go to this thread.</param>
/// <param name="Depth">0 for the observed thread, plus 1 for each subagent level beneath it.</param>
public readonly record struct AgentEventContext(bool IsLive, ThreadSetCursor Cursor, ThreadKey Thread, int Depth);

/// <summary>What failed in an <see cref="AgentThread"/>.</summary>
public enum AgentThreadFaultKind
{
    /// <summary>An event handler threw; it was disabled and the others keep running.</summary>
    Handler,

    /// <summary>Observing the thread failed; the thread reconnects unless it no longer exists.</summary>
    Feed,

    /// <summary>Showing or answering a request failed; the request stays pending.</summary>
    Request
}

/// <summary>A failure reported by <see cref="AgentThread.Faulted"/>.</summary>
/// <param name="Kind">What failed.</param>
/// <param name="Exception">The failure.</param>
/// <param name="Event">The event being handled, when there was one.</param>
public sealed record AgentThreadFault(AgentThreadFaultKind Kind, Exception Exception, AgentEvent? Event = null);
