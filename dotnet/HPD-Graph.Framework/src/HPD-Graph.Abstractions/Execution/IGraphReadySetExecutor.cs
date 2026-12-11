using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Graph.Abstractions.Execution;

/// <summary>
/// Starts the bodies of a ready set: the nodes that became startable together. The scheduler hands each group over
/// once, as soon as it forms; the executor decides, node by node, whether to run the body or block the node.
/// </summary>
/// <remarks>
/// <para>
/// The scheduler keeps its own order whatever the executor does: <c>node_started</c> is journaled before a body runs,
/// and a node's <c>node_settled</c> is journaled before its commit is applied. The graph's and node's
/// <c>MaxParallelExecutions</c> still bound how many bodies run at once.
/// </para>
/// <para>
/// Every node of a group settles. A node the executor blocks settles with the outcome and reason it gives; a node it
/// neither runs nor blocks by the time <see cref="ExecuteAsync"/> completes settles as failed with reason
/// <see cref="GraphReadyNode.NotRunReason"/>. Either way its dependents follow the graph's usual skip rules.
/// </para>
/// </remarks>
public interface IGraphReadySetExecutor
{
    /// <summary>Runs or blocks each node of <paramref name="readySet"/>.</summary>
    /// <param name="readySet">The group of nodes that became startable together.</param>
    /// <param name="cancellationToken">Cancelled when the execution stops.</param>
    Task ExecuteAsync(GraphReadySet readySet, CancellationToken cancellationToken);
}

/// <summary>Nodes that became startable together.</summary>
public sealed record GraphReadySet
{
    /// <summary>
    /// Identifies the group within its execution, the same when the execution resumes. It names the journal entry
    /// that made the group startable: <c>{graphPath}@{iteration}:{sequence}</c>, where <c>sequence</c> is that of the
    /// <c>node_settled</c> entry whose commit released the group, or, for the nodes a pass starts with, of the entry
    /// that started the pass (<c>execution_started</c> at the top level, the container's <c>node_started</c> inside
    /// a map item or sub-graph). A group resumed after a crash keeps its id and holds the nodes that had not settled.
    /// </summary>
    public required string GroupId { get; init; }

    public required string ExecutionId { get; init; }

    /// <summary>The path of the graph that holds the nodes: empty at the top level.</summary>
    public string GraphPath { get; init; } = string.Empty;

    /// <summary>The loop pass of the graph that holds the nodes, from 0.</summary>
    public int Iteration { get; init; }

    /// <summary>The sequence of the journal entry that made the group startable.</summary>
    public long ReleasedBy { get; init; }

    public required IReadOnlyList<GraphReadyNode> Nodes { get; init; }
}

/// <summary>
/// A node of a ready set. Call exactly one of <see cref="RunAsync"/> or <see cref="Block"/>; until then the node has
/// neither started nor settled.
/// </summary>
public abstract class GraphReadyNode
{
    /// <summary>The reason a node settles failed when its executor finished without running or blocking it.</summary>
    public const string NotRunReason = "hpd.graph.readySet.notRun";

    /// <summary>The node's id in the graph that holds it.</summary>
    public abstract string NodeId { get; }

    /// <summary>The node's path in the execution's journal, such as <c>review/3/summarize</c>.</summary>
    public abstract string Path { get; }

    public abstract Node Node { get; }

    public abstract int Iteration { get; }

    /// <summary>True when the journal already holds this node's <c>node_started</c>: the execution was resumed.</summary>
    public abstract bool Resumed { get; }

    /// <summary>True once <see cref="RunAsync"/> or <see cref="Block"/> was called.</summary>
    public abstract bool Decided { get; }

    /// <summary>
    /// Runs the node's body: journals its start, waits for the concurrency limits, and runs it. Completes when the
    /// body ends, with how it ended; the scheduler then journals the settle and applies the commit.
    /// </summary>
    /// <exception cref="InvalidOperationException">The node was run or blocked already.</exception>
    public abstract Task<GraphReadyNodeResult> RunAsync();

    /// <summary>
    /// Settles the node without running its body, through the normal journal and commit path: its settled entry has
    /// <paramref name="outcome"/>, and an error whose code is <paramref name="reason"/>.
    /// </summary>
    /// <param name="outcome"><see cref="GraphNodeOutcome.Skipped"/> or <see cref="GraphNodeOutcome.Failed"/>.</param>
    /// <param name="reason">A stable code saying why.</param>
    /// <param name="message">What a person reads.</param>
    /// <exception cref="InvalidOperationException">The node was run or blocked already.</exception>
    public abstract void Block(GraphNodeOutcome outcome, string reason, string? message = null);
}

/// <summary>How a node's body ended. Its commit is applied by the scheduler, after this.</summary>
public sealed record GraphReadyNodeResult
{
    /// <summary>The outcome the node settles with; meaningless when <see cref="Suspended"/>.</summary>
    public required GraphNodeOutcome Outcome { get; init; }

    /// <summary>The node suspended: it waits for an answer from outside the graph, and has not settled.</summary>
    public bool Suspended { get; init; }

    /// <summary>The error the node failed with, if it did.</summary>
    public Exception? Error { get; init; }

    /// <summary>The error's stable code, if it has one.</summary>
    public string? ErrorCode { get; init; }
}

/// <summary>A node a ready-set executor blocked settles with this error.</summary>
public sealed class GraphNodeBlockedException(string nodePath, string reason, string? message)
    : InvalidOperationException(message ?? $"Node '{nodePath}' was blocked: {reason}.")
{
    public string NodePath { get; } = nodePath;

    public string Reason { get; } = reason;
}
