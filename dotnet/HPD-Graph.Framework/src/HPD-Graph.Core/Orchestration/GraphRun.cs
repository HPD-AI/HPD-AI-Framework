using System.Collections.Concurrent;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;

namespace HPD.Graph.Core.Orchestration;

/// <summary>
/// One graph being scheduled within an execution: the top-level graph, or a sub-graph or map item, whose nodes are
/// journaled under <see cref="Prefix"/> in the execution's one journal.
/// </summary>
internal sealed class GraphRun
{
    internal required GraphJournalWriter Journal { get; init; }

    /// <summary>Path of the container followed by '/', or empty for the top-level graph.</summary>
    internal string Prefix { get; init; } = string.Empty;

    /// <summary>Entries at or before this sequence belong to an earlier run of the container and are not replayed.</summary>
    internal long Floor { get; init; } = -1;

    /// <summary>Per-node limits, shared by every graph of the execution.</summary>
    internal required ConcurrentDictionary<string, SemaphoreSlim> Gates { get; init; }

    /// <summary>The graph's own limit on bodies running at once.</summary>
    internal SemaphoreSlim? Bodies { get; init; }

    internal bool IsRoot => Prefix.Length == 0;

    /// <summary>Set once execution_ended is written.</summary>
    internal bool Ended { get; set; }

    /// <summary>The loop edges followed at the end of the last pass, whose delays their targets wait out.</summary>
    internal IReadOnlyList<Edge> TriggeredBackEdges { get; set; } = [];

    internal string PathOf(string nodeId) => Prefix + nodeId;

    internal string GraphPath => Prefix.TrimEnd('/');

    internal GraphRun Nested(string containerPath, long floor, int? maxParallel) => new()
    {
        Journal = Journal,
        Prefix = containerPath + "/",
        Floor = floor,
        Gates = Gates,
        Bodies = maxParallel is { } limit ? new SemaphoreSlim(limit, limit) : null
    };

    internal SemaphoreSlim? GateFor(Abstractions.Graph.Graph graph, Node node) => node.MaxParallelExecutions is { } limit
        ? Gates.GetOrAdd(graph.Id + "\n" + node.Id, _ => new SemaphoreSlim(limit, limit))
        : null;
}

/// <summary>What the scheduler knows about one node body, carried on the isolated copy it runs on.</summary>
internal sealed class NodeRun
{
    internal required GraphRun Run { get; init; }

    internal required Node Node { get; init; }

    internal required string Path { get; init; }

    internal required int Iteration { get; init; }

    internal int Attempt { get; set; } = 1;

    internal long StartedSequence { get; set; } = -1;

    /// <summary>The latest suspension recorded for this run of the node before the execution was resumed.</summary>
    internal NodeSuspendedEntry? RecordedSuspension { get; set; }

    /// <summary>The answer recorded for <see cref="RecordedSuspension"/>.</summary>
    internal SuspensionAnsweredEntry? RecordedAnswer { get; set; }

    /// <summary>The latest poll recorded for this run of the node before the execution was resumed.</summary>
    internal PollAttemptedEntry? RecordedPoll { get; set; }

    /// <summary>Events reported when the node settles, with the settled entry's sequence.</summary>
    internal List<GraphEvent> Deferred { get; } = [];

    internal GraphNodeOutcome Outcome { get; set; } = GraphNodeOutcome.Succeeded;

    internal Exception? Error { get; set; }

    internal string? ErrorCode { get; set; }

    internal void Settle(GraphNodeOutcome outcome, Exception? error = null, string? code = null)
    {
        Outcome = outcome;
        Error = error;
        ErrorCode = code;
    }
}

/// <summary>Thrown when a node settles as cancelled: the execution ends as cancelled.</summary>
internal sealed class GraphNodeCancelledException(string message) : OperationCanceledException(message);
