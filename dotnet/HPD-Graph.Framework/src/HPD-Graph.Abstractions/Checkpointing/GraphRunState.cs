using System.Text.Json;

namespace HPD.Graph.Abstractions.Checkpointing;

/// <summary>
/// Everything a run knows besides which nodes completed, so that a resumed run decides what the interrupted one would
/// have: channel values (outputs, inputs, loop and traversal state), how each node ended, and what was waiting.
/// </summary>
public sealed record GraphRunState
{
    public Dictionary<string, JsonElement> Channels { get; init; } = new();

    public Dictionary<string, NodeEnding> Endings { get; init; } = new();

    public Dictionary<string, int> ExecutionCounts { get; init; } = new();

    public Dictionary<string, List<string>> Tags { get; init; } = new();

    public Dictionary<string, string> OutputHashes { get; init; } = new();

    /// <summary>The nodes that failed, with their errors.</summary>
    public Dictionary<string, string> Failures { get; init; } = new();

    /// <summary>Where a graph with loops had got to.</summary>
    public LoopPosition? Loop { get; init; }

    /// <summary>
    /// The outputs, by port, of nodes that had run and were waiting for approval. A resumed run asks again and does
    /// not run them again.
    /// </summary>
    public Dictionary<string, Dictionary<int, Dictionary<string, JsonElement>>> AwaitingApproval { get; init; } = new();
}

/// <summary>How a node ended: <c>success</c>, <c>skipped</c>, or <c>failure</c>.</summary>
public sealed record NodeEnding(string Kind, string? Message = null, string? SkipReason = null);

/// <param name="Iteration">The pass the graph is on.</param>
/// <param name="Nodes">The nodes that pass runs.</param>
/// <param name="PreviousHashes">
/// The output hashes from before the pass, which decide whether a loop edge's source changed. Null between passes.
/// </param>
public sealed record LoopPosition(
    int Iteration,
    List<string> Nodes,
    Dictionary<string, string>? PreviousHashes = null);
