using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Abstractions.Graph;

/// <summary>
/// Directed edge connecting two nodes.
/// Defines execution flow and optional conditional routing.
/// </summary>
public sealed record Edge
{
    /// <summary>
    /// Source node ID.
    /// </summary>
    public required string From { get; init; }

    /// <summary>
    /// Target node ID.
    /// </summary>
    public required string To { get; init; }

    /// <summary>
    /// Source output port number (0-indexed).
    /// Null = connect to port 0 (default port).
    /// </summary>
    public int? FromPort { get; init; }

    /// <summary>
    /// Destination input port number (0-indexed).
    /// Reserved for future multi-input support.
    /// Null = connect to default input.
    /// </summary>
    public int? ToPort { get; init; }

    /// <summary>
    /// Priority for edge traversal ordering (lower = higher priority).
    /// Used to ensure deterministic lazy cloning behavior.
    /// Null = use lexicographic ordering by target node ID.
    /// </summary>
    public int? Priority { get; init; }

    /// <summary>
    /// The condition for following this edge: an expression that computes a boolean, over the source node's outputs.
    /// Null follows it unconditionally. An expression that fails is an error, not false.
    /// </summary>
    public Expression? When { get; init; }

    /// <summary>
    /// How the target's upstream nodes must have settled for this edge to be followed. Both it and <see cref="When"/>
    /// must hold.
    /// </summary>
    public UpstreamRule? Upstream { get; init; }

    /// <summary>
    /// The fallback edge of its source port and case group: followed only when no other conditional edge of them is.
    /// A default edge has no <see cref="When"/> or <see cref="Upstream"/>.
    /// </summary>
    public bool IsDefault { get; init; }

    /// <summary>
    /// Edges from one node port that name the same group are alternatives: ordered by <see cref="Priority"/> and then
    /// declaration, only the first whose condition holds is followed, and the group's default edge only when none does.
    /// </summary>
    public string? CaseGroup { get; init; }

    /// <summary>
    /// How many times one execution may follow this edge, typically one that closes a loop. After that its condition
    /// no longer holds. Null does not limit it.
    /// </summary>
    public int? MaxTraversals { get; init; }

    /// <summary>
    /// For an edge that closes a loop: follow it whenever its condition holds, even when its source's output is the
    /// same as on the previous pass. By default such an edge is not followed then, so a loop ends once its outputs
    /// settle; a step that polls (and may report <c>{"state": "Running"}</c> several times) needs this. The loop is
    /// still bounded by <see cref="MaxTraversals"/> and the graph's iteration limit, and <see cref="Delay"/> applies.
    /// </summary>
    public bool FollowUnchangedOutput { get; init; }

    /// <summary>
    /// Runtime-only predicate for traversing this edge.
    /// Not serialized to JSON/config. Use declarative <see cref="When"/> for persisted graphs.
    /// When both <see cref="When"/> and <see cref="Predicate"/> are set, both must pass.
    /// </summary>
    [JsonIgnore]
    public Func<EdgePredicateContext, bool>? Predicate { get; init; }

    /// <summary>
    /// Override cloning policy for this specific edge.
    /// Null = use graph-level policy.
    /// Use to optimize specific edges (e.g., NeverClone for read-only handlers).
    /// </summary>
    public Execution.CloningPolicy? CloningPolicy { get; init; }

    // ========== PHASE 4: TEMPORAL OPERATORS ==========

    /// <summary>
    /// Delay before traversing this edge (Phase 4: Temporal Operators).
    /// Smart threshold: &lt; 30s = synchronous Task.Delay, ≥ 30s = journal the deadline and suspend.
    /// Example: TimeSpan.FromMinutes(5) = wait 5 minutes before traversing edge.
    /// Null = no delay.
    /// </summary>
    public TimeSpan? Delay { get; init; }

    /// <summary>
    /// Retry policy for edge traversal (Phase 4: Temporal Operators).
    /// Polls condition until met or timeout.
    /// OUTER LOOP: Retries edge traversal (before node execution).
    /// Example: Wait for external file, API availability, quota, etc.
    /// Null = no retry policy.
    /// </summary>
    public Execution.EdgeRetryPolicy? RetryPolicy { get; init; }

    /// <summary>
    /// Additional metadata (labels, weights, etc.).
    /// </summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>();

    /// <summary>A readable form of what the edge needs to be followed, or null when it is unconditional.</summary>
    public string? DescribeCondition()
    {
        if (IsDefault)
            return "default";
        var parts = new List<string>(2);
        if (Upstream is { } upstream)
            parts.Add($"upstream {upstream}");
        if (When is { } when)
            parts.Add(when.GetDescription());
        return parts.Count == 0 ? null : string.Join(" and ", parts);
    }
}
