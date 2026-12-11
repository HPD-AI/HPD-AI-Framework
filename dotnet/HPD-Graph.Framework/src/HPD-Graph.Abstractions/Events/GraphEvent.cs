using HPD.Events;

namespace HPD.Graph.Abstractions.Events;

/// <summary>
/// Base class for graph-specific events.
/// Inherits from HPD.Events.Event to participate in unified event streaming.
/// </summary>
public abstract record GraphEvent : Event
{
    /// <summary>
    /// Graph execution context (graph-specific field).
    /// Contains graph ID, execution state, and metadata.
    /// </summary>
    public GraphExecutionContext? GraphContext { get; init; }

    /// <summary>
    /// The sequence number of the journal entry the event reports, so an observer can rebuild state from events or
    /// from the journal and get the same answer. Null for an event that reports no journal entry.
    /// </summary>
    public long? JournalSequence { get; init; }
}

/// <summary>
/// Graph execution context attached to graph events.
/// Provides graph-level metadata for event consumers.
/// </summary>
public sealed record GraphExecutionContext
{
    /// <summary>
    /// Unique identifier for this graph execution.
    /// </summary>
    public required string GraphId { get; init; }

    /// <summary>The execution the event came from. An inner graph's names the node that ran it, and a map item's index.</summary>
    public string? ExecutionId { get; init; }

    /// <summary>
    /// Total number of nodes in the graph.
    /// </summary>
    public int TotalNodes { get; init; }

    /// <summary>
    /// Number of nodes completed so far.
    /// </summary>
    public int CompletedNodes { get; init; }

    /// <summary>
    /// Additional metadata for cross-domain scenarios.
    /// </summary>
    public IReadOnlyDictionary<string, object>? Metadata { get; init; }
}
