using HPD.Agent;

namespace HPD.Agent.TUI.Runtime;

public sealed record AgentTuiThreadState(
    ThreadJournalCursor ObservedCursor,
    AgentTuiThreadExecution? ActiveExecution,
    IReadOnlyList<AgentEvent> PendingRequests);

/// <summary>Describes admission of a TUI semantic input.</summary>
public sealed record AgentTuiSubmitResult(
    AgentInputDisposition Disposition,
    string? ThreadExecutionId = null,
    AgentTuiThreadExecution? ActiveExecution = null);

/// <summary>Events the TUI applies together.</summary>
/// <param name="Events">The events, in order.</param>
/// <param name="DeliveryMode">Whether they are history, catch-up, or live.</param>
/// <param name="InitialObservedCursor">The thread position the TUI's state was loaded at.</param>
/// <param name="Cursor">The position after the last event, per observed thread; observation resumes from it.</param>
public sealed record AgentTuiEventBatch(
    IReadOnlyList<AgentEvent> Events,
    AgentTuiEventDeliveryMode DeliveryMode,
    ThreadJournalCursor InitialObservedCursor,
    ThreadSetCursor Cursor);

public enum AgentTuiEventDeliveryMode
{
    Historical,
    CatchUp,
    Live
}

internal sealed class AgentTuiThreadJournalNotFoundException(string message)
    : InvalidOperationException(message);
