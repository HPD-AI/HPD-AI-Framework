using HPD.Events;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Context;

namespace HPD.Graph.Core.Orchestration;

/// <summary>The executor the scheduler uses when none is given: it runs every body of a ready set at once.</summary>
public sealed class DefaultGraphReadySetExecutor : IGraphReadySetExecutor
{
    public static DefaultGraphReadySetExecutor Instance { get; } = new();

    public Task ExecuteAsync(GraphReadySet readySet, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readySet);
        return Task.WhenAll(readySet.Nodes.Select(node => node.RunAsync()));
    }
}

public partial class GraphOrchestrator<TContext>
{
    /// <summary>A node handed to the ready-set executor; <see cref="Settled"/> is what the scheduler waits on.</summary>
    private sealed class ReadyNode(
        NodeRun nodeRun,
        bool resumed,
        Func<Task<BodyResult>> run,
        Func<GraphNodeOutcome, string, string?, Task<BodyResult>> block) : GraphReadyNode
    {
        private readonly TaskCompletionSource<BodyResult> _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _decided;

        internal Task<BodyResult> Settled => _settled.Task;

        internal NodeRun NodeRun => nodeRun;

        public override string NodeId => nodeRun.Node.Id;

        public override string Path => nodeRun.Path;

        public override Node Node => nodeRun.Node;

        public override int Iteration => nodeRun.Iteration;

        public override bool Resumed => resumed;

        public override bool Decided => Volatile.Read(ref _decided) != 0;

        public override async Task<GraphReadyNodeResult> RunAsync()
        {
            Decide();
            var result = await Forward(run()).ConfigureAwait(false);
            return new GraphReadyNodeResult
            {
                Outcome = result.End == BodyEnd.Cancelled ? GraphNodeOutcome.Cancelled : result.NodeRun.Outcome,
                Suspended = result.End == BodyEnd.Suspended,
                Error = result.Exception ?? result.NodeRun.Error,
                ErrorCode = result.NodeRun.ErrorCode
            };
        }

        public override void Block(GraphNodeOutcome outcome, string reason, string? message = null)
        {
            if (outcome is not (GraphNodeOutcome.Skipped or GraphNodeOutcome.Failed))
                throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "A blocked node settles as skipped or failed.");
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            Decide();
            _ = Forward(block(outcome, reason, message));
        }

        /// <summary>Settles a node its executor left undecided as failed.</summary>
        internal void SettleNotRun(Exception? executorError)
        {
            if (Interlocked.Exchange(ref _decided, 1) != 0)
                return;
            _ = Forward(block(GraphNodeOutcome.Failed, NotRunReason, executorError is null
                ? $"The ready-set executor finished without running or blocking node '{nodeRun.Path}'."
                : $"The ready-set executor failed before running node '{nodeRun.Path}': {executorError.Message}"));
        }

        /// <summary>Gives an undecided node up when the pass is failing.</summary>
        internal void Abandon()
        {
            if (Interlocked.Exchange(ref _decided, 1) == 0)
                _settled.TrySetCanceled();
        }

        private void Decide()
        {
            if (Interlocked.Exchange(ref _decided, 1) != 0)
                throw new InvalidOperationException($"Node '{nodeRun.Path}' was run or blocked already.");
        }

        private async Task<BodyResult> Forward(Task<BodyResult> body)
        {
            try
            {
                var result = await body.ConfigureAwait(false);
                _settled.TrySetResult(result);
                return result;
            }
            catch (Exception exception)
            {
                _settled.TrySetException(exception);
                throw;
            }
        }
    }

    /// <summary>Hands a group of nodes made startable together to the ready-set executor.</summary>
    private void Dispatch(
        TContext context,
        GraphRun run,
        IReadOnlyList<Ready> group,
        long releasedBy,
        int iteration,
        Dictionary<Task<BodyResult>, NodeRun> running,
        List<ReadyNode> dispatched,
        CancellationToken cancellationToken)
    {
        var nodes = new List<ReadyNode>(group.Count);
        foreach (var item in group)
        {
            var node = context.Graph.GetNode(item.NodeId)!;
            var nodeRun = new NodeRun
            {
                Run = run,
                Node = node,
                Path = run.PathOf(node.Id),
                Iteration = iteration
            };
            item.Copy.NodeRun = nodeRun;
            var copy = item.Copy;
            var ready = new ReadyNode(
                nodeRun,
                run.Journal.Latest<NodeStartedEntry>(nodeRun.Path, iteration, run.Floor) is not null,
                () => RunBodyAsync(nodeRun, copy, cancellationToken),
                (outcome, reason, message) => BlockBodyAsync(nodeRun, copy, outcome, reason, message));
            running[ready.Settled] = nodeRun;
            dispatched.Add(ready);
            nodes.Add(ready);
        }

        var set = new GraphReadySet
        {
            GroupId = $"{run.GraphPath}@{iteration}:{releasedBy}",
            ExecutionId = run.Journal.ExecutionId,
            GraphPath = run.GraphPath,
            Iteration = iteration,
            ReleasedBy = releasedBy,
            Nodes = nodes
        };
        Task executing;
        try
        {
            executing = _readySetExecutor.ExecuteAsync(set, cancellationToken);
        }
        catch (Exception exception)
        {
            executing = Task.FromException(exception);
        }

        // Nothing is left unsettled: a node the executor did not decide on settles as failed.
        _ = executing.ContinueWith(
            finished =>
            {
                var error = finished.IsFaulted ? finished.Exception?.GetBaseException() : null;
                foreach (var node in nodes)
                    node.SettleNotRun(error);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Settles a node its executor blocked, without running its body, on its isolated copy.</summary>
    private async Task<BodyResult> BlockBodyAsync(
        NodeRun nodeRun,
        TContext copy,
        GraphNodeOutcome outcome,
        string reason,
        string? message)
    {
        await Task.Yield();
        var node = nodeRun.Node;
        var blocked = new GraphNodeBlockedException(nodeRun.Path, reason, message);
        copy.SetCurrentNode(node.Id);
        try
        {
            copy.Log("Orchestrator", $"Node {nodeRun.Path} was blocked by the ready-set executor: {reason}",
                LogLevel.Warning, nodeId: node.Id);
            if (outcome == GraphNodeOutcome.Skipped)
            {
                HandleSkipped(copy, node, new NodeExecutionResult.Skipped(SkipReason.ManualSkip, blocked.Message));
                nodeRun.Settle(GraphNodeOutcome.Skipped, blocked, reason);
            }
            else
            {
                await HandleFailureAsync(copy, node, new NodeExecutionResult.Failure(
                    blocked, ErrorSeverity.Fatal, false, TimeSpan.Zero, reason), CancellationToken.None).ConfigureAwait(false);
            }

            return new BodyResult(nodeRun, copy, BodyEnd.Settled);
        }
        catch (Exception exception) when (exception is not OperationCanceledException &&
                                          exception is not GraphJournalAppendException &&
                                          exception is not GraphExecutionClaimLostException)
        {
            nodeRun.Settle(GraphNodeOutcome.Failed, exception, reason);
            return new BodyResult(nodeRun, copy, BodyEnd.Faulted, exception);
        }
        finally
        {
            copy.SetCurrentNode(null);
        }
    }
}
