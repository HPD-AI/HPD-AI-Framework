using System.Security.Cryptography;
using System.Text;
using HPD.Events;
using HPD.Graph.Abstractions.Channels;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.State;

namespace HPD.Graph.Core.Orchestration;

public partial class GraphOrchestrator<TContext>
{
    // Channels the orchestrator writes for one node each; no two nodes write the same one.
    private static readonly string[] OwnedChannelPrefixes =
    [
        "node_output:", "node_result:", "skip_reason:", "suspend_resume:", LoopInputPrefix, "edge_traversals:"
    ];

    /// <summary>
    /// Starts an execution: journals its start, then schedules nodes as their inputs settle, committing each node
    /// when it settles. The execution id must not have a journal yet; resume one that has with <see cref="ResumeAsync"/>.
    /// </summary>
    public async Task<TContext> ExecuteAsync(TContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var store = _journalStore ?? new InMemoryGraphJournalStore();
        await using var journal = await GraphJournalWriter.OpenAsync(
            store, context.ExecutionId, _journalOptions.Owner, _journalOptions.Lease, cancellationToken)
            .ConfigureAwait(false);
        if (journal.RecordedLength > 0)
        {
            throw new InvalidOperationException(
                $"Execution '{context.ExecutionId}' already has a journal. Resume it with ResumeAsync.");
        }

        return await RunAsync(context, journal, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Journals the start of an execution without running any node: it is listed as unfinished, with its input, owner
    /// key and metadata, and <see cref="ResumeAsync"/> runs it. Used to queue an execution that runs later.
    /// </summary>
    public async Task CreateAsync(TContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var store = _journalStore ?? throw new InvalidOperationException(
            "Creating an execution to run later needs a journal store.");
        await using var journal = await GraphJournalWriter.OpenAsync(
            store, context.ExecutionId, _journalOptions.Owner, _journalOptions.Lease, cancellationToken)
            .ConfigureAwait(false);
        if (journal.RecordedLength > 0)
            throw new InvalidOperationException($"Execution '{context.ExecutionId}' already has a journal.");
        var unchanged = await ComputeUnchangedNodesAsync(context, cancellationToken).ConfigureAwait(false);
        await journal.AppendAsync(StartedEntry(context, unchanged), cancellationToken).ConfigureAwait(false);
    }

    private static ExecutionStartedEntry StartedEntry(TContext context, IReadOnlyList<string>? unchanged) => new()
    {
        GraphId = context.Graph.Id,
        GraphVersion = context.Graph.Version,
        GraphChecksum = GraphChecksum(context.Graph),
        NodeVersions = context.Graph.Nodes.ToDictionary(node => node.Id, node => node.Version, StringComparer.Ordinal),
        Input = context.CaptureInputs(),
        OwnerKey = context.OwnerKey,
        Metadata = context.ExecutionMetadata,
        UnchangedNodes = unchanged
    };

    /// <summary>
    /// Resumes an execution from its journal: replays what it recorded into <paramref name="context"/>, a fresh
    /// context with the same execution id and graph revision, then carries on scheduling.
    /// </summary>
    /// <exception cref="GraphResumeException">The execution has no journal, has ended, or its graph changed.</exception>
    /// <exception cref="GraphExecutionClaimedException">Another process is running the execution.</exception>
    public async Task<TContext> ResumeAsync(TContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var store = _journalStore ?? throw new InvalidOperationException(
            "Resuming an execution needs the journal store it was started with.");
        await using var journal = await GraphJournalWriter.OpenAsync(
            store, context.ExecutionId, _journalOptions.Owner, _journalOptions.Lease, cancellationToken)
            .ConfigureAwait(false);
        var started = journal.Started ?? throw new GraphResumeException(
            GraphResumeException.JournalInvalid, $"Execution '{context.ExecutionId}' has no journal to resume.");
        if (journal.Entries[^1] is ExecutionEndedEntry)
        {
            throw new GraphResumeException(
                GraphResumeException.Ended, $"Execution '{context.ExecutionId}' has ended and cannot be resumed.");
        }

        ValidateRevision(context.Graph, started, journal);
        context.Log("Orchestrator",
            $"Resuming execution {context.ExecutionId} from {journal.RecordedLength} journal entries", LogLevel.Information);
        return await RunAsync(context, journal, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateRevision(Abstractions.Graph.Graph graph, ExecutionStartedEntry started, GraphJournalWriter journal)
    {
        if (!string.Equals(started.GraphChecksum, GraphChecksum(graph), StringComparison.Ordinal))
        {
            throw new GraphResumeException(GraphResumeException.GraphChanged,
                $"Graph '{graph.Id}' changed since execution '{journal.ExecutionId}' started, so it cannot be resumed.");
        }

        foreach (var (nodeId, version) in started.NodeVersions)
        {
            var node = graph.GetNode(nodeId) ?? throw new GraphResumeException(GraphResumeException.NodeMissing,
                $"Execution '{journal.ExecutionId}' ran node '{nodeId}', which graph '{graph.Id}' no longer has.");
            if (!string.Equals(node.Version, version, StringComparison.Ordinal))
            {
                throw new GraphResumeException(GraphResumeException.NodeVersionChanged,
                    $"Node '{nodeId}' is at version {node.Version}, but execution '{journal.ExecutionId}' ran it at {version}.");
            }
        }
    }

    /// <summary>
    /// A checksum of the graph's shape: its nodes, their kinds and handlers, and its edges. Node versions are checked
    /// one by one, so that a changed version is reported as such.
    /// </summary>
    internal static string GraphChecksum(Abstractions.Graph.Graph graph)
    {
        var text = new StringBuilder();
        Append(graph, string.Empty);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

        void Append(Abstractions.Graph.Graph current, string scope)
        {
            text.Append("graph ").Append(scope).Append(current.Id).Append('@').Append(current.Version).Append('\n');
            foreach (var node in current.Nodes.OrderBy(node => node.Id, StringComparer.Ordinal))
            {
                text.Append("node ").Append(node.Id).Append(' ').Append(node.Type).Append(' ')
                    .Append(node.HandlerName).Append(' ')
                    .Append(node.SubGraphRef).Append(' ').Append(node.MapProcessorGraphRef).Append('\n');
                if (node.SubGraph is { } sub)
                    Append(sub, scope + node.Id + "/");
                if (node.MapProcessorGraph is { } processor)
                    Append(processor, scope + node.Id + "/");
            }

            foreach (var edge in current.Edges
                         .Select(edge => $"edge {edge.From}:{edge.FromPort}->{edge.To}:{edge.ToPort} {edge.IsDefault} {edge.Upstream} {edge.When}")
                         .Order(StringComparer.Ordinal))
                text.Append(edge).Append('\n');
        }
    }

    // A map that names its item graph by reference, or a sub-graph node that names its graph, finds it in the graph
    // registry; a missing registry or graph fails the run before anything runs, not when the node is reached. Inline
    // nested graphs, and the graphs found by reference, are checked too.
    private void ValidateGraphRefs(Abstractions.Graph.Graph graph)
    {
        var visited = new HashSet<Abstractions.Graph.Graph>(ReferenceEqualityComparer.Instance);
        Visit(graph);

        void Visit(Abstractions.Graph.Graph current)
        {
            if (!visited.Add(current))
                return;
            foreach (var node in current.Nodes)
            {
                if (node.MapProcessorGraphRef is { } reference && node.MapProcessorGraph is null)
                    Visit(ResolveGraphRef(node, reference));
                if (node.SubGraphRef is { } subGraphRef && node.SubGraph is null)
                    Visit(ResolveGraphRef(node, subGraphRef));
                foreach (var inner in new[] { node.SubGraph, node.MapProcessorGraph, node.MapDefaultGraph }
                             .Concat(node.MapProcessorGraphs?.Values ?? []))
                {
                    if (inner is not null)
                        Visit(inner);
                }
            }
        }
    }

    /// <summary>
    /// The graph a node names by reference (<see cref="Node.MapProcessorGraphRef"/> of a map,
    /// <see cref="Node.SubGraphRef"/> of a sub-graph node), from the graph registry.
    /// </summary>
    private Abstractions.Graph.Graph ResolveGraphRef(Node node, string reference)
    {
        var names = node.Type == NodeType.Map ? $"Map node '{node.Id}' names its item graph" : $"Sub-graph node '{node.Id}' names its graph";
        if (_graphRegistry is null)
        {
            throw new InvalidOperationException(
                $"{names} '{reference}', but the orchestrator has no graph registry " +
                "to find it in. Pass one as the graphRegistry constructor argument.");
        }
        return _graphRegistry.GetGraph(reference) ?? throw new InvalidOperationException(
            $"{names} '{reference}', which the graph registry does not have. " +
            $"Registered graphs: {string.Join(", ", _graphRegistry.GetGraphIds())}.");
    }

    // Expressions are checked against the registered functions before anything runs: an unknown operator or a wrong
    // number of arguments is a load error, not something found on the way.
    private static void ValidateExpressions(TContext context)
    {
        var registry = Expressions.ExpressionRegistry.For(context.Services);
        var limits = context.Graph.ExpressionLimits;
        foreach (var edge in context.Graph.Edges)
        {
            if (edge.When is { } when)
                Check(when, $"the condition of the edge '{edge.From}' -> '{edge.To}'");
            if (edge.RetryPolicy?.Until is { } until)
                Check(until, $"the retry condition of the edge '{edge.From}' -> '{edge.To}'");
        }
        foreach (var node in context.Graph.Nodes)
        {
            if (node.Approval?.When is { } when)
                Check(when, $"the approval condition of node '{node.Id}'");
        }

        void Check(Abstractions.Expressions.Expression expression, string where)
        {
            if (registry.Check(expression, limits) is [var issue, ..])
                throw new Abstractions.Expressions.ExpressionException(issue.Code, $"In {where}: {issue.Message} (at {issue.At})");
        }
    }

    private async Task<TContext> RunAsync(TContext context, GraphJournalWriter journal, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, journal.ClaimLost);
        if (context.Graph.ExecutionTimeout is { } timeout)
        {
            var remaining = timeout - (DateTimeOffset.UtcNow - context.StartedAt);
            if (remaining <= TimeSpan.Zero) deadline.Cancel(); else deadline.CancelAfter(remaining);
        }

        Validation.RecoveryValidation.Validate(context.Graph);
        ValidateExpressions(context);
        ValidateGraphRefs(context.Graph);
        if (Abstractions.Artifacts.ArtifactDependencies.FindCycle(context.Graph) is { } cycle)
        {
            throw new InvalidOperationException(
                $"Graph '{context.Graph.Id}' cannot run: its edges and artifact requirements form a cycle ({string.Join(" -> ", cycle)}).");
        }
        context.Log("Orchestrator", $"Starting graph execution: {context.Graph.Name}", LogLevel.Information);
        var executionStartTime = DateTimeOffset.UtcNow;
        if (_partitionSnapshotCache.Count > 0)
            _partitionSnapshotCache.Clear();

        var run = new GraphRun
        {
            Journal = journal,
            Gates = new(),
            Bodies = context.Graph.MaxParallelExecutions is { } limit ? new SemaphoreSlim(limit, limit) : null
        };
        string? recorderKey = null;
        try
        {
            IReadOnlyList<string>? unchanged;
            long startedSequence;
            if (journal.Started is { } started)
            {
                context.RestoreInputs(started.Input);
                unchanged = started.UnchangedNodes;
                startedSequence = started.Sequence;
            }
            else
            {
                unchanged = await ComputeUnchangedNodesAsync(context, deadline.Token).ConfigureAwait(false);
                startedSequence = await journal.AppendAsync(StartedEntry(context, unchanged), deadline.Token)
                    .ConfigureAwait(false);
            }

            // Expressions read now as the start recorded in the journal, so a resumed run sees the same value.
            context.Channels[Expressions.ExpressionScope.NowChannel].Set(journal.Started!.At);
            // The recorder is found by a key of this run alone: two runs may share an execution id, as a run and the
            // resume of it can.
            recorderKey = $"{context.ExecutionId}#{Guid.NewGuid():N}";
            context.Channels[Expressions.ExpressionScope.ExecutionChannel].Set(recorderKey);
            Expressions.ExpressionRecorder.Open(recorderKey, journal);
            EmitGraphStartedEvent(context, startedSequence);
            var passes = await RunGraphAsync(context, run, unchanged, deadline.Token).ConfigureAwait(false);

            // An execution whose every node was unchanged keeps the snapshot it was compared with.
            if (passes > 0)
                await SaveSnapshotAsync(context, unchanged, deadline.Token).ConfigureAwait(false);
            var ended = await journal.AppendAsync(
                new ExecutionEndedEntry { Status = GraphExecutionStatus.Succeeded }, CancellationToken.None).ConfigureAwait(false);
            run.Ended = true;
            FinalizeExecution(context, executionStartTime, Math.Max(passes, 1), ended);
            return context;
        }
        catch (OperationCanceledException) when (journal.IsClaimLost && !cancellationToken.IsCancellationRequested)
        {
            HandleCancellation(context, executionStartTime, null);
            throw new GraphExecutionClaimLostException(context.ExecutionId);
        }
        catch (OperationCanceledException exception)
        {
            long? sequence = null;
            if (exception is GraphNodeCancelledException && !run.Ended)
            {
                sequence = await TryEndAsync(journal, GraphExecutionStatus.Cancelled, exception).ConfigureAwait(false);
                run.Ended = true;
            }

            HandleCancellation(context, executionStartTime, sequence);
            if (exception is TaskCanceledException)
                throw new OperationCanceledException("Graph execution was cancelled.", exception, deadline.Token);
            throw;
        }
        catch (GraphSuspendedException exception)
        {
            HandleException(context, exception, executionStartTime, null);
            throw;
        }
        catch (Exception exception)
        {
            long? sequence = null;
            if (exception is not (GraphJournalAppendException or GraphExecutionClaimLostException) && !run.Ended)
            {
                sequence = await TryEndAsync(journal, GraphExecutionStatus.Failed, exception).ConfigureAwait(false);
                run.Ended = true;
            }

            HandleException(context, exception, executionStartTime, sequence);
            throw;
        }
        finally
        {
            run.Bodies?.Dispose();
            if (recorderKey is not null)
                Expressions.ExpressionRecorder.Close(recorderKey);
        }
    }

    private static async Task<long?> TryEndAsync(GraphJournalWriter journal, GraphExecutionStatus status, Exception exception)
    {
        try
        {
            return await journal.AppendAsync(new ExecutionEndedEntry
            {
                Status = status,
                Error = JournalError(exception, null)
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (GraphJournalAppendException)
        {
            // The execution has failed already; a journal that cannot record it leaves it unfinished.
            return null;
        }
    }

    private static GraphJournalError JournalError(Exception exception, string? code) => new()
    {
        Message = exception.Message,
        Code = code,
        Type = exception is GraphJournalReplayedException replayed ? replayed.OriginalType : exception.GetType().FullName
    };

    /// <summary>The nodes incremental execution finds unchanged since the last snapshot, or null to run every node.</summary>
    private async Task<IReadOnlyList<string>?> ComputeUnchangedNodesAsync(TContext context, CancellationToken cancellationToken)
    {
        if (_affectedNodeDetector == null || _snapshotStore == null || CachingOf(context) is { Materializing: true })
            return null;
        try
        {
            var previousSnapshot = await _snapshotStore.GetLatestSnapshotAsync(context.Graph.Id, cancellationToken)
                .ConfigureAwait(false);
            var affected = await _affectedNodeDetector.GetAffectedNodesAsync(
                previousSnapshot, context.Graph, GetCurrentInputs(context), _serviceProvider, cancellationToken)
                .ConfigureAwait(false);
            var executable = GetExecutableNodeIds(context.Graph);
            affected = WithWhatTheyNeed(context.Graph, affected);
            if (previousSnapshot == null)
            {
                context.Log("Orchestrator", $"No previous snapshot found - executing all {executable.Count} nodes",
                    LogLevel.Information);
            }
            else
            {
                var skipped = executable.Count(id => !affected.Contains(id));
                var percent = executable.Count > 0 ? skipped * 100.0 / executable.Count : 0;
                context.Log("Orchestrator",
                    $"Incremental execution: {executable.Count - skipped} affected nodes, {skipped} unchanged ({percent:F1}% skip rate)",
                    LogLevel.Information);
            }

            return executable.Where(id => !affected.Contains(id)).Order(StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Log("Orchestrator",
                $"Failed to load snapshot for incremental execution: {ex.Message}. Falling back to full execution.",
                LogLevel.Warning, exception: ex);
            return null;
        }
    }

    /// <summary>
    /// The nodes to run when <paramref name="affected"/> changed. A snapshot cannot tell whether what a handler reads
    /// outside the graph changed, so such a node runs too, and everything after it. And as a skipped node gives no
    /// outputs, so does everything that a node that runs depends on; the cache settles those that did not change.
    /// </summary>
    private HashSet<string> WithWhatTheyNeed(Abstractions.Graph.Graph graph, IEnumerable<string> affected)
    {
        var links = graph.Edges.Select(edge => (edge.From, edge.To))
            .Concat(Abstractions.Artifacts.ArtifactDependencies.Of(graph)
                .Select(dependency => (From: dependency.Producer, To: dependency.Requirer)))
            .ToList();
        var after = Closure(
            affected.Concat(graph.Nodes.Where(ReadsOutsideData).Select(node => node.Id)),
            links.ToLookup(link => link.From, link => link.To, StringComparer.Ordinal));
        return Closure(after, links.ToLookup(link => link.To, link => link.From, StringComparer.Ordinal));

        static HashSet<string> Closure(IEnumerable<string> from, ILookup<string, string> next)
        {
            var found = new HashSet<string>(from, StringComparer.Ordinal);
            var pending = new Queue<string>(found);
            while (pending.TryDequeue(out var id))
            {
                foreach (var other in next[id])
                {
                    if (found.Add(other))
                        pending.Enqueue(other);
                }
            }
            return found;
        }

        // A graph found by reference may have changed without this one changing, so it is looked into as well.
        bool ReadsOutsideData(Node node) =>
            node.SubGraphRef is not null || node.MapProcessorGraphRef is not null || DataVersionOf(node) is not null ||
            Caching.GraphDefinitionHash.NestedGraphs(node).Any(inner => inner.Nodes.Any(ReadsOutsideData));
    }

    /// <summary>
    /// Schedules a graph's nodes in passes: one pass for a graph without loops, and another for each time a back
    /// edge sends execution round. Returns how many passes ran.
    /// </summary>
    private async Task<int> RunGraphAsync(
        TContext context,
        GraphRun run,
        IReadOnlyList<string>? unchanged,
        CancellationToken cancellationToken)
    {
        var graph = context.Graph;
        var backEdges = graph.GetBackEdges();
        var topology = GraphTopology.For(graph, backEdges);
        var executable = GetExecutableNodeIds(graph);
        if (unchanged != null)
        {
            foreach (var nodeId in unchanged.Where(executable.Contains))
                context.MarkNodeComplete(nodeId);
        }

        var dirty = executable.Where(id => unchanged?.Contains(id) != true).ToHashSet(StringComparer.Ordinal);
        if (dirty.Count == 0)
            return 0;

        if (backEdges.Count == 0)
        {
            await RunPassAsync(context, run, topology, dirty, 0, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        context.Log("Orchestrator", $"Graph has {backEdges.Count} back-edge(s), enabling iteration mode", LogLevel.Information);
        var maxIterations = graph.MaxIterations;
        var options = graph.IterationOptions;
        var traversals = new Dictionary<(string From, string To), int>();
        var iteration = 0;
        var converged = false;
        while (dirty.Count > 0 && (maxIterations is null || iteration < maxIterations))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var iterationStart = DateTimeOffset.UtcNow;
            var preIterationHashes = context.InternalOutputHashes.ToDictionary(x => x.Key, x => x.Value);
            InvalidateOutputChannels(context, dirty.Where(nodeId => !context.IsNodeComplete(nodeId)).ToHashSet());
            EmitRun(run, context, new IterationStartedEvent
            {
                IterationIndex = iteration,
                DirtyNodeCount = dirty.Count,
                DirtyNodeIds = dirty.Order(StringComparer.Ordinal).ToList(),
                GraphContext = CreateGraphExecutionContext(context)
            });
            context.Log("Orchestrator", $"Iteration {iteration}: {dirty.Count} node(s)", LogLevel.Debug);

            await RunPassAsync(context, run, topology, dirty, iteration, cancellationToken).ConfigureAwait(false);
            if (context.Managed is ManagedContext managed)
                managed.IncrementStep();

            var executedNodes = new HashSet<string>(dirty);
            if (options?.EnableAutoConvergence == true && HasConverged(preIterationHashes, executedNodes, context))
            {
                context.Log("Orchestrator", $"Graph converged at iteration {iteration}: no output changes detected",
                    LogLevel.Information);
                EmitRun(run, context, new GraphConvergedEvent
                {
                    IterationIndex = iteration,
                    TotalIterations = iteration + 1,
                    ConvergenceReason = "all_outputs_unchanged",
                    GraphContext = CreateGraphExecutionContext(context)
                });
                EmitRun(run, context, new IterationCompletedEvent
                {
                    IterationIndex = iteration,
                    Duration = DateTimeOffset.UtcNow - iterationStart,
                    ExecutedNodes = executedNodes.ToList(),
                    BackEdgesTriggered = 0,
                    NodesToReExecute = new List<string>(),
                    GraphContext = CreateGraphExecutionContext(context)
                });
                converged = true;
                dirty = [];
                break;
            }

            var (triggeredNodes, triggeredBackEdges) = EvaluateBackEdges(context, run, backEdges, iteration, preIterationHashes);
            run.TriggeredBackEdges = [.. triggeredBackEdges.Select(backEdge => backEdge.Edge)];
            foreach (var edge in triggeredBackEdges)
            {
                var key = (edge.SourceNodeId, edge.TargetNodeId);
                var count = traversals[key] = traversals.GetValueOrDefault(key) + 1;
                var recorded = run.Journal.Latest<EdgeTraversedEntry>(
                    GraphJournalWriter.EdgeKey(run.GraphPath, edge.SourceNodeId, edge.TargetNodeId), iteration, run.Floor);
                if (recorded is null)
                {
                    await run.Journal.AppendAsync(new EdgeTraversedEntry
                    {
                        GraphPath = run.GraphPath,
                        From = edge.SourceNodeId,
                        To = edge.TargetNodeId,
                        Count = count,
                        Iteration = iteration
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            CarryLoopInputs(context, backEdges, triggeredBackEdges);
            var nextDirty = triggeredNodes.Count > 0
                ? ComputeNextDirtyNodes(context, triggeredNodes, backEdges)
                : new HashSet<string>();
            if (nextDirty.Count > 0)
            {
                context.Log("Orchestrator",
                    $"Back-edges triggered: [{string.Join(", ", triggeredNodes)}] → re-executing {nextDirty.Count} node(s)",
                    LogLevel.Information);
                context.UnmarkNodesComplete(nextDirty);
            }

            EmitRun(run, context, new IterationCompletedEvent
            {
                IterationIndex = iteration,
                Duration = DateTimeOffset.UtcNow - iterationStart,
                ExecutedNodes = executedNodes.ToList(),
                BackEdgesTriggered = triggeredBackEdges.Count,
                NodesToReExecute = nextDirty.ToList(),
                GraphContext = CreateGraphExecutionContext(context)
            });

            dirty = nextDirty;
            if (dirty.Count > 0)
            {
                iteration++;
                context.IncrementIteration();
            }
        }

        if (!converged && maxIterations is { } limit && iteration >= limit && dirty.Count > 0)
            HandleMaxIterationsReached(context, limit, dirty, backEdges);
        return iteration + 1;
    }

    /// <param name="ReleasedBy">The sequence of the journal entry that made the node startable: its ready-set group.</param>
    private sealed record Ready(string NodeId, TContext Copy, long ReleasedBy);

    private enum BodyEnd
    {
        Settled,
        Suspended,
        Cancelled,
        Faulted
    }

    private sealed record BodyResult(NodeRun NodeRun, TContext Copy, BodyEnd End, Exception? Exception = null);

    /// <summary>
    /// Runs one pass: starts each node of <paramref name="passNodes"/> as soon as the nodes before it in the pass have
    /// settled, and commits each node when it settles. Nodes become startable in groups, each released by one journal
    /// entry (the pass's start, or a node's settle), and each group goes to the ready-set executor as one.
    /// </summary>
    private async Task RunPassAsync(
        TContext context,
        GraphRun run,
        GraphTopology topology,
        HashSet<string> passNodes,
        int iteration,
        CancellationToken cancellationToken)
    {
        var executable = GetExecutableNodeIds(context.Graph);
        var pending = topology.Order
            .Where(id => passNodes.Contains(id) && executable.Contains(id) && !context.IsNodeComplete(id))
            .ToList();
        var waitingOn = pending.ToDictionary(
            id => id,
            id => topology.Sources[id].Count(source => source != id && pending.Contains(source)),
            StringComparer.Ordinal);
        var ready = new List<Ready>();
        var running = new Dictionary<Task<BodyResult>, NodeRun>();
        var dispatched = new List<ReadyNode>();
        // The entry that started this pass: execution_started at the top level, the container's node_started inside.
        var passStart = run.IsRoot ? run.Journal.Started?.Sequence ?? 0 : run.Floor;
        var settled = new List<(string NodeId, HashSet<string> Channels)>();
        var suspensions = new List<GraphSuspendedException>();
        using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        foreach (var nodeId in pending.Where(id => waitingOn[id] == 0))
            ready.Add(new Ready(nodeId, Isolate(context), passStart));
        ClearEphemeralChannels(context);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool released;
                do
                {
                    released = false;

                    // A node that settled before the execution was resumed commits again, in the order it settled,
                    // before any node runs.
                    while (NextRecorded(run, ready, iteration) is var (next, entry))
                    {
                        ready.Remove(next);
                        var commit = entry.Commit;
                        ValidateWriters(context, topology, settled, next.NodeId, WrittenChannels(commit), commit);
                        context.ApplyCommit(commit);
                        Release(next.NodeId, commit, entry.Sequence);
                        released = true;
                    }

                    // A node already complete releases its targets into its own group without running.
                    while (ready.FirstOrDefault(item => context.IsNodeComplete(item.NodeId)) is { } complete)
                    {
                        ready.Remove(complete);
                        Release(complete.NodeId, null, complete.ReleasedBy);
                        released = true;
                    }
                }
                while (released);

                foreach (var group in ready.GroupBy(item => item.ReleasedBy).OrderBy(group => group.Key))
                    Dispatch(context, run, group.ToList(), group.Key, iteration, running, dispatched, pass.Token);
                ready.Clear();

                if (running.Count == 0)
                    break;

                var done = await Task.WhenAny(running.Keys).ConfigureAwait(false);
                running.Remove(done);
                var result = await done.ConfigureAwait(false);
                switch (result.End)
                {
                    case BodyEnd.Suspended:
                        await SuspendAsync(context, result.NodeRun, (GraphSuspendedException)result.Exception!, cancellationToken)
                            .ConfigureAwait(false);
                        suspensions.Add((GraphSuspendedException)result.Exception!);
                        continue;
                    default:
                        var captured = result.Copy.CaptureCommit();
                        ValidateWriters(context, topology, settled, result.NodeRun.Node.Id, captured.WrittenChannels, captured.Commit);
                        var sequence = await run.Journal.AppendAsync(new NodeSettledEntry
                        {
                            NodePath = result.NodeRun.Path,
                            Attempt = result.NodeRun.Attempt,
                            Iteration = iteration,
                            Outcome = result.End == BodyEnd.Cancelled ? GraphNodeOutcome.Cancelled : result.NodeRun.Outcome,
                            Commit = captured.Commit,
                            Error = (result.Exception ?? result.NodeRun.Error) is { } error
                                ? JournalError(error, result.NodeRun.ErrorCode)
                                : null
                        }, CancellationToken.None).ConfigureAwait(false);
                        context.ApplyCommit(captured.Commit, captured);
                        foreach (var evt in result.NodeRun.Deferred)
                            context.EventCoordinator?.Emit(evt with { JournalSequence = sequence });
                        if (result.End != BodyEnd.Settled)
                            throw result.Exception!;
                        Release(result.NodeRun.Node.Id, captured.Commit, sequence);
                        continue;
                }
            }
        }
        catch
        {
            pass.Cancel();
            foreach (var node in dispatched)
                node.Abandon();
            await DrainAsync(running.Keys).ConfigureAwait(false);
            throw;
        }

        if (suspensions.Count > 0)
            throw suspensions[0];

        void Release(string nodeId, GraphNodeCommit? commit, long releasedBy)
        {
            settled.Add((nodeId, commit is null ? [] : WrittenChannels(commit)));
            var released = new List<string>();
            foreach (var target in topology.Targets[nodeId])
            {
                if (target == nodeId || !waitingOn.TryGetValue(target, out var count) || count == 0)
                    continue;
                waitingOn[target] = --count;
                if (count == 0)
                    released.Add(target);
            }

            // The nodes this commit made ready see what it wrote to ephemeral channels; nothing else does.
            foreach (var target in released)
                ready.Add(new Ready(target, Isolate(context), releasedBy));
            ClearEphemeralChannels(context);
        }
    }

    private static (Ready Item, NodeSettledEntry Entry)? NextRecorded(GraphRun run, List<Ready> ready, int iteration)
    {
        if (run.Journal.RecordedLength == 0)
            return null;
        (Ready, NodeSettledEntry)? next = null;
        foreach (var item in ready)
        {
            var entry = run.Journal.Latest<NodeSettledEntry>(run.PathOf(item.NodeId), iteration, run.Floor);
            if (entry is not null && (next is null || entry.Sequence < next.Value.Item2.Sequence))
                next = (item, entry);
        }

        return next;
    }

    private static TContext Isolate(TContext context) => (TContext)context.CreateIsolatedCopy();

    // The key of the run's expression recorder; a context outside a journaled run has none.
    private static string RecorderKey(IGraphContext context) =>
        context.Channels.Contains(Expressions.ExpressionScope.ExecutionChannel)
            ? context.Channels[Expressions.ExpressionScope.ExecutionChannel].Get<string>()!
            : "";

    private static async Task DrainAsync(IEnumerable<Task<BodyResult>> tasks)
    {
        foreach (var task in tasks.ToList())
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // The pass is failing already.
            }
        }
    }

    /// <summary>Runs a node body on its isolated copy, journaling its start first.</summary>
    private async Task<BodyResult> RunBodyAsync(NodeRun nodeRun, TContext copy, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var run = nodeRun.Run;
        var node = nodeRun.Node;
        var gate = run.GateFor(copy.Graph, node);
        if (run.Bodies is { } bodies)
            await bodies.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (gate is not null)
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var effectUnknown = false;
                if (run.Journal.Latest<NodeStartedEntry>(nodeRun.Path, nodeRun.Iteration, run.Floor) is { } recorded)
                {
                    // The node was running when the execution stopped. A suspension or poll it recorded says where it
                    // got to; without one, whether its effect happened is unknown.
                    nodeRun.StartedSequence = recorded.Sequence;
                    nodeRun.Attempt = recorded.Attempt;
                    var after = run.Journal.ForPath(nodeRun.Path, recorded.Sequence - 1)
                        .Where(entry => entry.Sequence > recorded.Sequence).ToList();
                    nodeRun.RecordedSuspension = after.OfType<NodeSuspendedEntry>().LastOrDefault();
                    nodeRun.RecordedAnswer = nodeRun.RecordedSuspension is { } suspension
                        ? after.OfType<SuspensionAnsweredEntry>().LastOrDefault(answer => answer.Token == suspension.Token)
                        : null;
                    nodeRun.RecordedPoll = after.OfType<PollAttemptedEntry>().LastOrDefault();
                    effectUnknown = nodeRun.RecordedSuspension is null && nodeRun.RecordedPoll is null &&
                                    node.Type is not (NodeType.SubGraph or NodeType.Map) && node.Partitions is null;
                }
                else
                {
                    // What the conditions that led here read from non-deterministic functions is recorded first.
                    if (Expressions.ExpressionRecorder.Of(RecorderKey(copy)) is { } recorder)
                        await recorder.FlushAsync(run.Journal, cancellationToken).ConfigureAwait(false);
                    nodeRun.StartedSequence = await run.Journal.AppendAsync(new NodeStartedEntry
                    {
                        NodePath = nodeRun.Path,
                        Attempt = nodeRun.Attempt,
                        Iteration = nodeRun.Iteration
                    }, cancellationToken).ConfigureAwait(false);
                }

                if (nodeRun.RecordedSuspension is { Reason: GraphSuspensionReasons.External } external &&
                    nodeRun.RecordedAnswer is { } answer)
                {
                    await SettleAnsweredAsync(copy, node, external, answer);
                }
                else if (nodeRun.RecordedSuspension is { Reason: GraphSuspensionReasons.External, Deadline: { } due } waiting &&
                         due <= DateTimeOffset.UtcNow)
                {
                    await SettleExternalTimeoutAsync(copy, node, waiting, cancellationToken).ConfigureAwait(false);
                }
                else if (effectUnknown && node.Replay == NodeReplayPolicy.Never)
                {
                    await SettleEffectUnknownAsync(copy, node, nodeRun, cancellationToken).ConfigureAwait(false);
                }
                else if (!ShouldSkipDueToFailedDependency(copy, node))
                {
                    await ExecuteNodeAsync(copy, node, cancellationToken).ConfigureAwait(false);
                }

                return new BodyResult(nodeRun, copy, BodyEnd.Settled);
            }
            finally
            {
                gate?.Release();
            }
        }
        catch (GraphSuspendedException suspended)
        {
            return new BodyResult(nodeRun, copy, BodyEnd.Suspended, suspended);
        }
        catch (GraphNodeCancelledException cancelled) when (!cancellationToken.IsCancellationRequested)
        {
            return new BodyResult(nodeRun, copy, BodyEnd.Cancelled, cancelled);
        }
        catch (Exception exception) when (exception is not OperationCanceledException &&
                                          exception is not GraphJournalAppendException &&
                                          exception is not GraphExecutionClaimLostException)
        {
            // A failure the node settled with its own code (APPROVAL_TIMEOUT, ...) and that then stops the graph keeps it.
            nodeRun.Settle(GraphNodeOutcome.Failed, exception,
                nodeRun.Outcome == GraphNodeOutcome.Failed ? nodeRun.ErrorCode : null);
            return new BodyResult(nodeRun, copy, BodyEnd.Faulted, exception);
        }
        finally
        {
            run.Bodies?.Release();
        }
    }

    // An external suspension answered while the execution was stopped: the answer is the node's result.
    private async Task SettleAnsweredAsync(TContext copy, Node node, NodeSuspendedEntry suspension, SuspensionAnsweredEntry answered)
    {
        copy.SetCurrentNode(node.Id);
        copy.IncrementNodeExecutionCount(node.Id);
        try
        {
            if (!answered.Answer.Approved)
            {
                HandleSkipped(copy, node, new NodeExecutionResult.Skipped(
                    SkipReason.ManualSkip, answered.Answer.Reason ?? $"Suspension '{suspension.Token}' was declined."));
                return;
            }

            var outputs = answered.Answer.Outputs?.ToDictionary(
                pair => pair.Key, pair => pair.Value.ToObject()!, StringComparer.Ordinal) ?? new Dictionary<string, object>();
            await HandleSuccessAsync(copy, node, NodeExecutionResult.Success.Single(outputs, TimeSpan.Zero, new NodeExecutionMetadata()));
        }
        finally
        {
            copy.SetCurrentNode(null);
        }
    }

    private async Task SettleEffectUnknownAsync(TContext copy, Node node, NodeRun nodeRun, CancellationToken cancellationToken)
    {
        copy.SetCurrentNode(node.Id);
        try
        {
            copy.Log("Orchestrator",
                $"Node {nodeRun.Path} was running when the execution stopped and its replay policy is Never: settling it as failed",
                LogLevel.Warning, nodeId: node.Id);
            await HandleFailureAsync(copy, node, new NodeExecutionResult.Failure(
                new GraphEffectUnknownException(nodeRun.Path), ErrorSeverity.Fatal, false, TimeSpan.Zero,
                GraphEffectUnknownException.Reason), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            copy.SetCurrentNode(null);
        }
    }

    // An external task not answered by its deadline fails the node, as an approval does that is not answered in time.
    private async Task SettleExternalTimeoutAsync(TContext copy, Node node, NodeSuspendedEntry suspension, CancellationToken cancellationToken)
    {
        copy.SetCurrentNode(node.Id);
        try
        {
            await HandleFailureAsync(copy, node, new NodeExecutionResult.Failure(
                new TimeoutException($"The external task '{suspension.Token}' of node '{node.Id}' was not answered by {suspension.Deadline:O}."),
                ErrorSeverity.Fatal, false, TimeSpan.Zero, ExternalTaskTimedOut), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            copy.SetCurrentNode(null);
        }
    }

    /// <summary>Journals a node's suspension and shows it on the shared context.</summary>
    private static async Task SuspendAsync(
        TContext context,
        NodeRun nodeRun,
        GraphSuspendedException suspended,
        CancellationToken cancellationToken)
    {
        if (!suspended.Journaled)
        {
            await nodeRun.Run.Journal.AppendAsync(new NodeSuspendedEntry
            {
                NodePath = nodeRun.Path,
                Attempt = nodeRun.Attempt,
                Iteration = nodeRun.Iteration,
                Token = suspended.SuspendToken,
                Reason = suspended.Reason,
                Message = suspended.Message,
                Deadline = suspended.Deadline,
                ResumeValue = suspended.ResumeValue is { } value ? GraphJournalValue.Of(value) : null
            }, cancellationToken).ConfigureAwait(false);
            suspended.Journaled = true;
        }

        var nodeId = nodeRun.Node.Id;
        context.AddTag($"node_state:{nodeId}", NodeState.Suspended.ToString());
        context.AddTag("suspended_nodes", nodeId);
        context.AddTag($"suspend_token:{nodeId}", suspended.SuspendToken);
        if (suspended.ResumeValue != null)
            context.Channels[$"suspend_resume:{nodeId}"].Set(suspended.ResumeValue);
    }

    private static HashSet<string> WrittenChannels(GraphNodeCommit commit) => commit.Writes
        .Where(write => write.Kind is GraphChannelWriteKind.Set or GraphChannelWriteKind.Update or GraphChannelWriteKind.Clear)
        .Select(write => write.Channel)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Fails the run when this node and a node that can run at the same time both wrote a last-value channel: what
    /// the channel holds would depend on which settled last.
    /// </summary>
    private static void ValidateWriters(
        TContext context,
        GraphTopology topology,
        List<(string NodeId, HashSet<string> Channels)> settled,
        string nodeId,
        IReadOnlySet<string> written,
        GraphNodeCommit commit)
    {
        var lastValue = written.Where(channel => IsLastValue(context, channel, commit)).ToList();
        if (lastValue.Count == 0)
            return;
        foreach (var (other, channels) in settled)
        {
            if (other == nodeId || !topology.Concurrent(other, nodeId))
                continue;
            foreach (var channel in lastValue)
            {
                if (channels.Contains(channel))
                    throw new GraphChannelConflictException(channel, other, nodeId);
            }
        }
    }

    private static bool IsLastValue(TContext context, string channel, GraphNodeCommit commit)
    {
        if (OwnedChannelPrefixes.Any(prefix => channel.StartsWith(prefix, StringComparison.Ordinal)))
            return false;
        if (context.Channels.Contains(channel))
            return context.Channels[channel].UpdateSemantics == ChannelUpdateSemantics.LastValue;
        var created = commit.Writes.LastOrDefault(write => write.Kind == GraphChannelWriteKind.Create && write.Channel == channel);
        return created?.Semantics is null or ChannelUpdateSemantics.LastValue;
    }

    // Reports an event of the node a context runs: when the node settles for completion events, at once for others.
    private static void Emit(IGraphContext context, GraphEvent evt)
    {
        if (context is Context.GraphContext { NodeRun: { } nodeRun })
        {
            switch (evt)
            {
                case NodeExecutionCompletedEvent or NodeSkippedEvent:
                    nodeRun.Deferred.Add(evt);
                    return;
                case NodeExecutionStartedEvent:
                    evt = evt with { JournalSequence = nodeRun.StartedSequence };
                    break;
            }
        }

        context.EventCoordinator?.Emit(evt);
    }

    // Iteration and back-edge events are not reported again while a resumed execution replays what it recorded. The
    // started and completed events are not of this kind: every call reports both, and a resume's started event carries
    // the journal sequence of the original start.
    private static void EmitRun(GraphRun run, IGraphContext context, GraphEvent evt)
    {
        if (!run.Journal.Replaying)
            context.EventCoordinator?.Emit(evt);
    }

    private static NodeRun? NodeRunOf(IGraphContext context) => (context as Context.GraphContext)?.NodeRun;

    /// <summary>
    /// Runs a sub-graph or map item inside the node that contains it: its nodes are journaled under the container's
    /// path in the same journal, and resume where they got to.
    /// </summary>
    internal async Task RunNestedAsync(TContext context, NodeRun container, string path, CancellationToken cancellationToken)
    {
        var nested = container.Run.Nested(path, container.StartedSequence, context.Graph.MaxParallelExecutions);
        context.Channels[Expressions.ExpressionScope.SiteChannel].Set(nested.Prefix);
        try
        {
            await RunGraphAsync(context, nested, null, cancellationToken).ConfigureAwait(false);
            context.MarkComplete();
        }
        finally
        {
            nested.Bodies?.Dispose();
        }
    }
}

/// <summary>The forward structure of a graph: what each node waits for, and which nodes can run at the same time.</summary>
internal sealed class GraphTopology
{
    private readonly Dictionary<string, HashSet<string>> _reaches;

    private GraphTopology(
        List<string> order,
        Dictionary<string, List<string>> sources,
        Dictionary<string, List<string>> targets,
        Dictionary<string, HashSet<string>> reaches)
    {
        Order = order;
        Sources = sources;
        Targets = targets;
        _reaches = reaches;
    }

    /// <summary>Node ids in the graph's order.</summary>
    internal IReadOnlyList<string> Order { get; }

    /// <summary>The sources of each node's forward edges.</summary>
    internal IReadOnlyDictionary<string, List<string>> Sources { get; }

    /// <summary>The targets of each node's forward edges.</summary>
    internal IReadOnlyDictionary<string, List<string>> Targets { get; }

    /// <summary>True when neither node can reach the other by forward edges, so both can run at once.</summary>
    internal bool Concurrent(string first, string second) =>
        !_reaches[first].Contains(second) && !_reaches[second].Contains(first);

    internal static GraphTopology For(Abstractions.Graph.Graph graph, IReadOnlyList<BackEdge> backEdges)
    {
        var back = backEdges.Select(edge => (edge.SourceNodeId, edge.TargetNodeId)).ToHashSet();
        var order = graph.Nodes.Select(node => node.Id).ToList();
        var sources = order.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        var targets = order.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        // A node that requires an artifact waits for the nodes of the graph that produce it, as for an edge's source.
        var dependencies = graph.Edges
            .Where(edge => !back.Contains((edge.From, edge.To)))
            .Select(edge => (edge.From, edge.To))
            .Concat(Abstractions.Artifacts.ArtifactDependencies.Of(graph).Select(dependency => (From: dependency.Producer, To: dependency.Requirer)));
        foreach (var (from, to) in dependencies)
        {
            if (!sources.ContainsKey(to) || !targets.ContainsKey(from))
                continue;
            if (!sources[to].Contains(from))
                sources[to].Add(from);
            if (!targets[from].Contains(to))
                targets[from].Add(to);
        }

        var reaches = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var id in order)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>(targets[id]);
            while (stack.TryPop(out var next))
            {
                if (seen.Add(next))
                {
                    foreach (var target in targets[next])
                        stack.Push(target);
                }
            }

            reaches[id] = seen;
        }

        return new GraphTopology(order, sources, targets, reaches);
    }
}
