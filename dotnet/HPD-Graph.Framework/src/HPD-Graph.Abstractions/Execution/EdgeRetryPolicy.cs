using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Abstractions.Execution;

/// <summary>
/// Edge-level retry policy for polling/sensor patterns (Phase 4: Temporal Operators).
/// Allows edges to wait for external conditions before traversal.
/// OUTER LOOP: Retries edge traversal (before node execution).
/// Complements node-level retry which is INNER LOOP (during node execution).
/// </summary>
public sealed record EdgeRetryPolicy
{
    /// <summary>
    /// Condition function that must return true for edge to be traversed.
    /// Example: Check if external file exists, API is available, quota is available, etc.
    /// Null = the condition holds, so the edge never waits. Runtime-only: a delegate is not saved with the graph.
    /// </summary>
    public Func<IGraphContext, Task<bool>>? RetryCondition { get; init; }

    /// <summary>
    /// The condition as an expression, saved with the graph (JSON <c>until</c>); used when <see cref="RetryCondition"/>
    /// is null. It is evaluated like the edge's <c>when</c>, against the outputs of the edge's source, so
    /// <c>${field}</c>, <c>${$nodes.id.field}</c> and <c>${$input.name}</c> all read. An expression that fails is an
    /// error, not false. Each check is evaluated afresh; the results of non-deterministic functions are journaled per
    /// check.
    /// </summary>
    public Expression? Until { get; init; }

    /// <summary>
    /// Interval between retry attempts.
    /// Example: TimeSpan.FromSeconds(10) = check every 10 seconds
    /// </summary>
    public required TimeSpan RetryInterval { get; init; }

    /// <summary>
    /// How long to keep checking, from the first check that failed. The last wait is shortened to end then, the
    /// condition is checked once more, and the policy is exhausted if it still fails. Null = no limit.
    /// </summary>
    public TimeSpan? MaxWaitTime { get; init; }

    /// <summary>
    /// How many times the condition is checked again after the first check fails; 0 gives up at the first failure.
    /// Null = no limit (until <see cref="MaxWaitTime"/>). The checks are counted in the execution's journal, so a
    /// resumed execution carries on the count.
    /// </summary>
    public int? MaxRetries { get; init; }

    /// <summary>
    /// What to do when max retries or max wait time is exceeded.
    /// - FailGraph: Throw exception and fail the entire graph
    /// - SkipNode: Skip the target node and continue execution
    /// Default: FailGraph
    /// </summary>
    public EdgeRetryExhaustedBehavior ExhaustedBehavior { get; init; } = EdgeRetryExhaustedBehavior.FailGraph;
}

/// <summary>
/// Behavior when edge retry policy is exhausted (max retries or max wait time exceeded).
/// </summary>
public enum EdgeRetryExhaustedBehavior
{
    /// <summary>
    /// Throw exception and fail the entire graph execution.
    /// Use when the condition is critical for correctness.
    /// </summary>
    FailGraph,

    /// <summary>
    /// Skip the target node and continue graph execution.
    /// Use when the edge is optional or has fallback paths.
    /// </summary>
    SkipNode
}

/// <summary>An edge's retry policy ran out of checks or time, and its exhausted behaviour fails the graph.</summary>
public sealed class GraphEdgeRetryExhaustedException(string from, string to, int checks, TimeSpan waited)
    : InvalidOperationException(
        $"The edge '{from}' -> '{to}' gave up waiting: its retry condition failed {checks} time(s) over {waited}.")
{
    /// <summary>The reason the target node settles failed.</summary>
    public const string Reason = "edge_retry_exhausted";

    public string From { get; } = from;

    public string To { get; } = to;

    /// <summary>How many times the condition was checked and failed.</summary>
    public int Checks { get; } = checks;

    /// <summary>How long since the first check that failed.</summary>
    public TimeSpan Waited { get; } = waited;
}
