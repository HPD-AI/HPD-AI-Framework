using HPD.Graph.Core.Expressions;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Events;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Caching;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Invocation;
using HPD.Graph.Abstractions.Orchestration;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Artifacts;
using HPD.Graph.Core.Channels;
using HPD.Graph.Core.State;
using HPD.Graph.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Graph.Core.Orchestration;

/// <summary>
/// Core implementation of graph orchestrator.
/// Starts each node as soon as its inputs have settled, runs it on an isolated copy of the context, and journals and
/// commits it when it settles.
/// Supports optional content-addressable caching for cost savings.
/// </summary>
public partial class GraphOrchestrator<TContext> : IGraphOrchestrator<TContext>
    where TContext : Context.GraphContext
{
    private const string NodeOutputPrefix = "node_output:";
    private const string PortSeparator = ":port:";

    private readonly IServiceProvider _serviceProvider;
    private readonly INodeCacheStore? _cacheStore;
    private readonly INodeFingerprintCalculator? _fingerprintCalculator;
    private readonly Abstractions.Journal.IGraphJournalStore? _journalStore;
    private readonly Abstractions.Journal.GraphJournalOptions _journalOptions;
    private readonly IAffectedNodeDetector? _affectedNodeDetector;
    private readonly IGraphSnapshotStore? _snapshotStore;
    private readonly IArtifactRegistry? _artifactRegistry;
    private readonly IGraphHandlerRegistry? _handlerRegistry;
    private readonly Abstractions.Execution.IGraphReadySetExecutor _readySetExecutor;

    // Default suspension options for nodes that don't specify their own

    // Artifact index for O(1) producer lookups (built at graph initialization)
    private readonly ArtifactIndex? _artifactIndex;

    // Graph registry for multi-graph scenarios
    // Enables stateless orchestration with explicit graph references
    // Orchestrator is now TRULY STATELESS - all execution state lives in context!
    private readonly Abstractions.Registry.IGraphRegistry? _graphRegistry;

    // Partition snapshot cache: Cache snapshots per execution to avoid repeated resolution
    // Key = node ID + serialized partition definition, Value = resolved snapshot
    // Cleared per execution (not shared across executions to avoid stale data)
    private readonly ConcurrentDictionary<string, PartitionSnapshot> _partitionSnapshotCache = new();

    private static string NodeOutputChannelName(string nodeId, int port = 0) =>
        GraphOutputChannels.Name(nodeId, port);

    private static bool TryGetNodeIdFromOutputChannel(string channelName, out string nodeId)
    {
        nodeId = string.Empty;

        if (!channelName.StartsWith(NodeOutputPrefix, StringComparison.Ordinal))
            return false;

        var portSeparatorIndex = channelName.LastIndexOf(PortSeparator, StringComparison.Ordinal);
        if (portSeparatorIndex <= NodeOutputPrefix.Length)
            return false;

        var portText = channelName[(portSeparatorIndex + PortSeparator.Length)..];
        if (!int.TryParse(portText, out _))
            return false;

        nodeId = channelName[NodeOutputPrefix.Length..portSeparatorIndex];
        return nodeId.Length > 0;
    }

    private static bool IsControlNode(Abstractions.Graph.Node? node) =>
        node?.Type is Abstractions.Graph.NodeType.Start or Abstractions.Graph.NodeType.End;

    /// <summary>
    /// Initializes a new instance of the GraphOrchestrator.
    /// </summary>
    /// <param name="serviceProvider">Service provider for dependency injection.</param>
    /// <param name="cacheStore">Optional cache store for content-addressable caching.</param>
    /// <param name="fingerprintCalculator">Optional fingerprint calculator for cache keys.</param>
    /// <param name="journalStore">
    /// Where executions keep their journals. Without one each execution keeps its journal in memory, and cannot be
    /// resumed once the process ends.
    /// </param>
    /// <param name="affectedNodeDetector">Optional detector for incremental execution.</param>
    /// <param name="snapshotStore">Optional snapshot store for incremental execution.</param>
    /// <param name="artifactRegistry">Optional artifact registry for data orchestration (Phase 1).</param>
    /// <param name="graphRegistry">Optional graph registry for multi-graph scenarios.</param>
    /// <param name="handlerRegistry">Optional registry of node handlers.</param>
    /// <param name="journalOptions">Who claims executions, and for how long a claim lasts unrenewed.</param>
    /// <param name="readySetExecutor">
    /// Starts the bodies of each group of nodes that become startable together. Without one, the
    /// <see cref="Abstractions.Execution.IGraphReadySetExecutor"/> the service provider has is used, and otherwise
    /// <see cref="DefaultGraphReadySetExecutor"/>, which runs every body directly. Sub-graphs and map items run with
    /// the same executor as the graph that contains them.
    /// </param>

    public GraphOrchestrator(
        IServiceProvider serviceProvider,
        INodeCacheStore? cacheStore = null,
        INodeFingerprintCalculator? fingerprintCalculator = null,
        Abstractions.Journal.IGraphJournalStore? journalStore = null,
        IAffectedNodeDetector? affectedNodeDetector = null,
        IGraphSnapshotStore? snapshotStore = null,
        IArtifactRegistry? artifactRegistry = null,
        Abstractions.Registry.IGraphRegistry? graphRegistry = null,
        IGraphHandlerRegistry? handlerRegistry = null,
        Abstractions.Journal.GraphJournalOptions? journalOptions = null,
        Abstractions.Execution.IGraphReadySetExecutor? readySetExecutor = null)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _cacheStore = cacheStore;
        _fingerprintCalculator = fingerprintCalculator;
        _journalStore = journalStore;
        _journalOptions = journalOptions ?? new Abstractions.Journal.GraphJournalOptions();
        _affectedNodeDetector = affectedNodeDetector;
        _snapshotStore = snapshotStore;
        _artifactRegistry = artifactRegistry;
        _graphRegistry = graphRegistry;
        _handlerRegistry = handlerRegistry;
        _readySetExecutor = readySetExecutor
            ?? serviceProvider.GetService(typeof(Abstractions.Execution.IGraphReadySetExecutor)) as Abstractions.Execution.IGraphReadySetExecutor
            ?? DefaultGraphReadySetExecutor.Instance;

        // Build artifact index if registry is provided
        _artifactIndex = artifactRegistry != null ? new ArtifactIndex() : null;
    }

    #region Back-Edge Evaluation

    /// <summary>
    /// Evaluates all back-edges and returns which target nodes should be re-executed.
    /// Skips back-edges whose source output has not changed.
    /// </summary>
    /// <param name="preIterationHashes">Hash snapshot from BEFORE the iteration executed (for change detection)</param>
    private (HashSet<string> TriggeredNodes, List<BackEdge> TriggeredEdges) EvaluateBackEdges(
        TContext context,
        GraphRun run,
        IReadOnlyList<BackEdge> backEdges,
        int iteration,
        Dictionary<string, string>? preIterationHashes = null)
    {
        var triggeredNodes = new HashSet<string>();
        var triggeredEdges = new List<BackEdge>();
        var options = context.Graph.IterationOptions;
        var excludeFields = options?.IgnoreFieldsForChangeDetection;
        var algorithm = options?.HashAlgorithm ?? Abstractions.Graph.OutputHashAlgorithm.XxHash64;

        foreach (var backEdge in backEdges)
        {
            var channelName = NodeOutputChannelName(backEdge.SourceNodeId);

            if (!context.Channels.Contains(channelName))
                continue;

            var outputs = context.Channels[channelName].Get<Dictionary<string, object>>();

            if (outputs == null)
                continue;

            // Check if source output actually changed, unless the edge repeats on an unchanged output.
            if (preIterationHashes != null && !backEdge.Edge.FollowUnchangedOutput)
            {
                // Compare current output hash against PRE-iteration hash
                var currentHash = ComputeOutputHash(outputs, excludeFields, algorithm);
                preIterationHashes.TryGetValue(backEdge.SourceNodeId, out var previousHash);

                // If hash is same as before iteration, output didn't change
                if (currentHash == previousHash)
                {
                    context.Log("Orchestrator",
                        $"Back-edge {backEdge.SourceNodeId}→{backEdge.TargetNodeId} skipped: output unchanged",
                        LogLevel.Debug);

                    // Emit skip event for observability
                    EmitRun(run, context, new BackEdgeSkippedEvent
                    {
                        SourceNodeId = backEdge.SourceNodeId,
                        TargetNodeId = backEdge.TargetNodeId,
                        Reason = "output_unchanged",
                        IterationIndex = iteration,
                        GraphContext = CreateGraphExecutionContext(context)
                    });

                    continue;
                }
            }

            // Evaluate condition (null condition = unconditional back-edge)
            var conditionMet = EdgeRouting.IsFollowed(context, backEdge.Edge, outputs);

            if (conditionMet)
            {
                triggeredNodes.Add(backEdge.TargetNodeId);
                triggeredEdges.Add(backEdge);

                // Emit back-edge triggered event
                EmitRun(run, context, new BackEdgeTriggeredEvent
                {
                    SourceNodeId = backEdge.SourceNodeId,
                    TargetNodeId = backEdge.TargetNodeId,
                    ConditionDescription = backEdge.Edge.DescribeCondition(),
                    TriggerValue = GetTriggerValue(backEdge.When, outputs, context),
                    IterationIndex = iteration,
                    GraphContext = CreateGraphExecutionContext(context)
                });

                context.Log("Orchestrator",
                    $"Back-edge triggered: {backEdge.SourceNodeId} → {backEdge.TargetNodeId}",
                    LogLevel.Debug);
            }
        }

        return (triggeredNodes, triggeredEdges);
    }

    // The value of the first path the condition reads.
    private static object? GetTriggerValue(Abstractions.Expressions.Expression? condition, Dictionary<string, object> outputs, TContext context)
    {
        var pending = new Stack<Abstractions.Expressions.Expression>();
        if (condition is not null)
            pending.Push(condition);
        while (pending.TryPop(out var current))
        {
            switch (current)
            {
                case Abstractions.Expressions.PathExpression path:
                    return ExpressionValues.TryRead(path.Parsed, outputs, context, out var value) ? value : null;
                case Abstractions.Expressions.OperatorExpression op:
                    for (var index = op.Arguments.Count - 1; index >= 0; index--)
                        pending.Push(op.Arguments[index]);
                    break;
                case Abstractions.Expressions.TextExpression text:
                    for (var index = text.Parts.Count - 1; index >= 0; index--)
                        pending.Push(text.Parts[index]);
                    break;
            }
        }
        return null;
    }

    #endregion

    #region Dependency Propagation

    /// <summary>
    /// Gets all nodes that depend on the triggered nodes (forward edges only).
    /// Back-edges are excluded to prevent infinite propagation.
    /// </summary>
    private static HashSet<string> GetAllForwardDependents(
        HashSet<string> triggeredNodes,
        Abstractions.Graph.Graph graph,
        IReadOnlyList<BackEdge> backEdges)
    {
        var backEdgeSet = backEdges
            .Select(b => (b.SourceNodeId, b.TargetNodeId))
            .ToHashSet();

        var allDirty = new HashSet<string>(triggeredNodes);
        var queue = new Queue<string>(triggeredNodes);

        while (queue.Count > 0)
        {
            var nodeId = queue.Dequeue();

            foreach (var edge in graph.GetOutgoingEdges(nodeId))
            {
                // Skip back-edges (they point backwards, not forward)
                if (backEdgeSet.Contains((edge.From, edge.To)))
                    continue;

                if (allDirty.Add(edge.To))
                {
                    queue.Enqueue(edge.To);
                }
            }
        }

        return allDirty;
    }

    #endregion

    #region Channel Invalidation

    /// <summary>
    /// Clears output channels for dirty nodes before re-execution.
    /// Ensures downstream nodes receive fresh outputs.
    /// </summary>
    private const string LoopInputPrefix = "loop_input:";

    private static string LoopInputChannel(string target, string source) => $"{LoopInputPrefix}{target}\n{source}";

    // The next pass clears the outputs of the nodes it runs again, the source of a loop edge among them. What made the
    // loop go round is kept for the node it goes back to, so that node can see why it runs again.
    private static void CarryLoopInputs(TContext context, IReadOnlyList<BackEdge> backEdges, List<BackEdge> triggered)
    {
        foreach (var edge in backEdges)
            context.Channels.Remove(LoopInputChannel(edge.TargetNodeId, edge.SourceNodeId));
        foreach (var edge in triggered)
        {
            if (context.Channels[NodeOutputChannelName(edge.SourceNodeId)].Get<Dictionary<string, object>>() is { } outputs)
                context.Channels[LoopInputChannel(edge.TargetNodeId, edge.SourceNodeId)].Set(outputs);
        }
    }

    private static void InvalidateOutputChannels(TContext context, HashSet<string> dirtyNodes)
    {
        foreach (var nodeId in dirtyNodes)
        {
            var channelName = NodeOutputChannelName(nodeId);

            if (context.Channels.Contains(channelName))
            {
                context.Channels[channelName].Clear();
            }
        }
    }

    #endregion

    #region Output Hash Tracking (Change-Aware Iteration)

    /// <summary>
    /// Compute hash of node outputs for change detection.
    /// Uses fast hashing (XxHash64) for within-iteration comparison.
    /// </summary>
    /// <param name="outputs">Node outputs to hash</param>
    /// <param name="excludeFields">Fields to exclude (for non-deterministic values)</param>
    /// <param name="algorithm">Hashing algorithm to use</param>
    private static string ComputeOutputHash(
        Dictionary<string, object>? outputs,
        HashSet<string>? excludeFields = null,
        Abstractions.Graph.OutputHashAlgorithm algorithm = Abstractions.Graph.OutputHashAlgorithm.XxHash64)
    {
        if (outputs == null || outputs.Count == 0)
            return string.Empty;

        var builder = new System.Text.StringBuilder();
        foreach (var (key, value) in outputs.OrderBy(kv => kv.Key))
        {
            // Skip excluded fields (timestamps, request IDs, etc.)
            if (excludeFields?.Contains(key) == true)
                continue;

            builder.Append(key).Append('=');
            builder.Append(HashValue(value)).Append(';');
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(builder.ToString());

        return algorithm switch
        {
            Abstractions.Graph.OutputHashAlgorithm.SHA256 =>
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),
            _ => // XxHash64 (default)
                System.IO.Hashing.XxHash64.HashToUInt64(bytes).ToString("x16")
        };
    }

    /// <summary>
    /// Hash a single value. Handles: primitives, collections, complex objects (via JSON).
    /// </summary>
    private static string HashValue(object? value)
    {
        if (value == null)
            return "null";

        // Primitive types - direct conversion
        if (value is string str)
            return str;

        if (value is int || value is long || value is double ||
            value is float || value is decimal || value is bool)
            return value.ToString() ?? "null";

        if (value is IReadOnlyDictionary<string, object> readOnlyDictionary)
        {
            var sb = new System.Text.StringBuilder("{");
            bool first = true;
            foreach (var (key, itemValue) in readOnlyDictionary.OrderBy(kv => kv.Key))
            {
                if (!first) sb.Append(',');
                sb.Append(key).Append(':').Append(HashValue(itemValue));
                first = false;
            }
            sb.Append('}');
            return sb.ToString();
        }

        if (value is IDictionary<string, object> dictionary)
        {
            var sb = new System.Text.StringBuilder("{");
            bool first = true;
            foreach (var (key, itemValue) in dictionary.OrderBy(kv => kv.Key))
            {
                if (!first) sb.Append(',');
                sb.Append(key).Append(':').Append(HashValue(itemValue));
                first = false;
            }
            sb.Append('}');
            return sb.ToString();
        }

        // Collections - hash each element recursively
        if (value is System.Collections.IEnumerable enumerable and not string)
        {
            var sb = new System.Text.StringBuilder("[");
            bool first = true;
            foreach (var item in enumerable)
            {
                if (!first) sb.Append(',');
                sb.Append(HashValue(item));
                first = false;
            }
            sb.Append(']');
            return sb.ToString();
        }

        // Complex objects - JSON serialize using source-generated context
        // Note: May fail on circular references, falls back to ToString
        try
        {
            var json = GraphJsonValue.ToJsonString(value, "output hash value");
            return json;
        }
        catch
        {
            return value.ToString() ?? "object";
        }
    }

    /// <summary>
    /// Check if node's output changed since last check.
    /// Updates stored hash and returns change status.
    /// </summary>
    private bool NodeOutputChanged(
        TContext context,
        string nodeId,
        Dictionary<string, object>? outputs,
        HashSet<string>? excludeFields = null,
        Abstractions.Graph.OutputHashAlgorithm algorithm = Abstractions.Graph.OutputHashAlgorithm.XxHash64)
    {
        var currentHash = ComputeOutputHash(outputs, excludeFields, algorithm);
        var changed = !context.InternalOutputHashes.TryGetValue(nodeId, out var previousHash)
                      || previousHash != currentHash;

        context.InternalOutputHashes[nodeId] = currentHash;
        return changed;
    }

    /// <summary>
    /// Check if any input to this node changed since last iteration.
    /// Compares current upstream output hashes with stored hashes.
    /// </summary>
    private bool HasChangedInputs(
        TContext context,
        string nodeId,
        HashSet<string>? excludeFields = null,
        Abstractions.Graph.OutputHashAlgorithm algorithm = Abstractions.Graph.OutputHashAlgorithm.XxHash64)
    {
        foreach (var edge in context.Graph.GetIncomingEdges(nodeId))
        {
            var sourceNodeId = edge.From;

            // Skip START node
            var sourceNode = context.Graph.GetNode(sourceNodeId);
            if (sourceNode?.Type == NodeType.Start)
                continue;

            // Get the hash we stored when this upstream node last executed
            if (!context.InternalOutputHashes.TryGetValue(sourceNodeId, out var storedHash))
                continue; // No previous execution, can't compare

            // Get current output from channel
            var channelName = NodeOutputChannelName(sourceNodeId);
            if (!context.Channels.Contains(channelName))
                continue;

            var outputs = context.Channels[channelName].Get<Dictionary<string, object>>();
            var currentHash = ComputeOutputHash(outputs, excludeFields, algorithm);

            // Compare: if different, this node's input changed
            if (currentHash != storedHash)
                return true;
        }

        return false; // All inputs unchanged
    }

    /// <summary>
    /// Check if all node outputs are unchanged from previous iteration (convergence).
    /// </summary>
    private bool HasConverged(
        Dictionary<string, string> preIterationHashes,
        HashSet<string> executedNodes,
        TContext context)
    {
        var options = context.Graph.IterationOptions;
        var excludeFields = options?.IgnoreFieldsForChangeDetection;
        var algorithm = options?.HashAlgorithm ?? Abstractions.Graph.OutputHashAlgorithm.XxHash64;

        // Check all executed nodes in this iteration
        foreach (var nodeId in executedNodes)
        {
            var channelName = NodeOutputChannelName(nodeId);
            if (!context.Channels.Contains(channelName))
                continue;

            var outputs = context.Channels[channelName].Get<Dictionary<string, object>>();
            var currentHash = ComputeOutputHash(outputs, excludeFields, algorithm);

            if (!preIterationHashes.TryGetValue(nodeId, out var previousHash)
                || previousHash != currentHash)
            {
                return false; // At least one output changed
            }
        }

        return true; // All outputs unchanged = converged
    }

    /// <summary>
    /// Compute next dirty set by following forward dependencies from triggered back-edge targets.
    /// A back-edge target re-execution can change any downstream input, so the affected
    /// forward subgraph must be re-run as a unit.
    /// </summary>
    private HashSet<string> ComputeNextDirtyNodes(
        TContext context,
        HashSet<string> triggeredNodes,
        IReadOnlyList<BackEdge> backEdges)
    {
        if (triggeredNodes.Count == 0)
            return new HashSet<string>();

        var options = context.Graph.IterationOptions;
        var alwaysDirty = options?.AlwaysDirtyNodes ?? new HashSet<string>();

        var dirtyNodes = GetAllForwardDependents(triggeredNodes, context.Graph, backEdges);
        foreach (var nodeId in alwaysDirty)
        {
            dirtyNodes.UnionWith(GetAllForwardDependents(new HashSet<string> { nodeId }, context.Graph, backEdges));
        }

        return dirtyNodes;
    }

    #endregion

    #region Helper Methods

    private static HashSet<string> GetExecutableNodeIds(Abstractions.Graph.Graph graph)
    {
        return graph.Nodes
            .Where(n => !n.RecoveryOnly)
            .Where(n => n.Type is NodeType.Handler
                               or NodeType.Router
                               or NodeType.SubGraph
                               or NodeType.Map)
            .Select(n => n.Id)
            .ToHashSet();
    }

    /// <summary>
    /// Extracts current inputs from context for fingerprint calculation.
    /// Used by AffectedNodeDetector to detect input changes.
    /// </summary>
    private static HandlerInputs GetCurrentInputs(TContext context)
    {
        var inputs = new HandlerInputs();

        // Extract all channels that look like inputs (input:* pattern)
        foreach (var channelName in context.Channels.ChannelNames)
        {
            if (channelName.StartsWith("input:"))
            {
                var key = channelName.Substring("input:".Length);
                try
                {
                    var value = context.Channels[channelName].Get<object>();
                    if (value != null)
                    {
                        inputs.Add(key, value);
                    }
                }
                catch
                {
                    // Skip channels that can't be retrieved as objects
                    // (e.g., uninitialized channels)
                }
            }
        }

        return inputs;
    }

    /// <summary>
    /// Saves snapshot for incremental execution if snapshot store is configured.
    /// </summary>
    private async Task SaveSnapshotAsync(TContext context, CancellationToken cancellationToken)
    {
        if (_snapshotStore == null)
            return;

        try
        {
            // Extract partition snapshots from cache
            // Cache key format: "nodeId:TypeName" → extract nodeId
            var partitionSnapshots = _partitionSnapshotCache
                .ToDictionary(
                    kvp => kvp.Key.Split(':')[0], // Extract nodeId from "nodeId:TypeName"
                    kvp => kvp.Value
                );

            var snapshot = new GraphSnapshot
            {
                NodeFingerprints = context.InternalCurrentFingerprints.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                GraphHash = context.Graph.Id + context.Graph.Version,
                Timestamp = DateTimeOffset.UtcNow,
                ExecutionId = context.ExecutionId,
                PartitionSnapshots = partitionSnapshots
            };

            await _snapshotStore.SaveSnapshotAsync(context.Graph.Id, snapshot, cancellationToken);

            context.Log("Orchestrator",
                $"Snapshot saved: {snapshot.NodeFingerprints.Count} node fingerprints, {snapshot.PartitionSnapshots.Count} partition snapshots",
                LogLevel.Debug);
        }
        catch (Exception ex)
        {
            // Don't fail execution if snapshot save fails
            context.Log("Orchestrator",
                $"Failed to save execution snapshot: {ex.Message}",
                LogLevel.Warning,
                exception: ex);
        }
    }

    private void EmitGraphStartedEvent(TContext context, long sequence)
    {
        Emit(context, new GraphExecutionStartedEvent
        {
            NodeCount = context.Graph.Nodes.Count(n => !n.RecoveryOnly),
            GraphContext = CreateGraphExecutionContext(context),
            JournalSequence = sequence,
            Kind = EventKind.Lifecycle,
            Channel = EventChannel.Synchronous
        });
    }

    private void HandleMaxIterationsReached(
        TContext context,
        int maxIterations,
        HashSet<string> dirtyNodes,
        IReadOnlyList<BackEdge> backEdges)
    {
        var activeBackEdges = backEdges
            .Where(b => dirtyNodes.Contains(b.TargetNodeId))
            .Select(b => $"{b.SourceNodeId}->{b.TargetNodeId}")
            .ToList();

        context.Log("Orchestrator",
            $"Max iterations ({maxIterations}) reached. " +
            $"{dirtyNodes.Count} nodes still dirty: [{string.Join(", ", dirtyNodes)}]",
            LogLevel.Warning);

        Emit(context, new MaxIterationsReachedEvent
        {
            MaxIterations = maxIterations,
            RemainingDirtyNodes = dirtyNodes.ToList(),
            ActiveBackEdges = activeBackEdges,
            GraphContext = CreateGraphExecutionContext(context)
        });
    }

    private void FinalizeExecution(
        TContext context,
        DateTimeOffset startTime,
        int totalIterations,
        long sequence)
    {
        context.MarkComplete();
        context.Log("Orchestrator",
            $"Graph completed in {totalIterations} iteration(s)",
            LogLevel.Information);

        Emit(context, new GraphExecutionCompletedEvent
        {
            Duration = DateTimeOffset.UtcNow - startTime,
            SuccessfulNodes = context.CompletedNodes.Count(id => !context.InternalFailedNodes.ContainsKey(id)),
            FailedNodes = context.InternalFailedNodes.Count,
            SkippedNodes = 0,
            GraphContext = CreateGraphExecutionContext(context),
            JournalSequence = sequence,
            Kind = EventKind.Lifecycle,
            Channel = EventChannel.Synchronous
        });
    }

    private void HandleCancellation(TContext context, DateTimeOffset executionStartTime, long? sequence)
    {
        context.MarkCancelled();
        context.Log("Orchestrator", "Graph execution cancelled", LogLevel.Warning);

        Emit(context, new GraphExecutionCompletedEvent
        {
            Duration = DateTimeOffset.UtcNow - executionStartTime,
            SuccessfulNodes = context.CompletedNodes.Count(id => !context.InternalFailedNodes.ContainsKey(id)),
            FailedNodes = context.InternalFailedNodes.Count,
            SkippedNodes = 0,
            GraphContext = CreateGraphExecutionContext(context),
            JournalSequence = sequence,
            Kind = EventKind.Lifecycle,
            Channel = EventChannel.Synchronous
        });
    }

    private void HandleException(TContext context, Exception ex, DateTimeOffset executionStartTime, long? sequence)
    {
        context.Log("Orchestrator", $"Graph execution failed: {ex.Message}", LogLevel.Error, exception: ex);

        Emit(context, new GraphExecutionCompletedEvent
        {
            Duration = DateTimeOffset.UtcNow - executionStartTime,
            SuccessfulNodes = context.CompletedNodes.Count,
            FailedNodes = 1,
            SkippedNodes = 0,
            GraphContext = CreateGraphExecutionContext(context),
            JournalSequence = sequence,
            Kind = EventKind.Lifecycle,
            Channel = EventChannel.Synchronous
        });
    }

    private static GraphExecutionContext CreateGraphExecutionContext(IGraphContext context)
    {
        return new GraphExecutionContext
        {
            GraphId = context.Graph.Id,
            ExecutionId = context.ExecutionId,
            TotalNodes = context.Graph.Nodes.Count(n => !n.RecoveryOnly),
            CompletedNodes = context.CompletedNodes.Count
        };
    }

    private async Task ExecuteNodeAsync(TContext context, Node node, CancellationToken cancellationToken, int attempt = 1)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node.RecoveryOnly) return;
        // Check if already completed (idempotency)
        if (context.IsNodeComplete(node.Id))
        {
            context.Log("Orchestrator", $"Node {node.Id} already complete, skipping", LogLevel.Debug, nodeId: node.Id);
            return;
        }

        // Check max executions (loop/cycle protection)
        // The node's own limit, or else the graph's; with neither it runs as often as the graph sends it round.
        var maxExecutions = node.MaxExecutions ?? context.Graph.MaxIterations;
        var executionCount = context.GetNodeExecutionCount(node.Id);
        if (executionCount >= maxExecutions)
        {
            context.Log("Orchestrator",
                $"Node {node.Id} exceeded max executions ({maxExecutions})",
                LogLevel.Warning, nodeId: node.Id);
            return;
        }

        // A node that joins on all its dependencies succeeding is skipped, without evaluating its edges, when one did not.
        if (JoinBlocked(context, node) is { } blocked)
        {
            context.Log("Orchestrator", $"Skipping {node.Id}: {blocked.Message}", LogLevel.Information, nodeId: node.Id);
            HandleSkipped(context, node, blocked);
            context.Channels[$"skip_reason:{node.Id}"].Set(blocked.Reason);
            return;
        }

        // NEW: Pre-execution condition check - skip if no incoming edge conditions are met
        // PHASE 4: Now async to support temporal operators (delay, schedule, retry)
        var (shouldSkip, skipDetails, potentialSources, skip) = await EvaluateSkipConditions(context, node, cancellationToken);
        await RecordExpressionValuesAsync(context, cancellationToken);
        if (shouldSkip)
        {
            context.Log("Orchestrator",
                $"Skipping {node.Id}: conditions not met. Evaluated edges: {skipDetails}",
                LogLevel.Information,
                nodeId: node.Id);

            // A condition skip, or the skip of an edge retry policy that gave up.
            skip ??= new NodeExecutionResult.Skipped(
                Reason: SkipReason.ConditionNotMet,
                Message: $"All incoming edge conditions evaluated to false. {skipDetails}");
            HandleSkipped(context, node, skip, potentialSources);

            // Record why the node was skipped
            context.Channels[$"skip_reason:{node.Id}"].Set(skip.Reason);
            return;
        }

        context.SetCurrentNode(node.Id);
        context.IncrementNodeExecutionCount(node.Id);

        // Phase 5: Set current namespace if node has ArtifactNamespace
        if (node.ArtifactNamespace != null && context is Context.GraphContext graphContext)
        {
            // Combine with parent namespace if already in a namespace
            var combinedNamespace = context.CurrentNamespace != null
                ? context.CurrentNamespace.Concat(node.ArtifactNamespace).ToList()
                : node.ArtifactNamespace;

            graphContext.SetCurrentNamespace(combinedNamespace);

            context.Log("Orchestrator",
                $"Set artifact namespace: {string.Join("/", combinedNamespace)}",
                LogLevel.Debug, nodeId: node.Id);
        }

        // Mark as Running
        context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Running.ToString());

        context.Log("Orchestrator", $"Executing node: {node.Name} (ID: {node.Id}, Type: {node.Type})", LogLevel.Information, nodeId: node.Id);

        var nodeStartTime = DateTimeOffset.UtcNow;

        // Emit node started event
        Emit(context, new Abstractions.Events.NodeExecutionStartedEvent
        {
            NodeId = node.Id,
            HandlerName = node.HandlerName ?? node.Type.ToString(),
            GraphContext = CreateGraphExecutionContext(context),
            Kind = HPD.Events.EventKind.Lifecycle,
            Channel = HPD.Events.EventChannel.Synchronous
        });

        try
        {
            // Handle partitioned nodes by converting partitions to Map items (Phase 2)
            if (node.Partitions != null)
            {
                await ExecutePartitionedNodeAsync(context, node, cancellationToken);
                return;
            }

            // Handle Map nodes by iterating over collection
            if (node.Type == NodeType.Map)
            {
                await ExecuteMapAsync(context, node, cancellationToken);
                EmitInnerGraphNodeCompleted(context, node);
                return;
            }

            // Handle SubGraph nodes by recursively executing the sub-graph
            if (node.Type == NodeType.SubGraph)
            {
                await ExecuteSubGraphAsync(context, node, cancellationToken);
                EmitInnerGraphNodeCompleted(context, node);
                return;
            }

            // Prepare inputs from upstream nodes
            var inputs = PrepareInputs(context, node);

            // Compute fingerprint if fingerprint calculator is available (for caching OR artifacts)
            string? fingerprint = null;
            if (_fingerprintCalculator != null)
            {
                // Compute fingerprint for this node
                var upstreamHashes = GetUpstreamFingerprints(context, node);
                var globalHash = context.Graph.Id + context.Graph.Version; // Simple global hash
                fingerprint = _fingerprintCalculator.Compute(node.Id, inputs, upstreamHashes, globalHash);

                // Store for downstream nodes and artifact versioning
                context.InternalCurrentFingerprints[node.Id] = fingerprint;
                // Try to get from cache if cache store is available
                // A node that needs approval runs again rather than reusing outputs nobody has approved.
                if (_cacheStore != null && node.Approval is null)
                {
                    var cached = await _cacheStore.GetAsync(fingerprint, cancellationToken);
                    if (cached != null)
                    {
                        context.Log("Orchestrator", $"Cache HIT for node {node.Id} (fingerprint: {fingerprint[..8]}...)",
                            LogLevel.Debug, nodeId: node.Id);

                        // Create success result from cache
                        var cachedResult = NodeExecutionResult.Success.Single(
                            output: cached.Outputs,
                            duration: cached.Duration,
                            metadata: new NodeExecutionMetadata
                            {
                                AttemptNumber = 1,
                                CustomMetrics = new Dictionary<string, object>
                                {
                                    ["CacheHit"] = true,
                                    ["Fingerprint"] = fingerprint
                                }
                            }
                        );

                        HandleSuccess(context, node, cachedResult);
                        return; // Skip execution entirely
                    }

                    context.Log("Orchestrator", $"Cache MISS for node {node.Id} (fingerprint: {fingerprint[..8]}...)",
                        LogLevel.Debug, nodeId: node.Id);
                }
            }

            NodeExecutionResult result;
            if (NodeRunOf(context)?.RecordedSuspension is { Reason: Abstractions.Journal.GraphSuspensionReasons.Approval } held)
            {
                // The node ran and waited for approval when the execution stopped: what it produced is not produced again.
                result = new NodeExecutionResult.Success(RecordedOutputs(held), TimeSpan.Zero, new NodeExecutionMetadata());
            }
            else
            {
                result = await InvokeAttemptAsync(context, node, inputs, cancellationToken, attempt);
                RecordAttempt(context, node.Id, node.Id, attempt, false, result);
            }

            result = await ApproveAsync(context, node, result, cancellationToken);

            // Handle result using pattern matching
            switch (result)
            {
                case NodeExecutionResult.Success success:
                    HandleSuccess(context, node, success);
                    break;

                case NodeExecutionResult.Failure failure:
                    await HandleFailureAsync(context, node, failure, cancellationToken, attempt);
                    break;

                case NodeExecutionResult.Skipped skipped:
                    HandleSkipped(context, node, skipped);
                    break;

                case NodeExecutionResult.Suspended suspended:
                    // New: async handling with potential continuation
                    var shouldContinue = await HandleSuspendedAsync(context, node, suspended, cancellationToken);
                    if (!shouldContinue)
                    {
                        // Halt this node: the scheduler journals the suspension and runs what does not wait on it.
                        throw new GraphSuspendedException(node.Id, suspended.SuspendToken, suspended.Message)
                        {
                            ResumeValue = suspended.ResumeValue,
                            Deadline = ExternalTaskDeadline(context, suspended)
                        };
                    }
                    // If shouldContinue is true, node is marked complete and execution continues to next node
                    break;

                case NodeExecutionResult.Cancelled cancelled:
                    HandleCancelled(context, node, cancelled);
                    break;

                default:
                    throw new InvalidOperationException($"Unknown result type: {result.GetType().Name}");
            }
        }
        catch (OperationCanceledException)
        {
            context.Log("Orchestrator", $"Node {node.Id} cancelled", LogLevel.Warning, nodeId: node.Id);
            throw;
        }
        catch (Exception ex)
        {
            context.Log("Orchestrator", $"Node {node.Id} failed: {ex.Message}", LogLevel.Error, nodeId: node.Id, exception: ex);
            throw;
        }
        finally
        {
            context.SetCurrentNode(null);
        }
    }

    private const string ApprovalTimedOut = "APPROVAL_TIMEOUT";

    // The results of non-deterministic functions the node's conditions read are journaled before the node acts on them.
    private static async Task RecordExpressionValuesAsync(TContext context, CancellationToken cancellationToken)
    {
        if (NodeRunOf(context)?.Run.Journal is { } journal &&
            Expressions.ExpressionRecorder.Of(RecorderKey(context)) is { } recorder)
            await recorder.FlushAsync(journal, cancellationToken).ConfigureAwait(false);
    }

    private static bool ApprovalApplies(
        TContext context, Node node, Abstractions.Expressions.Expression when, Dictionary<string, object> outputs)
    {
        try
        {
            return ExpressionEvaluator.Test(when, ExpressionScope.ForApproval(context, outputs, node.Id));
        }
        catch (Abstractions.Expressions.ExpressionException exception)
        {
            throw new Abstractions.Expressions.ExpressionException(exception.Code,
                $"The approval condition of node '{node.Id}' ({when.GetDescription()}) failed: {exception.Detail}",
                exception.Operator, exception.Limit, exception);
        }
    }

    // Turns a node's success into what its approval allows: the success itself, a skip when it is rejected, or a
    // failure when nobody answers in time.
    private async Task<NodeExecutionResult> ApproveAsync(
        TContext context,
        Node node,
        NodeExecutionResult result,
        CancellationToken cancellationToken)
    {
        if (node.Approval is not { } approval || result is not NodeExecutionResult.Success success)
            return result;

        var outputs = success.PortOutputs.TryGetValue(0, out var port) ? port : new Dictionary<string, object>();
        var applies = approval.When is not { } when || ApprovalApplies(context, node, when, outputs);
        await RecordExpressionValuesAsync(context, cancellationToken);
        if (!applies)
            return result;

        // A gate that passes by itself asks nobody and waits for nothing, so there is nothing to journal or resume;
        // the pass is reported so that it is visible.
        if (approval.AutoApprove)
        {
            Emit(context, new Abstractions.Events.NodeAutoApprovedEvent
            {
                NodeId = node.Id,
                Message = approval.Message,
                Description = approval.Description
            });
            return result;
        }

        // The node has run. What it produced is journaled before anyone is asked, so that an execution resumed while
        // waiting asks again without running it again, and an answer recorded meanwhile is not asked for at all.
        var nodeRun = NodeRunOf(context);
        var recorded = nodeRun?.RecordedSuspension is { Reason: Abstractions.Journal.GraphSuspensionReasons.Approval } held
            ? held
            : null;
        var requestId = recorded?.Token ?? Guid.NewGuid().ToString("N");
        NodeApprovalDecision? decision;
        if (recorded is not null && nodeRun!.RecordedAnswer is { } answered)
        {
            decision = new NodeApprovalDecision(
                answered.Answer.Approved,
                answered.Answer.Reason,
                answered.Answer.Outputs?.ToDictionary(pair => pair.Key, pair => pair.Value.ToObject()!, StringComparer.Ordinal));
        }
        else
        {
            if (nodeRun is not null && recorded is null)
            {
                await nodeRun.Run.Journal.AppendAsync(new Abstractions.Journal.NodeSuspendedEntry
                {
                    NodePath = nodeRun.Path,
                    Attempt = nodeRun.Attempt,
                    Iteration = nodeRun.Iteration,
                    Token = requestId,
                    Reason = Abstractions.Journal.GraphSuspensionReasons.Approval,
                    Message = approval.Message,
                    Deadline = approval.Timeout is { } wait ? DateTimeOffset.UtcNow + wait : null,
                    Outputs = success.PortOutputs.ToDictionary(
                        pair => pair.Key, pair => Abstractions.Journal.GraphJournalValue.Of(pair.Value))
                }, cancellationToken);
            }

            decision = await AskAsync(requestId);
            if (decision is { } given && nodeRun is not null)
            {
                await nodeRun.Run.Journal.AppendAsync(new Abstractions.Journal.SuspensionAnsweredEntry
                {
                    NodePath = nodeRun.Path,
                    Token = requestId,
                    Answer = new Abstractions.Journal.GraphSuspensionAnswer
                    {
                        Approved = given.Approved,
                        Reason = given.Reason,
                        Outputs = given.Outputs?.ToDictionary(
                            pair => pair.Key, pair => Abstractions.Journal.GraphJournalValue.Of(pair.Value), StringComparer.Ordinal)
                    }
                }, cancellationToken);
            }
        }

        if (decision is null)
        {
            return new NodeExecutionResult.Failure(
                new TimeoutException($"Approval of node '{node.Id}' was not answered within {approval.Timeout}."),
                ErrorSeverity.Fatal, false, success.Duration, ApprovalTimedOut);
        }

        if (!decision.Approved)
            return new NodeExecutionResult.Skipped(SkipReason.ManualSkip, decision.Reason ?? "Approval denied");
        if (decision.Outputs is not { Count: > 0 } changes)
            return result;

        var changed = new Dictionary<string, object>(outputs);
        foreach (var (key, value) in changes)
            changed[key] = value;
        return success with
        {
            PortOutputs = success.PortOutputs.ToDictionary(pair => pair.Key, pair => pair.Key == 0 ? changed : pair.Value)
        };

        // Null when nobody answered in time and the approval does not approve itself then.
        async Task<NodeApprovalDecision?> AskAsync(string id)
        {
            var approver = _serviceProvider.GetService(typeof(INodeApprover)) as INodeApprover
                ?? new EventCoordinatorApprover();
            try
            {
                return await approver.RequestAsync(new NodeApprovalRequest(id, context, node, approval, outputs), cancellationToken);
            }
            catch (TimeoutException) when (approval.Timeout is not null)
            {
                return approval.OnTimeout == ApprovalTimeoutAction.Approve ? new NodeApprovalDecision(true, null, null) : null;
            }
        }
    }

    private static Dictionary<int, Dictionary<string, object>> RecordedOutputs(Abstractions.Journal.NodeSuspendedEntry suspension) =>
        suspension.Outputs?.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.ToObject() as Dictionary<string, object> ?? new Dictionary<string, object>())
        ?? new Dictionary<int, Dictionary<string, object>>();

    // Without an approver of its own, a graph asks through its event coordinator.
    private sealed class EventCoordinatorApprover : INodeApprover
    {
        public async Task<NodeApprovalDecision> RequestAsync(
            NodeApprovalRequest request,
            CancellationToken cancellationToken)
        {
            var coordinator = request.Graph.EventCoordinator ?? throw new InvalidOperationException(
                $"Node '{request.Node.Id}' needs approval, but the graph has no event coordinator and no INodeApprover.");
            var response = await coordinator.RequestAsync<
                Abstractions.Events.NodeApprovalRequestEvent,
                Abstractions.Events.NodeApprovalResponseEvent>(
                new Abstractions.Events.NodeApprovalRequestEvent
                {
                    RequestId = request.RequestId,
                    SourceName = $"GraphOrchestrator:{request.Graph.ExecutionId}",
                    NodeId = request.Node.Id,
                    Message = request.Approval.Message,
                    Description = request.Approval.Description,
                    Metadata = request.Outputs.ToDictionary(pair => pair.Key, pair => (object?)pair.Value)
                },
                request.Approval.Timeout ?? System.Threading.Timeout.InfiniteTimeSpan,
                cancellationToken);
            return new NodeApprovalDecision(
                response.Approved, response.Reason, response.ResumeData as IReadOnlyDictionary<string, object>);
        }
    }

    private async Task<NodeExecutionResult> InvokeAttemptAsync(TContext context, Node node, HandlerInputs inputs, CancellationToken cancellationToken, int attempt = 1, string? logicalNode = null, bool recovery = false)
    {
        context.Invocation = new NodeInvocation(Guid.NewGuid().ToString("N"), logicalNode ?? node.Id, node.Id, attempt, recovery);
        var started = DateTimeOffset.UtcNow;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (node.Timeout is { } duration) timeout.CancelAfter(duration);
        try
        {
            var result = await InvokeHandlerAsync(context, node, inputs, timeout.Token);
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
                return new NodeExecutionResult.Failure(new TimeoutException($"Node '{node.Id}' exceeded its attempt deadline."),
                    ErrorSeverity.Transient, true, DateTimeOffset.UtcNow - started);
            if (result is NodeExecutionResult.Success success && node.OutputContract is { } contract)
            {
                try
                {
                    result = HPD.Graph.Core.Validation.RecoveryValidation.ValidateAndProject(contract, success);
                    foreach (var port in ((NodeExecutionResult.Success)result).PortOutputs.Values)
                        OutputCloner.ValidateSerializable(port);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = new NodeExecutionResult.Failure(
                        ex,
                        ErrorSeverity.Fatal,
                        IsTransient: false,
                        Duration: DateTimeOffset.UtcNow - started);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            return new NodeExecutionResult.Failure(new TimeoutException($"Node '{node.Id}' exceeded its attempt deadline.", ex),
                ErrorSeverity.Transient, true, DateTimeOffset.UtcNow - started);
        }
        catch (OperationCanceledException) { throw; }
    }

    private void RecordAttempt(TContext context, string logicalNode, string actualNode, int attempt, bool recovery, NodeExecutionResult result)
    {
        var executionId = context.Invocation?.ExecutionId ?? Guid.NewGuid().ToString("N");
        context.ExecutionLedger.Attempts.TryAdd(executionId, new NodeAttemptRecord(executionId, logicalNode, actualNode, attempt, recovery, result));
        Emit(context, new NodeAttemptCompletedEvent
        {
            ExecutionId = executionId, LogicalNodeId = logicalNode, NodeId = actualNode, Attempt = attempt, IsRecovery = recovery,
            Outcome = result.GetType().Name, IsTransient = result is NodeExecutionResult.Failure { IsTransient: true },
            Kind = EventKind.Lifecycle, Channel = EventChannel.Synchronous
        });
    }

    private void EmitRecovery(TContext context, RecoveryExecution recovery, string state)
    {
        recovery.State = state;
        Emit(context, new NodeRecoveryEvent
        {
            ExecutionId = recovery.ExecutionId, PrimaryNodeId = recovery.PrimaryNodeId, RecoveryNodeId = recovery.RecoveryNodeId,
            State = state, Attempt = recovery.Attempts, Kind = EventKind.Lifecycle, Channel = EventChannel.Synchronous
        });
    }

    private async Task ExecuteRecoveryAsync(TContext context, Node primary, NodeExecutionResult.Failure primaryFailure, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = context.Graph.GetNode(primary.ErrorPolicy!.FallbackNodeId!)!;
        var relationKey = $"{context.ExecutionId}:{primary.Id}:{context.CurrentIteration}";
        var recovery = new RecoveryExecution
        {
            ExecutionId = Guid.NewGuid().ToString("N"), PrimaryNodeId = primary.Id, RecoveryNodeId = target.Id, PrimaryFailure = primaryFailure
        };
        if (!context.ExecutionLedger.Recoveries.TryAdd(relationKey, recovery))
            throw new InvalidOperationException("This logical execution already owns a recovery relation.");
        context.AddTag($"node_state:{primary.Id}", NodeState.Recovering.ToString());
        EmitRecovery(context, recovery, "started");
        var gate = context.ExecutionLedger.RecoveryConcurrency.GetOrAdd(target.Id,
            _ => new SemaphoreSlim(
                target.MaxParallelExecutions ?? int.MaxValue));
        var acquired = false;
        try
        {
            await gate.WaitAsync(cancellationToken); acquired = true;
            var inputs = PrepareInputs(context, primary);
            inputs.SetSourceResult(primary.Id, primaryFailure);
            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                recovery.Attempts = attempt;
                // The logical primary retains its scheduler slot. Recovery never recursively enters ExecuteNodeAsync.
                context.SetCurrentNode(target.Id);
                var result = await InvokeAttemptAsync(context, target, inputs, cancellationToken, attempt, primary.Id, true);
                if (result is NodeExecutionResult.Success success)
                {
                    try
                    {
                        success = HPD.Graph.Core.Validation.RecoveryValidation.ValidateAndProject(target.OutputContract!, success);
                        success = HPD.Graph.Core.Validation.RecoveryValidation.ValidateAndProject(primary.OutputContract!, success);
                        foreach (var port in success.PortOutputs.Values) OutputCloner.ValidateSerializable(port);
                        cancellationToken.ThrowIfCancellationRequested();
                        result = success;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    { result = new NodeExecutionResult.Failure(ex, ErrorSeverity.Fatal, false, success.Duration); }
                }
                RecordAttempt(context, primary.Id, target.Id, attempt, true, result);
                if (result is NodeExecutionResult.Cancelled)
                    throw new OperationCanceledException("Recovery invocation was cancelled.", cancellationToken);
                if (result is NodeExecutionResult.Success accepted)
                {
                    var recovered = accepted with { Recovery = new RecoveryProvenance(recovery.ExecutionId, target.Id, attempt) };
                    HandleSuccess(context, primary, recovered);
                    context.AddTag($"node_state:{primary.Id}", NodeState.Recovered.ToString());
                    EmitRecovery(context, recovery, "recovered");
                    return;
                }
                var failure = result as NodeExecutionResult.Failure
                    ?? new NodeExecutionResult.Failure(new InvalidOperationException("Recovery must return a success, failure, or cancellation."), ErrorSeverity.Fatal, false, TimeSpan.Zero);
                if (target.RetryPolicy?.ShouldRetry(failure, attempt) == true)
                {
                    await Task.Delay(target.RetryPolicy.GetDelay(attempt), cancellationToken);
                    continue;
                }
                EmitRecovery(context, recovery, "exhausted");
                var exhaustedPolicy = primary.ErrorPolicy with { Mode = primary.ErrorPolicy.ExhaustionMode!.Value, FallbackNodeId = null, ExhaustionMode = null };
                context.ExecutionLedger.TerminalPolicies[primary.Id] = exhaustedPolicy;
                await HandleFailureAsync(context, primary with { ErrorPolicy = exhaustedPolicy, RetryPolicy = null }, failure, cancellationToken);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            context.AddTag($"node_state:{primary.Id}", NodeState.Cancelled.ToString());
            EmitRecovery(context, recovery, "cancelled");
            throw;
        }
        finally { if (acquired) gate.Release(); context.SetCurrentNode(primary.Id); }
    }

    private IGraphNodeHandler<TContext>? ResolveHandler(Node node)
    {
        if (string.IsNullOrWhiteSpace(node.HandlerName))
        {
            return null;
        }

        // Get all registered handlers
        var handlers = _serviceProvider.GetServices<IGraphNodeHandler<TContext>>();
        return handlers.FirstOrDefault(h => h.HandlerName == node.HandlerName);
    }

    private async ValueTask<NodeExecutionResult> InvokeHandlerAsync(
        TContext context,
        Node node,
        HandlerInputs inputs,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(node.HandlerName) && _handlerRegistry is not null)
        {
            var invoker = _handlerRegistry.GetInvoker(node.HandlerName);
            if (invoker is not null)
            {
                return await invoker.ExecuteAsync(context, inputs, cancellationToken);
            }
        }

        var handler = ResolveHandler(node);
        if (handler is null)
        {
            throw new InvalidOperationException($"No handler found for node '{node.Id}' with handler name '{node.HandlerName}'");
        }

        return await handler.ExecuteAsync(context, inputs, cancellationToken);
    }

    private Abstractions.Routing.IMapRouter? ResolveRouter(Node node)
    {
        if (string.IsNullOrWhiteSpace(node.MapRouterName))
        {
            return null;
        }

        // Get all registered routers from DI (same pattern as handlers)
        var routers = _serviceProvider.GetServices<Abstractions.Routing.IMapRouter>();
        return routers.FirstOrDefault(r => r.RouterName == node.MapRouterName);
    }

    private void ValidateMapNode(Node node)
    {
        // Validate mutually exclusive properties
        if (node.MapProcessorGraph != null && node.MapProcessorGraphs != null)
        {
            throw new InvalidOperationException(
                $"Map node '{node.Id}' cannot have both MapProcessorGraph and MapProcessorGraphs. " +
                "Use MapProcessorGraph for homogeneous mapping or MapProcessorGraphs for heterogeneous mapping.");
        }

        // Validate MapProcessorGraphs requires MapRouterName
        if (node.MapProcessorGraphs != null && string.IsNullOrWhiteSpace(node.MapRouterName))
        {
            throw new InvalidOperationException(
                $"Map node '{node.Id}' has MapProcessorGraphs but no MapRouterName. " +
                "MapRouterName is required for heterogeneous mapping.");
        }

        // Validate at least one processor is specified
        if (node.MapProcessorGraph == null &&
            node.MapProcessorGraphRef == null &&
            node.MapProcessorGraphs == null)
        {
            throw new InvalidOperationException(
                $"Map node '{node.Id}' must have MapProcessorGraph, MapProcessorGraphRef, or MapProcessorGraphs.");
        }
    }

    private Abstractions.Graph.Graph SelectProcessorGraph(Node node, object item, TContext context)
    {
        // Homogeneous map - same graph for all items
        if (node.MapProcessorGraph != null)
        {
            return node.MapProcessorGraph;
        }

        // Heterogeneous map - route using DI-resolved router (same as handlers!)
        if (node.MapProcessorGraphs != null && node.MapRouterName != null)
        {
            // Resolve router from DI (identical to handler resolution)
            var router = ResolveRouter(node);
            if (router == null)
            {
                throw new InvalidOperationException(
                    $"Map router '{node.MapRouterName}' not found. " +
                    "Ensure router is registered in DI (use services.AddGeneratedMapRouters()).");
            }

            var routingValue = router.Route(item);

            if (node.MapProcessorGraphs.TryGetValue(routingValue, out var routedGraph))
            {
                context.Log("Orchestrator",
                    $"Map node '{node.Id}' routed item to processor '{routingValue}'",
                    LogLevel.Debug, nodeId: node.Id);
                return routedGraph;
            }

            // No match - use default if available
            if (node.MapDefaultGraph != null)
            {
                context.Log("Orchestrator",
                    $"Map routing value '{routingValue}' not found, using default graph",
                    LogLevel.Debug, nodeId: node.Id);
                return node.MapDefaultGraph;
            }

            // No match and no default - throw error
            throw new InvalidOperationException(
                $"Map node '{node.Id}' routing value '{routingValue}' not found in MapProcessorGraphs and no MapDefaultGraph specified. " +
                $"Available keys: {string.Join(", ", node.MapProcessorGraphs.Keys)}");
        }

        // An item graph named by reference, found in the graph registry (checked when the run started).
        if (node.MapProcessorGraphRef is { } reference)
            return ResolveGraphRef(node, reference);

        throw new InvalidOperationException(
            $"Map node '{node.Id}' has no valid processor graph configuration.");
    }

    private HandlerInputs PrepareInputs(TContext context, Node node)
    {
        var inputs = new HandlerInputs();

        // Get incoming edges
        var incomingEdges = context.Graph.GetIncomingEdges(node.Id);

        // Group edges by source node for default edge handling
        var edgesBySource = incomingEdges.GroupBy(e => e.From);

        foreach (var sourceGroup in edgesBySource)
        {
            var sourceNodeId = sourceGroup.Key;
            var sourceNode = context.Graph.GetNode(sourceNodeId);

            if (sourceNode is { Type: NodeType.Start })
            {
                AddWorkflowInputs(inputs, context);
                continue;
            }

            if (sourceNode != null && context.IsNodeComplete(sourceNodeId))
            {
                if (context.Channels.Contains($"node_result:{sourceNodeId}") && context.Channels[$"node_result:{sourceNodeId}"].Get<NodeExecutionResult>() is { } upstreamResult)
                    inputs.SetSourceResult(sourceNodeId, upstreamResult);
                // Get outputs from the appropriate port channel
                // Group edges by FromPort to handle multi-port routing
                var edgesByPort = sourceGroup.GroupBy(e => e.FromPort ?? 0);

                foreach (var portGroup in edgesByPort)
                {
                    var fromPort = portGroup.Key;
                    var channelName = NodeOutputChannelName(sourceNodeId, fromPort);

                    if (!context.Channels.Contains(channelName))
                    {
                        // Port has no outputs - this is valid (node may not have output on this port)
                        context.Log("Orchestrator",
                            $"No outputs found on port {fromPort} of node {sourceNodeId}",
                            LogLevel.Debug, nodeId: node.Id);
                        continue;
                    }

                    var rawOutputs = context.Channels[channelName].Get<Dictionary<string, object>>();
                    if (rawOutputs != null)
                    {
                        // Conditional edges first, so a default edge supplies the outputs only when no other does.
                        foreach (var edge in portGroup.OrderBy(e => e.IsDefault))
                        {
                            if (EdgeRouting.IsFollowed(context, edge, rawOutputs))
                            {
                                // Apply cloning policy for this edge
                                var outputs = ApplyCloningPolicy(context, rawOutputs, sourceNodeId, fromPort, edge);

                                // Condition met - include these outputs with namespace
                                // Namespace format: {sourceNodeId}.{key} or {sourceNodeId}:port{N}.{key} for non-zero ports
                                var portSuffix = fromPort == 0 ? "" : $":port{fromPort}";
                                AddOutputsWithNamespace(inputs, sourceNodeId + portSuffix, outputs);
                                break; // Only use outputs from first matching edge per port
                            }
                            else
                            {
                                // Condition not met - skip this edge
                                context.Log("Orchestrator",
                                    $"Edge condition not met: {edge.From}:port{fromPort} -> {edge.To} ({edge.DescribeCondition() ?? "N/A"})",
                                    LogLevel.Debug, nodeId: node.Id);
                            }
                        }
                    }
                }
            }
            else if (context.Channels.Contains(LoopInputChannel(node.Id, sourceNodeId)) &&
                     context.Channels[LoopInputChannel(node.Id, sourceNodeId)].Get<Dictionary<string, object>>() is { } carried)
            {
                if (context.Channels.Contains($"node_result:{sourceNodeId}") && context.Channels[$"node_result:{sourceNodeId}"].Get<NodeExecutionResult>() is { } loopResult)
                    inputs.SetSourceResult(sourceNodeId, loopResult);
                AddOutputsWithNamespace(inputs, sourceNodeId, new Dictionary<string, object>(carried));
            }
        }

        // Include SharedData if available (prefixed with "shared.")
        if (context.SharedData != null)
        {
            foreach (var kvp in context.SharedData)
            {
                // Add with "shared." prefix for clear namespacing
                inputs.Add($"shared.{kvp.Key}", kvp.Value);
            }
        }

        if (node.InputTemplate is { } template)
            inputs.RenderedTemplate = NodeTemplate.Render(context, template);

        // Validate inputs against schemas if configured
        if (node.InputSchemas != null)
        {
            var validationErrors = ValidateInputs(inputs, node.InputSchemas);
            if (validationErrors.Count > 0)
            {
                var message = string.Join("; ", validationErrors);
                context.Log("Orchestrator",
                    $"Input validation failed for node {node.Id}: {message}",
                    LogLevel.Error, nodeId: node.Id);

                throw new InvalidOperationException(
                    $"Input validation failed for node {node.Id}: {message}");
            }
        }

        return inputs;
    }

    private static void AddWorkflowInputs(HandlerInputs inputs, TContext context)
    {
        foreach (var channelName in context.Channels.ChannelNames)
        {
            if (!channelName.StartsWith("input:", StringComparison.Ordinal))
            {
                continue;
            }

            var inputName = channelName["input:".Length..];
            try
            {
                var value = context.Channels[channelName].Get<object>();
                if (value is not null)
                {
                    inputs.Add(inputName, value);
                }
            }
            catch
            {
                // Skip uninitialized or incompatible input channels.
            }
        }
    }

    /// <summary>
    /// Applies cloning policy to outputs based on graph configuration and edge settings.
    /// Implements lazy cloning: first edge gets original, subsequent edges get clones.
    /// </summary>
    private Dictionary<string, object> ApplyCloningPolicy(
        TContext context,
        Dictionary<string, object> outputs,
        string sourceNodeId,
        int fromPort,
        Edge edge)
    {
        // Determine cloning policy (edge-specific or graph-level)
        var policy = edge.CloningPolicy ?? context.Graph.CloningPolicy;

        // Track consumption for lazy cloning
        var consumptionKey = $"{sourceNodeId}:{fromPort}";
        var edgeId = $"{edge.From}:{edge.FromPort ?? 0}->{edge.To}:{edge.ToPort ?? 0}";

        // Apply cloning strategy
        return policy switch
        {
            CloningPolicy.AlwaysClone => CloneOutputs(outputs),
            CloningPolicy.NeverClone => outputs, // Share reference (requires immutable handlers)
            CloningPolicy.LazyClone => IsFirstConsumer(context, consumptionKey, edgeId)
                ? outputs // First gets original (zero copy)
                : CloneOutputs(outputs), // Subsequent get clones
            _ => CloneOutputs(outputs) // Default to safe
        };
    }

    /// <summary>
    /// Checks if this edge is the first consumer of the output and marks it as consumed.
    /// Thread-safe for parallel execution.
    /// </summary>
    private bool IsFirstConsumer(TContext context, string consumptionKey, string edgeId)
    {
        var consumers = context.InternalConsumedOutputs.GetOrAdd(consumptionKey, _ => new HashSet<string>());

        lock (consumers)
        {
            var isFirst = consumers.Count == 0;
            consumers.Add(edgeId);
            return isFirst;
        }
    }

    /// <summary>
    /// Deep clones outputs using source-generated JSON serialization.
    /// Handles circular references and preserves type information.
    /// </summary>
    private Dictionary<string, object> CloneOutputs(Dictionary<string, object> outputs)
    {
        return Abstractions.Serialization.OutputCloner.DeepClone(outputs);
    }

    /// <summary>
    /// Adds outputs to inputs with namespace prefix for source attribution.
    /// </summary>
    private void AddOutputsWithNamespace(
        HandlerInputs inputs,
        string sourceNodeId,
        Dictionary<string, object> outputs)
    {
        foreach (var kvp in outputs)
        {
            inputs.Add($"{sourceNodeId}.{kvp.Key}", kvp.Value);
        }
    }

    /// <summary>
    /// Validates inputs against declared schemas.
    /// Returns list of validation error messages (empty if valid).
    /// </summary>
    private List<string> ValidateInputs(
        HandlerInputs inputs,
        IReadOnlyDictionary<string, Abstractions.Validation.InputSchema> schemas)
    {
        var errors = new List<string>();

        foreach (var (inputName, schema) in schemas)
        {
            var hasValue = inputs.TryGet<object>(inputName, out var value);

            // Check required
            if (!hasValue && schema.Required)
            {
                errors.Add($"Required input '{inputName}' is missing");
                continue;
            }

            // Apply default if missing and optional
            if (!hasValue && schema.DefaultValue != null)
            {
                inputs.Add(inputName, schema.DefaultValue);
                continue;
            }

            if (!hasValue)
                continue; // Optional and no default

            // Type check
            if (value != null && !schema.Type.IsInstanceOfType(value))
            {
                errors.Add($"Input '{inputName}' has type {value.GetType().Name}, " +
                          $"expected {schema.Type.Name}");
                continue;
            }

            // Custom validation
            if (schema.Validator != null)
            {
                var result = schema.Validator.Validate(inputName, value);
                if (!result.IsValid)
                {
                    errors.AddRange(result.Errors);
                }
            }
        }

        return errors;
    }

    private void HandleSuccess(TContext context, Node node, NodeExecutionResult.Success success)
    {
        NodeRunOf(context)?.Settle(Abstractions.Journal.GraphNodeOutcome.Succeeded);
        var isCacheHit = success.Metadata?.CustomMetrics?.ContainsKey("CacheHit") == true;

        context.Log("Orchestrator",
            $"Node {node.Id} completed successfully in {success.Duration.TotalMilliseconds:F2}ms{(isCacheHit ? " (from cache)" : "")}",
            LogLevel.Information, nodeId: node.Id);

        // Validate that all outputs are serializable (for cloning)
        foreach (var portOutput in success.PortOutputs)
        {
            try
            {
                Abstractions.Serialization.OutputCloner.ValidateSerializable(portOutput.Value);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"Node {node.Id} produced non-serializable outputs on port {portOutput.Key}: {ex.Message}",
                    ex
                );
            }
        }

        var port0Outputs = success.PortOutputs.TryGetValue(0, out var outputs) ? outputs : new Dictionary<string, object>();

        // Store ALL port outputs for multi-port routing
        // Format: "node_output:{nodeId}:port:{portNumber}"
        foreach (var portOutput in success.PortOutputs)
        {
            var portChannelName = NodeOutputChannelName(node.Id, portOutput.Key);
            context.Channels[portChannelName].Set(portOutput.Value);
        }

        // Store result for upstream condition evaluation
        context.Channels[$"node_result:{node.Id}"].Set(success);

        // Track output hash for change-aware iteration (always track, even if not enabled)
        // This ensures hashes are available if the feature is enabled mid-execution
        var options = context.Graph.IterationOptions;
        var excludeFields = options?.IgnoreFieldsForChangeDetection;
        var algorithm = options?.HashAlgorithm ?? Abstractions.Graph.OutputHashAlgorithm.XxHash64;
        var outputHash = ComputeOutputHash(port0Outputs, excludeFields, algorithm);
        context.InternalOutputHashes[node.Id] = outputHash;

        // Cache the result if caching is enabled and this wasn't a cache hit
        if (!isCacheHit && _cacheStore != null && context.InternalCurrentFingerprints.TryGetValue(node.Id, out var fingerprint))
        {
            var cachedResult = new CachedNodeResult
            {
                Outputs = port0Outputs,
                CachedAt = DateTimeOffset.UtcNow,
                Duration = success.Duration,
                Metadata = success.Metadata.CustomMetrics != null
                    ? new Dictionary<string, object>(success.Metadata.CustomMetrics)
                    : null
            };

            _ = CacheResultAsync(context, node.Id, fingerprint, cachedResult);
        }

        // Register artifact if node produces one (Phase 1: Data Orchestration Primitives)
        if (node.ProducesArtifact != null && _artifactRegistry != null)
        {
            var version = context.InternalCurrentFingerprints.TryGetValue(node.Id, out var fp) ? fp : Guid.NewGuid().ToString();

            // Collect input artifact versions for lineage tracking
            var inputVersions = GetInputArtifactVersions(context, node);

            // Phase 5: Prefix artifact key with current namespace (if any)
            var qualifiedPath = context.CurrentNamespace != null && context.CurrentNamespace.Count > 0
                ? context.CurrentNamespace.Concat(node.ProducesArtifact.Path).ToList()
                : node.ProducesArtifact.Path;

            // Determine artifact key with partition (if current context has partition)
            var artifactKey = context.CurrentPartition != null
                ? new ArtifactKey { Path = qualifiedPath, Partition = context.CurrentPartition }
                : new ArtifactKey { Path = qualifiedPath, Partition = node.ProducesArtifact.Partition };

            var metadata = new ArtifactMetadata
            {
                CreatedAt = DateTimeOffset.UtcNow,
                InputVersions = inputVersions,
                ProducedByNodeId = node.Id,
                ExecutionId = context.ExecutionId,
                CustomMetadata = success.Metadata?.CustomMetrics != null
                    ? new Dictionary<string, object>(success.Metadata.CustomMetrics)
                    : null
            };

            // Register artifact synchronously to ensure it's available for MaterializeAsync
            // (MaterializeAsync depends on artifacts being registered to resolve producers)
            try
            {
                _artifactRegistry.RegisterAsync(artifactKey, version, metadata).GetAwaiter().GetResult();

                context.Log("Orchestrator",
                    $"Registered artifact {artifactKey} version {version.Substring(0, Math.Min(8, version.Length))}",
                    LogLevel.Debug, nodeId: node.Id);
            }
            catch (Exception ex)
            {
                context.Log("Orchestrator",
                    $"Failed to register artifact {artifactKey} for node {node.Id}: {ex.Message}",
                    LogLevel.Warning, nodeId: node.Id);
            }
        }

        // Mark node as complete
        context.MarkNodeComplete(node.Id);

        // Update state to Succeeded
        context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Succeeded.ToString());

        // Emit node completed event
        Emit(context, new Abstractions.Events.NodeExecutionCompletedEvent
        {
            NodeId = node.Id,
            HandlerName = node.HandlerName ?? node.Type.ToString(),
            Progress = (float)context.CompletedNodes.Count / context.Graph.Nodes.Count(n => !n.RecoveryOnly),
            Outputs = port0Outputs, // Include port 0 outputs for downstream consumers
            Duration = success.Duration,
            Result = success,
            GraphContext = CreateGraphExecutionContext(context),
            Kind = HPD.Events.EventKind.Lifecycle,
            Channel = HPD.Events.EventChannel.Synchronous
        });
    }

    private async Task HandleFailureAsync(TContext context, Node node, NodeExecutionResult.Failure failure, CancellationToken cancellationToken, int attempt = 1)
    {
        context.Log("Orchestrator",
            $"Node {node.Id} failed: {failure.Exception.Message} (Severity: {failure.Severity})",
            LogLevel.Error, nodeId: node.Id, exception: failure.Exception);

        // Check if we should retry
        // Nobody answering an approval is no reason to run the node again.
        if (node.RetryPolicy != null && failure.ErrorCode != ApprovalTimedOut && failure.ErrorCode != ExternalTaskTimedOut &&
            failure.ErrorCode != Abstractions.Journal.GraphEffectUnknownException.Reason &&
            node.RetryPolicy.ShouldRetry(failure, attempt))
        {
            var executionCount = attempt;
            if (executionCount < node.RetryPolicy.MaxAttempts)
            {
                var delay = node.RetryPolicy.GetDelay(executionCount);
                context.Log("Orchestrator",
                    $"Retrying node {node.Id} after {delay.TotalMilliseconds}ms (attempt {executionCount + 1}/{node.RetryPolicy.MaxAttempts})",
                    LogLevel.Warning, nodeId: node.Id);

                await Task.Delay(delay, cancellationToken);
                await ExecuteNodeAsync(context, node, cancellationToken, attempt + 1);
                return;
            }
        }

        NodeRunOf(context)?.Settle(Abstractions.Journal.GraphNodeOutcome.Failed, failure.Exception, failure.ErrorCode);

        // Apply error propagation policy
        var policy = node.ErrorPolicy ?? ErrorPropagationPolicy.StopGraph(); // Default: StopGraph

        // Check if error should propagate based on custom predicate
        if (policy.ShouldPropagate != null && !policy.ShouldPropagate(failure.Exception))
        {
            context.Log("Orchestrator",
                $"Error in node {node.Id} filtered by ShouldPropagate predicate - not propagating",
                LogLevel.Warning, nodeId: node.Id);
            return; // Don't propagate this error
        }

        if (policy.Mode != PropagationMode.ExecuteFallback)
        {
            context.InternalFailedNodes.TryAdd(node.Id, failure.Exception);
            context.Channels[$"node_result:{node.Id}"].Set(failure);
            context.AddTag($"node_state:{node.Id}", NodeState.Failed.ToString());
            Emit(context, new NodeExecutionCompletedEvent
            {
                NodeId = node.Id, HandlerName = node.HandlerName ?? node.Type.ToString(),
                Duration = failure.Duration, Result = failure,
                Kind = EventKind.Lifecycle, Channel = EventChannel.Synchronous
            });
        }

        switch (policy.Mode)
        {
            case PropagationMode.StopGraph:
                // Immediately stop entire graph execution
                context.Log("Orchestrator",
                    $"Stopping graph execution due to failure in node {node.Id} (Mode: StopGraph)",
                    LogLevel.Error, nodeId: node.Id);
                throw new GraphExecutionException($"Node {node.Id} failed: {failure.Exception.Message}", failure.Exception);

            case PropagationMode.SkipDependents:
                // Mark this node as failed, downstream dependents will be skipped
                context.InternalFailedNodes.TryAdd(node.Id, failure.Exception);
                context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Failed.ToString());
                context.Log("Orchestrator",
                    $"Node {node.Id} failed - downstream dependents will be skipped (Mode: SkipDependents)",
                    LogLevel.Warning, nodeId: node.Id);
                // The node has finished: an upstream rule counts it as done, and its dependents are skipped for it.
                context.MarkNodeComplete(node.Id);
                break;

            case PropagationMode.ExecuteFallback:
                await ExecuteRecoveryAsync(context, node, failure, cancellationToken);
                break;

            case PropagationMode.Isolate:
                // Isolate error - don't affect downstream nodes
                // Note: Still mark as Failed for observability, just don't propagate
                context.InternalFailedNodes.TryAdd(node.Id, failure.Exception);
                context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Failed.ToString());
                context.Log("Orchestrator",
                    $"Node {node.Id} failed but error is isolated - downstream nodes will continue (Mode: Isolate)",
                    LogLevel.Warning, nodeId: node.Id);
                // Store result for upstream condition evaluation
                context.Channels[$"node_result:{node.Id}"].Set(failure);
                // Mark as complete so downstream nodes can execute
                context.MarkNodeComplete(node.Id);
                break;

            default:
                throw new NotSupportedException($"Propagation mode {policy.Mode} is not supported");
        }
    }

    /// <summary>
    /// Settles a node as skipped, whatever the reason, and reports it: a <see cref="Abstractions.Events.NodeSkippedEvent"/>
    /// with the reason's code and the dependency it names, then the completed event with the skipped result.
    /// </summary>
    /// <param name="potentialSources">The nodes whose edges could have led here, for a skip whose conditions did not hold.</param>
    private void HandleSkipped(
        TContext context,
        Node node,
        NodeExecutionResult.Skipped skipped,
        IReadOnlyList<string>? potentialSources = null)
    {
        Emit(context, new Abstractions.Events.NodeSkippedEvent
        {
            NodeId = node.Id,
            Reason = skipped.Message ?? skipped.Reason.ToString(),
            Code = skipped.Reason,
            Dependency = skipped.Dependency,
            PotentialSourceNodes = potentialSources ?? (skipped.Dependency is { } dependency ? [dependency] : null),
            GraphContext = CreateGraphExecutionContext(context)
        });
        NodeRunOf(context)?.Settle(Abstractions.Journal.GraphNodeOutcome.Skipped);
        // Update state to Skipped
        context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Skipped.ToString());

        context.Log("Orchestrator",
            $"Node {node.Id} skipped: {skipped.Reason} - {skipped.Message}",
            LogLevel.Information, nodeId: node.Id);

        // Store result for upstream condition evaluation
        context.Channels[$"node_result:{node.Id}"].Set(skipped);

        // Mark node as complete so it doesn't block downstream execution
        context.MarkNodeComplete(node.Id);

        // Emit node skipped event
        Emit(context, new Abstractions.Events.NodeExecutionCompletedEvent
        {
            NodeId = node.Id,
            HandlerName = node.HandlerName ?? node.Type.ToString(),
            Progress = (float)context.CompletedNodes.Count / context.Graph.Nodes.Count(n => !n.RecoveryOnly),
            Duration = TimeSpan.Zero,
            Result = skipped,
            GraphContext = CreateGraphExecutionContext(context),
            Kind = HPD.Events.EventKind.Lifecycle,
            Channel = HPD.Events.EventChannel.Synchronous
        });
    }

    /// <summary>
    /// Handles node suspension with layered suspension pattern:
    /// 1. Durability: the scheduler journals the suspension
    /// 2. Reactivity: Emit request event (if coordinator available)
    /// 3. Waiting: Await response with timeout
    /// 4. Fallback: On timeout/denial, return false to halt cleanly
    /// </summary>
    /// <returns>True if approved and should continue, false if should halt</returns>
    private async Task<bool> HandleSuspendedAsync(
        TContext context,
        Node node,
        NodeExecutionResult.Suspended suspended,
        CancellationToken ct)
    {
        // Check if sensor polling pattern
        if (suspended.Reason == Abstractions.Execution.SuspendReason.PollingCondition ||
            suspended.Reason == Abstractions.Execution.SuspendReason.ResourceWait)
        {
            // Update state to Polling
            context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Polling.ToString());
            return await HandleSensorPollingAsync(context, node, suspended, ct);
        }

        // Waiting on something outside the graph: the scheduler journals the suspension. Resuming runs the node again,
        // unless the suspension was answered meanwhile: then the answer is its result.
        context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Suspended.ToString());
        context.Log("Orchestrator",
            $"Node {node.Id} suspended for external input: {suspended.Message}",
            LogLevel.Information, nodeId: node.Id);
        context.AddTag("suspended_nodes", node.Id);
        context.AddTag($"suspend_token:{node.Id}", suspended.SuspendToken);
        if (suspended.ResumeValue != null)
        {
            context.Channels[$"suspend_resume:{node.Id}"].Set(suspended.ResumeValue);
        }
        return false;
    }

    /// <summary>The error code of a node whose external task was not answered by its deadline.</summary>
    internal const string ExternalTaskTimedOut = "EXTERNAL_TASK_TIMEOUT";

    /// <summary>
    /// The deadline of an external-task suspension with a maximum wait: the one journaled when the node first
    /// suspended, so suspending again on resume keeps it, else now plus the wait.
    /// </summary>
    private static DateTimeOffset? ExternalTaskDeadline(TContext context, NodeExecutionResult.Suspended suspended)
    {
        if (suspended.Reason != Abstractions.Execution.SuspendReason.ExternalTaskWait || suspended.MaxWaitTime is not { } wait)
            return null;
        return NodeRunOf(context)?.RecordedSuspension is
            { Reason: Abstractions.Journal.GraphSuspensionReasons.External, Deadline: { } recorded }
            ? recorded
            : DateTimeOffset.UtcNow + wait;
    }

    private async Task CacheResultAsync(
        TContext context,
        string nodeId,
        string fingerprint,
        CachedNodeResult result)
    {
        try
        {
            await _cacheStore!.SetAsync(fingerprint, result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            context.Log("Orchestrator", $"Failed to cache result for node {nodeId}: {ex.Message}",
                LogLevel.Warning, nodeId: nodeId);
        }
    }

    /// <summary>
    /// Handles sensor polling with iterative active waiting (stack-safe, no recursion).
    /// Retries in-place until condition met or timeout.
    /// </summary>
    private async Task<bool> HandleSensorPollingAsync(
        TContext context,
        Node node,
        NodeExecutionResult.Suspended suspended,
        CancellationToken ct)
    {
        // A resumed execution polls on from where the journal says it got to.
        var nodeRun = NodeRunOf(context);
        var recordedPoll = nodeRun?.RecordedPoll;
        var startTime = recordedPoll?.PollingStartedAt ?? DateTimeOffset.UtcNow;
        var currentAttempt = recordedPoll?.PollAttempt ?? 0;
        var maxWaitTime = suspended.MaxWaitTime ?? TimeSpan.MaxValue;
        var maxRetries = suspended.MaxRetries ?? int.MaxValue;

        context.Log("Orchestrator",
            $"Node {node.Id} polling (attempt {currentAttempt}, retry after {suspended.RetryAfter})",
            LogLevel.Debug, nodeId: node.Id);

        // Emit initial polling event
        Emit(context, new Abstractions.Events.NodePollingEvent
        {
            NodeId = node.Id,
            ExecutionId = context.ExecutionId,
            SuspendToken = suspended.SuspendToken,
            AttemptNumber = currentAttempt,
            RetryAfter = suspended.RetryAfter!.Value,
            MaxWaitTime = maxWaitTime
        });

        // ITERATIVE POLLING LOOP (stack-safe)
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

            // Publish polling state in context tags for observers; resume reads the journaled poll instead
            var currentPollingState = new HPD.Graph.Abstractions.Serialization.PollingState
            {
                StartTime = startTime,
                AttemptNumber = currentAttempt,
                SuspendToken = suspended.SuspendToken,
                RetryAfter = suspended.RetryAfter!.Value,
                MaxWaitTime = maxWaitTime
            };
            context.AddTag($"polling_info:{node.Id}", System.Text.Json.JsonSerializer.Serialize(
                currentPollingState,
                GraphJsonSerializerContext.Default.PollingState
            ));


            // Journal the poll first (durability)
            if (nodeRun is not null)
            {
                await nodeRun.Run.Journal.AppendAsync(new Abstractions.Journal.PollAttemptedEntry
                {
                    NodePath = nodeRun.Path,
                    Iteration = nodeRun.Iteration,
                    Token = suspended.SuspendToken,
                    PollAttempt = currentAttempt,
                    PollingStartedAt = startTime,
                    NextRetryAt = DateTimeOffset.UtcNow + suspended.RetryAfter!.Value
                }, ct);
            }

            // Check timeout (important after resume or after delays)
            var elapsed = DateTimeOffset.UtcNow - startTime;
            if (elapsed >= maxWaitTime)
            {
                context.Log("Orchestrator",
                    $"Node {node.Id} polling timed out after {elapsed}",
                    LogLevel.Warning, nodeId: node.Id);

                // Clear polling state
                context.RemoveTag($"polling_info:{node.Id}");

                // Create failure result and handle it
                var timeoutFailure = new NodeExecutionResult.Failure(
                    Exception: new TimeoutException($"Sensor polling timeout after {elapsed}"),
                    Severity: Abstractions.Execution.ErrorSeverity.Fatal,
                    IsTransient: false,
                    Duration: elapsed
                );

                // Emit timeout event
                Emit(context, new Abstractions.Events.NodePollingTimeoutEvent
                {
                    NodeId = node.Id,
                    ExecutionId = context.ExecutionId,
                    SuspendToken = suspended.SuspendToken,
                    Elapsed = elapsed
                });

                // Clear polling state
                context.RemoveTag($"polling_info:{node.Id}");

                // Store result BEFORE calling HandleFailureAsync (in case it throws)
                context.Channels[$"node_result:{node.Id}"].Set(timeoutFailure);

                // Handle failure through normal error propagation system
                // This applies the node's error policy (Isolate, StopGraph, etc.)
                try
                {
                    await HandleFailureAsync(context, node, timeoutFailure, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw;
                }

                return true; // Continue execution if error policy allows it
            }

            // Wait before retry (always wait in polling loop since we already executed once to get here)
            await Task.Delay(suspended.RetryAfter!.Value, ct);

            // Increment attempt count BEFORE executing (so we can check if we've exceeded maxRetries)
            currentAttempt++;

            // Check max retries BEFORE executing the next attempt
            // currentAttempt now represents the NEXT execution number (including the initial one)
            // So if maxRetries=3, we allow attempts 0, 1, 2 (3 total calls)
            // currentAttempt=3 means we're about to do the 4th call, which exceeds maxRetries
            if (currentAttempt >= maxRetries)
            {
                context.Log("Orchestrator",
                    $"Node {node.Id} exceeded max retries ({maxRetries})",
                    LogLevel.Warning, nodeId: node.Id);

                // Clear polling state
                context.RemoveTag($"polling_info:{node.Id}");

                // Create failure result and handle it
                var maxRetriesFailure = new NodeExecutionResult.Failure(
                    Exception: new InvalidOperationException($"Max polling retries exceeded ({currentAttempt})"),
                    Severity: Abstractions.Execution.ErrorSeverity.Fatal,
                    IsTransient: false,
                    Duration: TimeSpan.Zero
                );

                // Emit max retries event
                Emit(context, new Abstractions.Events.NodePollingMaxRetriesEvent
                {
                    NodeId = node.Id,
                    ExecutionId = context.ExecutionId,
                    SuspendToken = suspended.SuspendToken,
                    Attempts = currentAttempt
                });

                // Store result BEFORE calling HandleFailureAsync (in case it throws)
                context.Channels[$"node_result:{node.Id}"].Set(maxRetriesFailure);

                // Handle failure through normal error propagation system
                // This applies the node's error policy (Isolate, StopGraph, etc.)
                try
                {
                    await HandleFailureAsync(context, node, maxRetriesFailure, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw;
                }

                return true; // Continue execution if error policy allows it
            }

            // Re-execute node (polling check)
            context.Log("Orchestrator",
                $"Node {node.Id} retrying polling check (attempt {currentAttempt})",
                LogLevel.Debug, nodeId: node.Id);

            // State back to Running for retry
            context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Running.ToString());

            var inputs = PrepareInputs(context, node);
            var retryResult = await InvokeHandlerAsync(context, node, inputs, ct);

            // Check result - loop continues if still suspended, exits otherwise
            if (retryResult is NodeExecutionResult.Suspended retrySuspended &&
                (retrySuspended.Reason == Abstractions.Execution.SuspendReason.PollingCondition ||
                 retrySuspended.Reason == Abstractions.Execution.SuspendReason.ResourceWait))
            {
                // Still suspended - continue loop
                continue;
            }

            // Not suspended anymore (success, failure, or different suspension type)
            // Clear polling state BEFORE handling result (so the node's commit does not carry it)
            context.RemoveTag($"polling_info:{node.Id}");
            if (retryResult is NodeExecutionResult.Success)
            {
            }

            // Handle the final result
            return await HandleNodeResultAsync(context, node, retryResult, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean up polling state on cancellation
            context.RemoveTag($"polling_info:{node.Id}");

            // The execution is being stopped: the node does not settle, so a resumed execution polls on.
            context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Cancelled.ToString());
            throw;
        }
    }

    /// <summary>
    /// Handle node result after polling completes or fails.
    /// </summary>
    private async Task<bool> HandleNodeResultAsync(
        TContext context,
        Node node,
        NodeExecutionResult result,
        CancellationToken ct)
    {
        result = await ApproveAsync(context, node, result, ct);
        switch (result)
        {
            case NodeExecutionResult.Success success:
                HandleSuccess(context, node, success);
                return true; // Continue to next node

            case NodeExecutionResult.Failure failure:
                await HandleFailureAsync(context, node, failure, ct);
                return false; // Halt execution

            case NodeExecutionResult.Skipped skipped:
                HandleSkipped(context, node, skipped);
                return false; // Halt execution

            case NodeExecutionResult.Suspended s:
                // Different type of suspension (e.g., HITL)
                return await HandleSuspendedAsync(context, node, s, ct);

            case NodeExecutionResult.Cancelled cancelled:
                HandleCancelled(context, node, cancelled);
                return false; // Halt execution

            default:
                context.MarkNodeComplete(node.Id);
                return true; // Continue for other result types
        }
    }

    private void HandleCancelled(TContext context, Node node, NodeExecutionResult.Cancelled cancelled)
    {
        // Update state to Cancelled
        context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Cancelled.ToString());

        context.Log("Orchestrator",
            $"Node {node.Id} cancelled: {cancelled.Reason} - {cancelled.Message}",
            LogLevel.Warning, nodeId: node.Id);

        NodeRunOf(context)?.Settle(Abstractions.Journal.GraphNodeOutcome.Cancelled);
        throw new GraphNodeCancelledException($"Node {node.Id} was cancelled: {cancelled.Reason}");
    }

    /// <summary>
    /// For a node that joins with <see cref="NodeJoin.AllSucceeded"/>, the skip it settles as when a dependency (the
    /// source of an incoming edge, back edges aside) was skipped or failed; null when it may go on to its edges. An
    /// incoming edge with an upstream rule hands the decision to the edges.
    /// </summary>
    private static NodeExecutionResult.Skipped? JoinBlocked(TContext context, Node node)
    {
        if (node.Join != NodeJoin.AllSucceeded)
            return null;
        var backEdges = context.Graph.GetBackEdges();
        var incoming = context.Graph.GetIncomingEdges(node.Id)
            .Where(edge => edge.From != node.Id && !backEdges.Any(back => back.Edge == edge))
            .ToList();
        if (incoming.Any(edge => edge.Upstream is not null))
            return null;

        foreach (var dependency in incoming.Select(edge => edge.From).Distinct(StringComparer.Ordinal))
        {
            if (!context.IsNodeComplete(dependency))
                continue;
            var result = context.Channels.Contains($"node_result:{dependency}")
                ? context.Channels[$"node_result:{dependency}"].Get<NodeExecutionResult>()
                : null;
            if (context.InternalFailedNodes.ContainsKey(dependency) || result is NodeExecutionResult.Failure)
            {
                return new NodeExecutionResult.Skipped(SkipReason.DependencyFailed,
                    $"Dependency '{dependency}' failed, and '{node.Id}' runs only when all its dependencies succeed.",
                    dependency);
            }
            if (result is NodeExecutionResult.Skipped)
            {
                return new NodeExecutionResult.Skipped(SkipReason.DependencySkipped,
                    $"Dependency '{dependency}' was skipped, and '{node.Id}' runs only when all its dependencies succeed.",
                    dependency);
            }
        }
        return null;
    }

    /// <summary>
    /// Checks if a node should be skipped due to a failed dependency.
    /// Used for SkipDependents error propagation mode. A node with an incoming edge that carries an upstream rule is
    /// left to its edges, and a failure is not looked for beyond a dependency that succeeded: that node took the
    /// failure in.
    /// </summary>
    private bool ShouldSkipDueToFailedDependency(TContext context, Node node)
    {
        if (context.Graph.GetIncomingEdges(node.Id).Any(edge => edge.Upstream is not null))
            return false;
        var ancestors = new HashSet<string>();
        var pending = new Stack<string>(context.Graph.GetIncomingEdges(node.Id).Select(e => e.From));
        while (pending.TryPop(out var upstream))
        {
            if (!ancestors.Add(upstream) || Succeeded(context, upstream))
                continue;
            foreach (var edge in context.Graph.GetIncomingEdges(upstream)) pending.Push(edge.From);
        }
        foreach (var failedId in context.InternalFailedNodes.Keys)
        {
            if (!ancestors.Contains(failedId)) continue;
            var policy = context.ExecutionLedger.TerminalPolicies.TryGetValue(failedId, out var terminal)
                ? terminal : context.Graph.GetNode(failedId)?.ErrorPolicy;
            if (policy?.Mode != PropagationMode.SkipDependents || policy.AffectedNodes is not null && !policy.AffectedNodes.Contains(node.Id)) continue;
            var skipped = new NodeExecutionResult.Skipped(SkipReason.DependencyFailed,
                $"Dependency '{failedId}' failed, and its error policy skips the nodes that depend on it.", failedId);
            HandleSkipped(context, node, skipped);
            context.Channels[$"skip_reason:{node.Id}"].Set(skipped.Reason);
            return true;
        }

        return false;

        static bool Succeeded(TContext context, string nodeId) =>
            context.IsNodeComplete(nodeId) && context.Channels.Contains($"node_result:{nodeId}") &&
            context.Channels[$"node_result:{nodeId}"].Get<NodeExecutionResult>() is NodeExecutionResult.Success;
    }

    /// <summary>
    /// Evaluates whether a node should be skipped based on incoming edge conditions.
    /// Returns (shouldSkip, detailsForLogging).
    /// </summary>
    /// <remarks>
    /// A node should be skipped if ALL of the following are true:
    /// - It has incoming edges (not a START node)
    /// - All source nodes have completed
    /// - No incoming edge conditions evaluate to true (including unconditional and default edges)
    /// </remarks>
    private static bool IsUnconditional(Edge edge) => edge.When is null && edge.Upstream is null && !edge.IsDefault;

    // One check of an edge's retry condition written as an expression, against the outputs of the edge's source.
    private static bool RetryUntilHolds(TContext context, Edge edge, Abstractions.Expressions.Expression until, int check)
    {
        var channel = NodeOutputChannelName(edge.From, edge.FromPort ?? 0);
        var outputs = context.Channels.Contains(channel) ? context.Channels[channel].Get<Dictionary<string, object>>() : null;
        try
        {
            return Expressions.ExpressionEvaluator.Test(until, Expressions.ExpressionScope.ForRetry(context, outputs, edge, check));
        }
        catch (Abstractions.Expressions.ExpressionException exception)
        {
            throw new Abstractions.Expressions.ExpressionException(exception.Code,
                $"The retry condition of the edge '{edge.From}' -> '{edge.To}' ({until.GetDescription()}) failed: {exception.Detail}",
                exception.Operator, exception.Limit, exception);
        }
    }

    /// <summary>
    /// Waits out an edge's <see cref="Edge.Delay"/> before its target runs: a short delay in place, a long one by
    /// journaling the deadline and suspending; a resumed execution waits out what is left of one it journaled.
    /// </summary>
    private async Task WaitOutEdgeDelayAsync(TContext context, Node node, Edge edge, CancellationToken cancellationToken)
    {
        //  NEW: Edge DELAY evaluation
        if (edge.Delay.HasValue &&
            NodeRunOf(context)?.RecordedSuspension is { Reason: Abstractions.Journal.GraphSuspensionReasons.EdgeDelay } delayed)
        {
            // A resumed execution waits out what is left of the delay it journaled.
            if (delayed.Deadline is { } due && due > DateTimeOffset.UtcNow)
            {
                throw new GraphSuspendedException(node.Id, delayed.Token, delayed.Message)
                {
                    Reason = delayed.Reason,
                    Deadline = due,
                    Journaled = true
                };
            }
        }
        else if (edge.Delay.HasValue)
        {
            var delayDuration = edge.Delay.Value;

            // Smart threshold: < 30s = synchronous Task.Delay, >= 30s = journal the deadline and suspend
            if (delayDuration < TimeSpan.FromSeconds(30))
            {
                // Short delay - execute synchronously
                context.Log("Orchestrator",
                    $"Edge {edge.From}→{edge.To}: short delay {delayDuration.TotalSeconds}s (synchronous)",
                    LogLevel.Debug, nodeId: node.Id);

                await Task.Delay(delayDuration, cancellationToken);
            }
            else
            {
                // Long delay - journal the deadline and suspend
                context.Log("Orchestrator",
                    $"Edge {edge.From}→{edge.To}: long delay {delayDuration.TotalSeconds}s (suspending)",
                    LogLevel.Information, nodeId: node.Id);

                throw new GraphSuspendedException(
                    node.Id,
                    Guid.NewGuid().ToString(),
                    $"Edge {edge.From}→{edge.To} delay: {delayDuration}")
                {
                    Reason = Abstractions.Journal.GraphSuspensionReasons.EdgeDelay,
                    Deadline = DateTimeOffset.UtcNow + delayDuration
                };
            }
        }
    }

    private async Task<(bool ShouldSkip, string Details, IReadOnlyList<string>? PotentialSources, NodeExecutionResult.Skipped? Skip)> EvaluateSkipConditions(TContext context, Node node, CancellationToken cancellationToken)
    {
        // Get all incoming edges
        var incomingEdges = context.Graph.GetIncomingEdges(node.Id);

        // Emit diagnostic for skip condition evaluation
        context.EmitDebug("EvaluateSkipConditions",
            $"Evaluating {node.Id}: CompletedNodes=[{string.Join(",", context.CompletedNodes)}], Channels=[{string.Join(",", context.Channels.ChannelNames)}]",
            nodeId: node.Id);

        // No incoming edges = always execute (START node or explicit entry point)
        if (incomingEdges.Count == 0)
            return (false, "No incoming edges", null, null);

        var evaluatedEdges = new List<string>();
        var hasAnyCompletedSource = false;
        var failedEdgeSources = new List<string>();

        var loopedBack = NodeRunOf(context)?.Run.TriggeredBackEdges ?? [];
        foreach (var edge in incomingEdges)
        {
            // A loop edge that brought the node round again has its delay waited out; its source runs again after
            // the node, so it is not yet complete.
            if (loopedBack.Contains(edge))
                await WaitOutEdgeDelayAsync(context, node, edge, cancellationToken);

            // Skip edges from incomplete nodes (they haven't run yet - topology will handle scheduling)
            if (!context.IsNodeComplete(edge.From))
            {
                evaluatedEdges.Add($"{edge.From}→{edge.To}: source incomplete");
                context.EmitTrace("EvaluateSkipConditions", $"Edge {edge.From}→{edge.To}: source NOT complete", nodeId: node.Id);
                continue;
            }

            hasAnyCompletedSource = true;

            // ========== PHASE 4: TEMPORAL OPERATORS - Edge-level temporal checks ==========

            if (!loopedBack.Contains(edge))
                await WaitOutEdgeDelayAsync(context, node, edge, cancellationToken);

            //  NEW: Edge RETRY POLICY evaluation (polling)
            if (edge.RetryPolicy != null)
            {
                var policy = edge.RetryPolicy;

                // The failed checks so far are the edge's retry suspensions in the journal, so a resumed execution
                // carries on the count and the clock from the first one.
                var nodeRun = NodeRunOf(context);
                var tokenPrefix = $"edge-retry:{edge.From}->{edge.To}:";
                var earlier = nodeRun is null
                    ? []
                    : nodeRun.Run.Journal.ForPath(nodeRun.Path, nodeRun.Run.Floor)
                        .OfType<Abstractions.Journal.NodeSuspendedEntry>()
                        .Where(entry => entry.Iteration == nodeRun.Iteration &&
                                        entry.Token.StartsWith(tokenPrefix, StringComparison.Ordinal))
                        .ToList();

                var retryConditionMet = policy.RetryCondition != null
                    ? await policy.RetryCondition(context)
                    : policy.Until is not { } until || RetryUntilHolds(context, edge, until, earlier.Count);

                if (!retryConditionMet)
                {
                    // What this check read of non-deterministic functions is journaled before the run waits.
                    await RecordExpressionValuesAsync(context, cancellationToken);
                    var now = DateTimeOffset.UtcNow;
                    var firstFailure = earlier.Count > 0 ? earlier[0].At : now;
                    var waited = now - firstFailure;
                    if ((policy.MaxRetries is { } maxRetries && earlier.Count >= maxRetries) ||
                        (policy.MaxWaitTime is { } maxWait && earlier.Count > 0 && waited >= maxWait))
                    {
                        if (policy.ExhaustedBehavior == EdgeRetryExhaustedBehavior.SkipNode)
                        {
                            context.Log("Orchestrator",
                                $"Edge {edge.From}→{edge.To}: retry policy exhausted after {earlier.Count + 1} checks, skipping {node.Id}",
                                LogLevel.Warning, nodeId: node.Id);
                            return (true, $"Edge {edge.From}→{edge.To}: retry policy exhausted", null,
                                new NodeExecutionResult.Skipped(SkipReason.MaxAttemptsExceeded,
                                    $"The edge '{edge.From}' -> '{edge.To}' gave up waiting after {earlier.Count + 1} failed check(s)."));
                        }
                        throw new GraphEdgeRetryExhaustedException(edge.From, edge.To, earlier.Count + 1, waited);
                    }

                    var deadline = now + policy.RetryInterval;
                    if (policy.MaxWaitTime is { } limit && firstFailure + limit < deadline)
                        deadline = firstFailure + limit;
                    context.Log("Orchestrator",
                        $"Edge {edge.From}→{edge.To}: retry condition not met, suspending until {deadline:O}",
                        LogLevel.Information, nodeId: node.Id);

                    throw new GraphSuspendedException(
                        node.Id,
                        tokenPrefix + Guid.NewGuid().ToString("N"),
                        $"Edge {edge.From}→{edge.To}: retry condition not met")
                    {
                        Reason = Abstractions.Journal.GraphSuspensionReasons.EdgeRetry,
                        Deadline = deadline
                    };
                }

                context.Log("Orchestrator",
                    $"Edge {edge.From}→{edge.To}: retry condition satisfied",
                    LogLevel.Debug, nodeId: node.Id);
            }

            // Get source node outputs. A loop clears the channel of a node it runs again, which leaves it empty.
            var channelName = NodeOutputChannelName(edge.From, edge.FromPort ?? 0);
            if (!context.Channels.Contains(channelName) ||
                context.Channels[channelName].Get<Dictionary<string, object>>() is null)
            {
                var sourcePolicy = context.ExecutionLedger.TerminalPolicies.TryGetValue(edge.From, out var terminalPolicy)
                    ? terminalPolicy : context.Graph.GetNode(edge.From)?.ErrorPolicy;
                if (sourcePolicy?.Mode == PropagationMode.Isolate && context.InternalFailedNodes.ContainsKey(edge.From)
                    && IsUnconditional(edge))
                    return (false, "Unconditional dependency on an isolated terminal failure.", null, null);
                // An edge whose only condition is an upstream rule reads how the sources finished, not what they
                // produced, so a source that failed or was skipped still counts for it.
                if (edge.Upstream is not null && edge.When is null && edge.Predicate is null)
                {
                    if (EdgeRouting.IsFollowed(context, edge, null))
                    {
                        evaluatedEdges.Add($"{edge.From}→{edge.To}: {edge.DescribeCondition()} (ACTIVE)");
                        Emit(context, new Abstractions.Events.EdgeTraversedEvent
                        {
                            FromNodeId = edge.From,
                            ToNodeId = edge.To,
                            HasCondition = true,
                            ConditionDescription = edge.DescribeCondition(),
                            GraphContext = CreateGraphExecutionContext(context)
                        });
                        return (false, string.Join("; ", evaluatedEdges), null, null);
                    }
                    evaluatedEdges.Add($"{edge.From}→{edge.To}: {edge.DescribeCondition()} (not met)");
                    failedEdgeSources.Add(edge.From);
                    continue;
                }
                evaluatedEdges.Add($"{edge.From}→{edge.To}: no outputs");
                failedEdgeSources.Add(edge.From);
                context.EmitDebug("EvaluateSkipConditions", $"Edge {edge.From}→{edge.To}: channel {channelName} NOT found", nodeId: node.Id);
                continue;
            }

            var outputs = context.Channels[channelName].Get<Dictionary<string, object>>();
            context.EmitDebug("EvaluateSkipConditions",
                $"Edge {edge.From}→{edge.To}: outputs={outputs?.Count ?? -1} keys=[{(outputs != null ? string.Join(",", outputs.Keys) : "null")}]",
                nodeId: node.Id);

            // Unconditional edge (no condition) = active path exists, unless it is a case or its limit is used up
            if (IsUnconditional(edge))
            {
                var predicateMet = EdgeRouting.IsFollowed(context, edge, outputs);
                if (!predicateMet)
                {
                    evaluatedEdges.Add($"{edge.From}→{edge.To}: not followed");
                    failedEdgeSources.Add(edge.From);
                    continue;
                }

                evaluatedEdges.Add($"{edge.From}→{edge.To}: unconditional (ACTIVE)");

                // Emit edge traversed event
                Emit(context, new Abstractions.Events.EdgeTraversedEvent
                {
                    FromNodeId = edge.From,
                    ToNodeId = edge.To,
                    HasCondition = false,
                    GraphContext = CreateGraphExecutionContext(context)
                });

                return (false, string.Join("; ", evaluatedEdges), null, null);
            }

            // Default edge = followed only when no other edge of its group is
            if (edge.IsDefault)
            {
                var followed = EdgeRouting.IsFollowed(context, edge, outputs);
                if (!followed)
                {
                    evaluatedEdges.Add($"{edge.From}→{edge.To}: default edge (not followed)");
                    failedEdgeSources.Add(edge.From);
                    continue;
                }

                evaluatedEdges.Add($"{edge.From}→{edge.To}: default edge (ACTIVE)");

                // Emit edge traversed event
                Emit(context, new Abstractions.Events.EdgeTraversedEvent
                {
                    FromNodeId = edge.From,
                    ToNodeId = edge.To,
                    HasCondition = true,
                    ConditionDescription = "default",
                    GraphContext = CreateGraphExecutionContext(context)
                });

                return (false, string.Join("; ", evaluatedEdges), null, null);
            }

            // Evaluate the condition (use new overload that supports upstream conditions)
            var conditionMet = EdgeRouting.IsFollowed(context, edge, outputs);
            var conditionDesc = edge.DescribeCondition()!;

            // Emit condition evaluation diagnostic
            context.EmitDebug("EvaluateSkipConditions",
                $"Condition {conditionDesc}: result={conditionMet}",
                nodeId: node.Id);

            if (conditionMet)
            {
                evaluatedEdges.Add($"{edge.From}→{edge.To}: {conditionDesc} (ACTIVE)");

                // Emit edge traversed event
                Emit(context, new Abstractions.Events.EdgeTraversedEvent
                {
                    FromNodeId = edge.From,
                    ToNodeId = edge.To,
                    HasCondition = true,
                    ConditionDescription = conditionDesc,
                    GraphContext = CreateGraphExecutionContext(context)
                });

                return (false, string.Join("; ", evaluatedEdges), null, null);
            }
            else
            {
                evaluatedEdges.Add($"{edge.From}→{edge.To}: {conditionDesc} (not met)");
                failedEdgeSources.Add(edge.From);

                // Emit edge condition failed event
                Emit(context, new Abstractions.Events.EdgeConditionFailedEvent
                {
                    FromNodeId = edge.From,
                    ToNodeId = edge.To,
                    ConditionDescription = conditionDesc,
                    GraphContext = CreateGraphExecutionContext(context)
                });
            }
        }

        // If no source nodes have completed yet, don't skip - wait for topology
        if (!hasAnyCompletedSource)
        {
            return (false, "No completed source nodes yet", null, null);
        }

        // No active paths found from any completed source → skip this node; HandleSkipped reports it.
        return (true, string.Join("; ", evaluatedEdges), failedEdgeSources.Distinct().ToList(), null);
    }

    /// <summary>
    /// Execute a sub-graph node by recursively running the nested graph.
    /// </summary>
    private async Task ExecuteSubGraphAsync(TContext context, Node node, CancellationToken cancellationToken)
    {
        // A graph named by reference is found in the graph registry (checked when the run started).
        var subGraph = node.SubGraph
            ?? (node.SubGraphRef is { } reference ? ResolveGraphRef(node, reference) : null)
            ?? throw new InvalidOperationException($"SubGraph node '{node.Id}' has no SubGraph definition");

        context.Log("Orchestrator", $"Entering sub-graph: {subGraph.Name}", LogLevel.Information, nodeId: node.Id);

        // Prepare inputs for sub-graph
        var inputs = PrepareInputs(context, node);

        // Create isolated context for sub-graph execution, preserving TContext type
        var subGraphContext = (TContext)context.CreateIsolatedCopy();

        // For GraphContext, create new instance with replaced graph while preserving TContext type
        // This works because CreateIsolatedCopy() returns the same type as the source
        {
            var baseContext = subGraphContext;
            // Create a new GraphContext-based instance with the sub-graph
            // If TContext is a derived type, this will preserve the derived type through CreateIsolatedCopy
            // The inner graph has channels of its own: a node in it may share its id with one outside.
            var subGraphContextWithGraph = new Context.GraphContext(
                executionId: context.ExecutionId + $":{node.Id}",
                graph: subGraph,
                services: context.Services,
                managed: baseContext.Managed
            )
            {
                EventCoordinator = context.EventCoordinator
            };

            CopyGraphInputs(context, subGraphContextWithGraph);

            // Pass inputs to sub-graph via channels
            foreach (var input in inputs.GetAll())
            {
                subGraphContextWithGraph.Channels[$"input:{input.Key}"].Set(input.Value);
            }

            // If TContext is exactly GraphContext, use it directly
            // If TContext is a derived type, we need to preserve custom properties
            // For now, we execute with GraphContext - derived types should override ExecuteSubGraphAsync if needed
            await RunInnerGraphAsync(context, subGraphContextWithGraph, string.Empty, cancellationToken);

            // Collect outputs from sub-graph
            var outputs = new Dictionary<string, object>();
            foreach (var chName in subGraphContextWithGraph.Channels.ChannelNames)
            {
                if (chName.StartsWith("output:"))
                {
                    var outputKey = chName.Substring("output:".Length);
                    var value = subGraphContextWithGraph.Channels[chName].Get<object>();
                    if (value != null)
                    {
                        outputs[outputKey] = value;
                    }
                }
            }

            if (outputs.Count == 0)
                outputs = ResultOf(subGraph, subGraphContextWithGraph);

            // Store sub-graph outputs in parent context
            var outputChannelName = NodeOutputChannelName(node.Id);
            context.Channels[outputChannelName].Set(outputs);

            // Create and store Success result (for upstream condition evaluation)
            var duration = DateTimeOffset.UtcNow - (context.Tags.TryGetValue($"node_start_time:{node.Id}", out var startTimes) && startTimes.Count > 0
                ? DateTimeOffset.Parse(startTimes.First())
                : DateTimeOffset.UtcNow);
            var successResult = NodeExecutionResult.Success.Single(
                output: outputs,
                duration: duration > TimeSpan.Zero ? duration : TimeSpan.FromMilliseconds(1),
                metadata: new NodeExecutionMetadata()
            );
            context.Channels[$"node_result:{node.Id}"].Set(successResult);

            // Update state to Succeeded
            context.AddTag($"node_state:{node.Id}", Abstractions.Execution.NodeState.Succeeded.ToString());

            // Mark node as complete
            context.MarkNodeComplete(node.Id);

            context.Log("Orchestrator", $"Exiting sub-graph: {subGraph.Name} with {outputs.Count} outputs",
                LogLevel.Information, nodeId: node.Id);
        }
    }

    /// <summary>
    /// Execute a partitioned node by converting partitions to Map items.
    /// Delegates to existing ExecuteMapAsync infrastructure (Phase 2: Data Orchestration Primitives).
    /// </summary>
    private async Task ExecutePartitionedNodeAsync(TContext context, Node node, CancellationToken cancellationToken)
    {
        if (node.Partitions == null)
        {
            // Not partitioned -> normal execution
            await ExecuteNodeAsync(context, node, cancellationToken);
            return;
        }

        // Materializing a partition: the node runs the partitions the plan gives it. Keys a dependency mapping gave
        // are limited to the node's own partitions.
        if (context is Context.GraphContext { PartitionPlan: { } plan } && plan.TryGetValue(node.Id, out var planned))
        {
            var keys = planned.Keys;
            if (planned.Mapped)
            {
                var own = (await ResolvePartitionsAsync(node, cancellationToken)).Keys.ToHashSet();
                keys = [.. keys.Where(own.Contains)];
            }
            context.Log("Orchestrator",
                $"Node {node.Id} runs {keys.Count} partition(s) for the partition being materialized: {string.Join(", ", keys)}",
                LogLevel.Debug, nodeId: node.Id);
            if (keys.Count == 1)
            {
                var previous = context.CurrentPartition;
                ((Context.GraphContext)(object)context).SetCurrentPartition(keys[0]);
                try
                {
                    await ExecuteNodeAsync(context, node with { Partitions = null }, cancellationToken);
                }
                finally
                {
                    ((Context.GraphContext)(object)context).SetCurrentPartition(previous);
                }
                context.MarkNodeComplete(node.Id);
                return;
            }
            await ExecutePartitionsAsync(context, node, keys, cancellationToken);
            return;
        }

        // If context already has CurrentPartition set (e.g., from MaterializeAsync),
        // execute only for that partition instead of all partitions
        if (context.CurrentPartition != null)
        {
            context.Log("Orchestrator",
                $"Node {node.Id} executing for single partition {context.CurrentPartition.Dimensions.FirstOrDefault()} (MaterializeAsync mode)",
                LogLevel.Debug, nodeId: node.Id);

            // Execute the node as a regular handler node (remove Partitions to avoid recursion)
            // The CurrentPartition is already set in context for artifact registration
            var singlePartitionNode = node with { Partitions = null };
            await ExecuteNodeAsync(context, singlePartitionNode, cancellationToken);

            // Mark original node as complete
            context.MarkNodeComplete(node.Id);
            return;
        }

        // 1. Resolve partition snapshot (with caching)
        var snapshot = await ResolvePartitionsAsync(node, cancellationToken);

        if (snapshot.KeyCount == 0)
        {
            context.Log("Orchestrator",
                $"Node {node.Id} has no partitions to process (empty partition definition)",
                LogLevel.Warning, nodeId: node.Id);
            return;
        }

        context.Log("Orchestrator",
            $"Node {node.Id} will execute for {snapshot.KeyCount} partitions (snapshot: {snapshot.SnapshotHash[..8]}...)",
            LogLevel.Information, nodeId: node.Id);

        await ExecutePartitionsAsync(context, node, snapshot.Keys.ToList(), cancellationToken);
    }

    // Runs a partitioned node once per partition, as a map over the partitions.
    private async Task ExecutePartitionsAsync(TContext context, Node node, IReadOnlyList<PartitionKey> partitionKeys, CancellationToken cancellationToken)
    {
        if (partitionKeys.Count == 0)
        {
            context.Log("Orchestrator", $"Node {node.Id} has no partitions to run", LogLevel.Warning, nodeId: node.Id);
            context.MarkNodeComplete(node.Id);
            return;
        }

        // 2. Convert to Map-compatible items (with partition marker interface)
        var mapItems = partitionKeys
            .Select((pk, idx) => new PartitionMapItem(idx, pk) as IPartitionMapItem)
            .ToList();

        // 3. Create synthetic Map node wrapping the partitioned node
        var mapNode = new Node
        {
            Id = $"{node.Id}:__partition_map",
            Name = $"{node.Name} (Partitioned)",
            Type = NodeType.Map,
            MapProcessorGraph = CreateSingleNodeGraph(node),
            MaxParallelMapTasks = node.MaxParallelExecutions,
            MapErrorMode = MapErrorMode.FailFast
        };

        // 4. Pre-populate input channel with partition items
        var inputChannelName = $"__partition_input:{node.Id}";
        context.Channels[inputChannelName].Set(mapItems);

        // Temporarily override MapInputChannel
        mapNode = mapNode with { MapInputChannel = inputChannelName };

        // 5. Delegate to EXISTING ExecuteMapAsync (which sets CurrentPartition via IPartitionMapItem detection!)
        await ExecuteMapAsync(context, mapNode, cancellationToken);

        // The partitions' results are the node's output, so the edges that leave it see them.
        var produced = NodeOutputChannelName(mapNode.Id);
        if (context.Channels.Contains(produced) && context.Channels[produced].Get<Dictionary<string, object>>() is { } results)
        {
            context.Channels[NodeOutputChannelName(node.Id)].Set(results);
            context.Channels[$"node_result:{node.Id}"].Set(NodeExecutionResult.Success.Single(
                results, TimeSpan.Zero, new NodeExecutionMetadata()));
        }

        // Mark original node as complete (synthetic map node completion doesn't count)
        context.MarkNodeComplete(node.Id);
    }

    private static Dictionary<string, object> ToPartitionInputValue(int index, PartitionKey partitionKey) => new()
    {
        ["index"] = index,
        ["key"] = partitionKey.ToString(),
        ["dimensions"] = partitionKey.Dimensions.ToArray()
    };

    /// <summary>
    /// Resolve partitions for a node with caching.
    /// Uses partition snapshot cache to avoid repeated resolution within the same execution.
    /// </summary>
    private async Task<PartitionSnapshot> ResolvePartitionsAsync(
        Node node,
        CancellationToken cancellationToken)
    {
        if (node.Partitions == null)
        {
            // Non-partitioned node: return default snapshot with single default partition
            return new PartitionSnapshot
            {
                Keys = Array.Empty<PartitionKey>(),
                SnapshotHash = "Default"
            };
        }

        // Use node ID + partition definition type as cache key
        // This ensures different nodes with same partition definition share cache
        var cacheKey = $"{node.Id}:{node.Partitions.GetType().Name}";

        if (_partitionSnapshotCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        // Resolve partitions asynchronously (may involve I/O for dynamic partitions)
        var snapshot = await node.Partitions.ResolveAsync(_serviceProvider, cancellationToken);

        // Cache for this execution
        _partitionSnapshotCache[cacheKey] = snapshot;

        return snapshot;
    }

    /// <summary>
    /// Wrap partitioned node in minimal processor graph.
    /// </summary>
    private Abstractions.Graph.Graph CreateSingleNodeGraph(Node node)
    {
        // Preserve the original node ID so artifacts are registered correctly
        var handlerId = node.Id;

        return new Abstractions.Graph.Graph
        {
            Id = $"{node.Id}:__processor",
            Name = $"{node.Name} Processor",
            Version = "1.0",
            Nodes =
            [
                new Node { Id = "start", Name = "Start", Type = NodeType.Start },
                node with { Partitions = null },  // Keep original ID, clear Partitions to prevent recursion
                new Node { Id = "end", Name = "End", Type = NodeType.End }
            ],
            Edges =
            [
                new Edge { From = "start", To = handlerId },
                new Edge { From = handlerId, To = "end" }
            ],
            EntryNodeId = "start",
            ExitNodeId = "end"
        };
    }

    /// <summary>
    /// Execute a map node by iterating over input collection and running processor graph for each item.
    /// </summary>
    public const string MapResultsKey = "results";

    // A node that runs a graph of its own reports its end like any node that started.
    private static void EmitInnerGraphNodeCompleted(TContext context, Node node)
    {
        var channel = $"node_result:{node.Id}";
        var result = context.Channels.Contains(channel) && context.Channels[channel].Get<NodeExecutionResult>() is { } stored
            ? stored
            : NodeExecutionResult.Success.Single(new Dictionary<string, object>(), TimeSpan.Zero, new NodeExecutionMetadata());
        Emit(context, new Abstractions.Events.NodeExecutionCompletedEvent
        {
            NodeId = node.Id,
            HandlerName = node.Type.ToString(),
            Progress = (float)context.CompletedNodes.Count / context.Graph.Nodes.Count(n => !n.RecoveryOnly),
            Duration = (result as NodeExecutionResult.Success)?.Duration ?? TimeSpan.Zero,
            Result = result,
            GraphContext = CreateGraphExecutionContext(context)
        });
    }

    // Runs a sub-graph or map item inside the node that contains it, journaled under the node's path.
    private async Task RunInnerGraphAsync(
        TContext outer,
        Context.GraphContext inner,
        string pathSuffix,
        CancellationToken cancellationToken)
    {
        var orchestrator = new GraphOrchestrator<Context.GraphContext>(
            _serviceProvider,
            _cacheStore,
            _fingerprintCalculator,
            _journalStore,
            _affectedNodeDetector,
            _snapshotStore,
            _artifactRegistry,
            _graphRegistry,
            _handlerRegistry,
            _journalOptions,
            _readySetExecutor);
        var container = NodeRunOf(outer) ?? throw new InvalidOperationException(
            $"Graph '{inner.Graph.Id}' can only run inside a node of an execution.");
        await orchestrator.RunNestedAsync(inner, container, container.Path + pathSuffix, cancellationToken);
    }

    // An inner graph runs on behalf of the outer one, so the run's inputs are its inputs too.
    private static void CopyGraphInputs(TContext from, Context.GraphContext to)
    {
        // Inputs, and what expressions read of the execution: its journaled start and its recorder.
        foreach (var name in from.Channels.ChannelNames.Where(name =>
                     name.StartsWith("input:", StringComparison.Ordinal) ||
                     name.StartsWith(Expressions.ExpressionScope.ChannelPrefix, StringComparison.Ordinal)).ToList())
        {
            if (from.Channels[name].Get<object>() is { } value)
                to.Channels[name].Set(value);
        }
    }

    // A map's results are its outputs like any node's, so edges and the nodes after it can read them. A map that names
    // its own output channel writes the plain list there.
    private static void StoreMapResults(TContext context, Node node, List<object?> results)
    {
        if (node.MapOutputChannel is { } channel)
        {
            context.Channels[channel].Set(results);
        }
        else
        {
            var outputs = new Dictionary<string, object> { [MapResultsKey] = results };
            context.Channels[NodeOutputChannelName(node.Id)].Set(outputs);
            context.Channels[$"node_result:{node.Id}"].Set(NodeExecutionResult.Success.Single(
                outputs, TimeSpan.Zero, new NodeExecutionMetadata()));
        }

        context.MarkNodeComplete(node.Id);
    }

    // What an inner graph produced: the outputs of its output node, or, when it has several, each one's under its id.
    // Without named output nodes, the nodes that lead to the end are the output.
    private static Dictionary<string, object> ResultOf(Abstractions.Graph.Graph graph, Context.GraphContext context)
    {
        var ids = graph.OutputNodes is { Count: > 0 } named
            ? named
            : graph.Edges.Where(edge => edge.To == graph.ExitNodeId).Select(edge => edge.From).Distinct().ToList();
        var produced = new List<(string Id, Dictionary<string, object> Values)>();
        foreach (var id in ids)
        {
            var channel = $"node_result:{id}";
            if (context.Channels.Contains(channel) &&
                context.Channels[channel].Get<NodeExecutionResult>() is NodeExecutionResult.Success success &&
                success.PortOutputs.TryGetValue(0, out var values))
            {
                produced.Add((id, values));
            }
        }

        return produced.Count switch
        {
            0 => new Dictionary<string, object>(),
            1 => new Dictionary<string, object>(produced[0].Values),
            _ => produced.ToDictionary(item => item.Id, item => (object)item.Values)
        };
    }

    private static object PlainItem(System.Text.Json.JsonElement item) => item.ValueKind switch
    {
        System.Text.Json.JsonValueKind.String => item.GetString()!,
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Number => item.TryGetInt64(out var whole) ? whole : item.GetDouble(),
        _ => item.Clone()
    };

    private async Task ExecuteMapAsync(TContext context, Node node, CancellationToken cancellationToken)
    {
        // VALIDATION
        ValidateMapNode(node);

        context.Log("Orchestrator", $"Entering map: {node.Name}", LogLevel.Information, nodeId: node.Id);

        var inputChannelName = node.MapInputChannel;
        object? over = null;
        if (node.MapItems is { } written)
        {
            over = written;
            inputChannelName = nameof(Node.MapItems);
        }
        else if (!string.IsNullOrWhiteSpace(node.MapOver))
        {
            var before = context.Graph.GetIncomingEdges(node.Id)
                .Select(e => NodeOutputChannelName(e.From, e.FromPort ?? 0))
                .Where(context.Channels.Contains)
                .Select(name => context.Channels[name].Get<Dictionary<string, object>>())
                .FirstOrDefault(values => values is not null);
            if (!ExpressionValues.TryRead(node.MapOver, before, context, out over) || over is null)
                throw new InvalidOperationException($"Map node '{node.Id}' found nothing at '{node.MapOver}'.");
            inputChannelName = node.MapOver;
        }
        else if (string.IsNullOrEmpty(inputChannelName))
        {
            // Default: read from previous node's output
            var incomingEdges = context.Graph.Edges.Where(e => e.To == node.Id).ToList();
            if (incomingEdges.Count > 0)
            {
                inputChannelName = NodeOutputChannelName(incomingEdges[0].From, incomingEdges[0].FromPort ?? 0);
            }
            else
            {
                throw new InvalidOperationException($"Map node '{node.Id}' has no MapInputChannel and no incoming edges");
            }
        }

        // Read input items
        var inputData = over ?? context.Channels[inputChannelName!].Get<object>();
        if (inputData == null)
        {
            throw new InvalidOperationException($"Map node '{node.Id}' input channel '{inputChannelName}' is null");
        }

        // If the input is a Dictionary (handler output format), extract the "output" key
        object? actualInputData = inputData;
        if (over is null && inputData is Dictionary<string, object> handlerOutput)
        {
            if (handlerOutput.TryGetValue("output", out var outputValue))
            {
                actualInputData = outputValue;
            }
            else if (handlerOutput.Count == 1)
            {
                // If there's only one key, use its value
                actualInputData = handlerOutput.Values.First();
            }
            else
            {
                throw new InvalidOperationException($"Map node '{node.Id}' input channel '{inputChannelName}' contains a dictionary but no 'output' key. Available keys: {string.Join(", ", handlerOutput.Keys)}");
            }
        }

        if (actualInputData is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } array)
            actualInputData = array.EnumerateArray().Select(PlainItem).ToList();

        // A string is a sequence of characters, which is never what a map was meant to run over.
        if (actualInputData is string or not System.Collections.IEnumerable)
        {
            throw new InvalidOperationException($"Map node '{node.Id}' input channel '{inputChannelName}' must be IEnumerable, got {actualInputData?.GetType().FullName ?? "null"}");
        }

        var itemList = ((System.Collections.IEnumerable)actualInputData!).Cast<object>().ToList();

        // Handle empty input
        if (itemList.Count == 0)
        {
            context.Log("Orchestrator", $"Map node '{node.Id}' has empty input, returning empty results", LogLevel.Information, nodeId: node.Id);
            StoreMapResults(context, node, []);
            return;
        }

        // Note: Optional type validation removed for Native AOT compatibility
        // Type.GetType() requires runtime reflection which is not AOT-compatible
        // Type safety is enforced at handler level instead

        // Without a limit every item runs at once: map items mostly wait on something else.
        var maxConcurrency = node.MaxParallelMapTasks is { } limit && limit > 0 ? limit : itemList.Count;

        context.Log("Orchestrator",
            $"Map node '{node.Id}' processing {itemList.Count} items with concurrency={maxConcurrency}",
            LogLevel.Information, nodeId: node.Id);

        // Error mode
        var errorMode = node.MapErrorMode ?? Abstractions.Graph.MapErrorMode.FailFast;

        // Initialize item states for polling support
        var itemStates = new System.Collections.Concurrent.ConcurrentDictionary<int, MapItemState>();
        var startTime = DateTimeOffset.UtcNow;

        for (int i = 0; i < itemList.Count; i++)
        {
            itemStates[i] = new MapItemState
            {
                Status = MapItemStatus.Pending,
                StartTime = DateTimeOffset.UtcNow
            };
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? firstException = null; // Track first exception for FailFast mode

        try
        {
            // OUTER POLLING LOOP: Continue until all items reach terminal state
            while (itemStates.Values.Any(s => !s.IsTerminal()))
            {
                cts.Token.ThrowIfCancellationRequested();

                // Get items ready to execute (pending or ready to retry)
                var itemsToExecute = itemStates
                    .Where(kvp => ShouldExecuteMapItem(kvp.Value))
                    .Select(kvp => kvp.Key)
                    .ToList();

                if (itemsToExecute.Count == 0)
                {
                    // No items ready - calculate next wake-up time (intelligent delay)
                    var nextRetryTime = GetEarliestRetryTime(itemStates);
                    var delay = nextRetryTime - DateTimeOffset.UtcNow;

                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cts.Token);
                    }
                    else
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100), cts.Token); // Avoid tight loop
                    }
                    continue;
                }

                // Execute ready items in parallel (with dynamic parallelism)
                var effectiveParallelism = Math.Min(itemsToExecute.Count, maxConcurrency);

                await Parallel.ForEachAsync(itemsToExecute,
                    new ParallelOptions { MaxDegreeOfParallelism = effectiveParallelism, CancellationToken = cts.Token },
                    async (index, ct) =>
                    {
                        var item = itemList[index];
                        var itemState = itemStates[index];

                        // Update state to Running
                        context.AddTag($"node_state:map:{node.Id}[{index}]", NodeState.Running.ToString());
                        itemState.LastAttempt = DateTimeOffset.UtcNow;

                        try
                        {
                            {
                                var baseContext = context;
                                // Select processor graph based on item
                                Abstractions.Graph.Graph processorGraph = SelectProcessorGraph(node, item, context);

                                // Create context with processor graph
                                var mapContextWithGraph = new Context.GraphContext(
                                    executionId: context.ExecutionId + $":{node.Id}[{index}]",
                                    graph: processorGraph,
                                    services: context.Services,
                                    managed: baseContext.Managed
                                )
                                {
                                    EventCoordinator = context.EventCoordinator
                                };

                                CopyGraphInputs(context, mapContextWithGraph);
                                if (item is IPartitionMapItem)
                                    mapContextWithGraph.PartitionOf = (context as Context.GraphContext)?.PartitionOf ?? context.Graph;

                                // Write item to input channel. Partition map items carry runtime-only
                                // context; expose an AOT-safe value for hashing and handler inputs.
                                var inputItem = item is IPartitionMapItem partitionInput
                                    ? ToPartitionInputValue(index, partitionInput.PartitionKey)
                                    : item;
                                mapContextWithGraph.Channels["input:item"].Set(inputItem);
                                mapContextWithGraph.Channels["input:index"].Set(index);

                                if (item is IPartitionMapItem partitionItem)
                                {
                                    mapContextWithGraph.SetCurrentPartition(partitionItem.PartitionKey);
                                }

                                // Execute processor graph: its nodes are journaled under the item's path.
                                await RunInnerGraphAsync(
                                    context, mapContextWithGraph, $"/{index}", ct);

                                // Check if any nodes failed in the processor graph
                                // A graph with failures will have at least one handler node with a Failure result
                                var hasFailures = false;
                                NodeExecutionResult.Failure? failureResult = null;

                                // Check if the processor graph execution was successful
                                // We consider it successful if the graph completed without errors
                                // The nested orchestrator handles polling internally, so when ExecuteAsync completes,
                                // all polling has resolved and we have final results

                                // Check graph completion status
                                if (!mapContextWithGraph.IsComplete)
                                {
                                    // Graph didn't complete - this is an error
                                    hasFailures = true;
                                    failureResult = new NodeExecutionResult.Failure(
                                        Exception: new InvalidOperationException($"Processor graph for item {index} did not complete"),
                                        Severity: ErrorSeverity.Fatal,
                                        IsTransient: false,
                                        Duration: DateTimeOffset.UtcNow - itemState.StartTime
                                    );
                                }
                                else
                                {
                                    // Graph completed - check if any handler nodes failed
                                    var handlerNodes = processorGraph.Nodes.Where(n => n.Type == Abstractions.Graph.NodeType.Handler).ToList();

                                    foreach (var graphNode in handlerNodes)
                                    {
                                        var resultChannelName = $"node_result:{graphNode.Id}";

                                        // Try to get the result
                                        try
                                        {
                                            if (mapContextWithGraph.Channels.Contains(resultChannelName))
                                            {
                                                var result = mapContextWithGraph.Channels[resultChannelName].Get<NodeExecutionResult>();

                                                // If we find a Failure, the graph failed
                                                if (result is NodeExecutionResult.Failure failure)
                                                {
                                                    hasFailures = true;
                                                    failureResult = failure;
                                                    break;
                                                }
                                            }
                                        }
                                        catch
                                        {
                                            // Channel doesn't exist or can't be read - skip this node
                                            continue;
                                        }
                                    }
                                }

                                if (hasFailures && failureResult != null)
                                {
                                    // Graph completed but with failures - mark item as failed
                                    itemState.Status = MapItemStatus.Failed;
                                    itemState.Result = failureResult;
                                    context.AddTag($"node_state:map:{node.Id}[{index}]", NodeState.Failed.ToString());

                                    context.Log("Orchestrator", $"Map node '{node.Id}' item {index + 1}/{itemList.Count} failed: {failureResult.Exception.Message}",
                                        LogLevel.Warning, nodeId: node.Id);
                                }
                                else
                                {
                                    // Graph succeeded - read final result
                                    // Priority: 1) output: channels (explicit output), 2) node_output: from last handler
                                    object? result = null;

                                    // An explicit output channel first, then what the graph's output nodes produced.
                                    if (mapContextWithGraph.Channels.ChannelNames.Any(c => c.StartsWith("output:")))
                                    {
                                        var outputChannel = mapContextWithGraph.Channels.ChannelNames.First(c => c.StartsWith("output:"));
                                        result = mapContextWithGraph.Channels[outputChannel].Get<object>();
                                    }
                                    else if (ResultOf(processorGraph, mapContextWithGraph) is { Count: > 0 } produced)
                                    {
                                        result = produced;
                                    }

                                    // Store result as Success
                                    itemState.Status = MapItemStatus.Succeeded;
                                    var outputs = new Dictionary<string, object>();
                                    if (result != null)
                                    {
                                        outputs["output"] = result;
                                    }
                                    itemState.Result = NodeExecutionResult.Success.Single(
                                        output: outputs,
                                        duration: DateTimeOffset.UtcNow - itemState.StartTime,
                                        metadata: new NodeExecutionMetadata()
                                    );
                                    context.AddTag($"node_state:map:{node.Id}[{index}]", NodeState.Succeeded.ToString());

                                    context.Log("Orchestrator", $"Map node '{node.Id}' completed item {index + 1}/{itemList.Count}",
                                        LogLevel.Debug, nodeId: node.Id);
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not GraphSuspendedException and not OperationCanceledException and
                                                   not Abstractions.Journal.GraphJournalAppendException and
                                                   not Abstractions.Journal.GraphExecutionClaimLostException)
                        {
                            // Item execution failed
                            itemState.Status = MapItemStatus.Failed;
                            itemState.Result = new NodeExecutionResult.Failure(
                                Exception: ex,
                                Severity: ErrorSeverity.Fatal,
                                IsTransient: false,
                                Duration: DateTimeOffset.UtcNow - itemState.StartTime
                            );
                            context.AddTag($"node_state:map:{node.Id}[{index}]", NodeState.Failed.ToString());

                            context.Log("Orchestrator",
                                $"Map node '{node.Id}' failed processing item {index}. Mode: {errorMode}. Error: {ex.Message}",
                                LogLevel.Error, nodeId: node.Id, exception: ex);

                            // In FailFast mode, capture first exception and cancel remaining tasks
                            if (errorMode == Abstractions.Graph.MapErrorMode.FailFast)
                            {
                                // Capture first exception atomically
                                System.Threading.Interlocked.CompareExchange(ref firstException, ex, null);
                                cts.Cancel();
                            }
                        }
                    });
            }
        }
        catch (OperationCanceledException) when (firstException != null)
        {
            // In FailFast mode, if we cancelled due to an exception, rethrow the original exception
            // instead of the TaskCanceledException
            throw firstException;
        }
        finally
        {
            cts.Dispose();
        }

        var duration = DateTimeOffset.UtcNow - startTime;

        // All items resolved - aggregate results based on error mode
        var finalResults = new List<object?>();
        var successCount = 0;
        var failureCount = 0;

        for (int i = 0; i < itemList.Count; i++)
        {
            var itemState = itemStates[i];

            if (itemState.Status == MapItemStatus.Succeeded)
            {
                // Extract result from Success output (port 0)
                if (itemState.Result is NodeExecutionResult.Success success &&
                    success.PortOutputs.TryGetValue(0, out var port0Outputs) &&
                    port0Outputs.TryGetValue("output", out var output))
                {
                    finalResults.Add(output);
                    successCount++;
                }
                else
                {
                    finalResults.Add(null);
                    successCount++;
                }
            }
            else if (itemState.Status == MapItemStatus.Failed)
            {
                failureCount++;

                switch (errorMode)
                {
                    case Abstractions.Graph.MapErrorMode.ContinueWithNulls:
                        finalResults.Add(null);
                        break;

                    case Abstractions.Graph.MapErrorMode.ContinueOmitFailures:
                        // Skip failed item
                        break;

                    case Abstractions.Graph.MapErrorMode.FailFast:
                        // Throw first failure
                        if (itemState.Result is NodeExecutionResult.Failure failure)
                        {
                            throw failure.Exception;
                        }
                        break;
                }
            }
        }

        StoreMapResults(context, node, finalResults);

        // Log statistics
        context.Log("Orchestrator",
            $"Map node '{node.Id}' processed {itemList.Count} items: {successCount} succeeded, {failureCount} failed, " +
            $"{duration.TotalMilliseconds}ms (avg: {duration.TotalMilliseconds / (double)itemList.Count:F2}ms/item, concurrency: {maxConcurrency})",
            LogLevel.Information, nodeId: node.Id);

        context.Log("Orchestrator", $"Exiting map: {node.Name} with {finalResults.Count} results",
            LogLevel.Information, nodeId: node.Id);
    }

    /// <summary>
    /// Check if map item should execute (pending or ready to retry).
    /// </summary>
    private bool ShouldExecuteMapItem(MapItemState itemState)
    {
        if (itemState.Status == MapItemStatus.Pending)
            return true;

        if (itemState.Status == MapItemStatus.Polling)
        {
            var elapsed = DateTimeOffset.UtcNow - itemState.LastAttempt;
            return elapsed >= itemState.RetryAfter;
        }

        return false;
    }

    /// <summary>
    /// Get earliest retry time across all polling items (intelligent delay).
    /// </summary>
    private DateTimeOffset GetEarliestRetryTime(System.Collections.Concurrent.ConcurrentDictionary<int, MapItemState> itemStates)
    {
        var pollingItems = itemStates.Values
            .Where(s => s.Status == MapItemStatus.Polling)
            .ToList();

        if (pollingItems.Count == 0)
            return DateTimeOffset.UtcNow;

        return pollingItems.Min(s => s.LastAttempt + s.RetryAfter);
    }

    /// <summary>
    /// Get fingerprints from all upstream nodes (for hierarchical hashing).
    /// </summary>
    private Dictionary<string, string> GetUpstreamFingerprints(TContext context, Node node)
    {
        var upstreamHashes = new Dictionary<string, string>();

        foreach (var edge in context.Graph.GetIncomingEdges(node.Id))
        {
            if (context.InternalCurrentFingerprints.TryGetValue(edge.From, out var upstreamHash))
            {
                upstreamHashes[edge.From] = upstreamHash;
            }
        }

        return upstreamHashes;
    }

    /// <summary>
    /// Get input artifact versions for lineage tracking (Phase 1: Data Orchestration Primitives).
    /// Collects artifact versions from upstream nodes that declare ProducesArtifact.
    /// Used to build lineage: what artifacts were inputs to produce this artifact?
    /// </summary>
    private Dictionary<ArtifactKey, string> GetInputArtifactVersions(TContext context, Node node)
    {
        var inputVersions = new Dictionary<ArtifactKey, string>();

        if (_artifactIndex == null)
            return inputVersions;

        // One partition of a partitioned node runs in a graph of its own; its inputs are those of the graph it is in.
        var graph = (context as Context.GraphContext)?.PartitionOf ?? context.Graph;

        // Strategy 1: Collect from explicit RequiresArtifacts declarations
        if (node.RequiresArtifacts != null)
        {
            foreach (var requiredArtifact in node.RequiresArtifacts)
            {
                // Find which node produced this artifact
                var producers = _artifactIndex.GetProducers(requiredArtifact);
                foreach (var producerNodeId in producers)
                {
                    if (AddPartitionedInputs(context, node, graph.GetNode(producerNodeId), requiredArtifact, inputVersions))
                        break;
                    // Get the version (fingerprint) for this producer
                    if (context.InternalCurrentFingerprints.TryGetValue(producerNodeId, out var version))
                    {
                        inputVersions[requiredArtifact] = version;
                        break; // Take first producer (Phase 1: single producer only)
                    }
                }
            }
        }

        // Strategy 2: Collect from upstream nodes with ProducesArtifact
        foreach (var edge in graph.GetIncomingEdges(node.Id))
        {
            var upstreamNode = graph.Nodes.FirstOrDefault(n => n.Id == edge.From);
            if (upstreamNode?.ProducesArtifact != null)
            {
                if (AddPartitionedInputs(context, node, upstreamNode, upstreamNode.ProducesArtifact, inputVersions))
                    continue;
                if (context.InternalCurrentFingerprints.TryGetValue(edge.From, out var version))
                {
                    // Only add if not already present (RequiresArtifacts takes precedence)
                    if (!inputVersions.ContainsKey(upstreamNode.ProducesArtifact))
                    {
                        inputVersions[upstreamNode.ProducesArtifact] = version;
                    }
                }
            }
        }

        return inputVersions;
    }

    /// <summary>
    /// For a node running one partition whose input comes from a partitioned producer: the producer's partitions it
    /// depends on (its <see cref="Node.PartitionDependencies"/> mapping of the partition, else the same partition),
    /// each with the version registered for it. False when the producer is not partitioned or nothing is running a
    /// partition.
    /// </summary>
    private bool AddPartitionedInputs(TContext context, Node node, Node? producer, ArtifactKey artifact, Dictionary<ArtifactKey, string> inputVersions)
    {
        if (producer?.Partitions is null || context.CurrentPartition is not { } partition || _artifactRegistry is null)
            return false;
        var inputs = node.PartitionDependencies?.MapInputPartitions(partition) ?? [partition];
        foreach (var input in inputs)
        {
            var key = new ArtifactKey { Path = artifact.Path, Partition = input };
            var version = _artifactRegistry.GetLatestVersionAsync(key, input).GetAwaiter().GetResult();
            if (version is not null && !inputVersions.ContainsKey(key))
                inputVersions[key] = version;
        }
        return true;
    }

    /// <summary>
    /// The partitions each node the materialized node depends on runs for <paramref name="partition"/>: the node
    /// runs that partition; a node it depends on (by edge or required artifact) runs the partitions its dependent's
    /// <see cref="Node.PartitionDependencies"/> maps the dependent's partitions to, else the same partitions.
    /// </summary>
    internal static IReadOnlyDictionary<string, Context.PartitionPlanEntry> PlanPartitions(
        Abstractions.Graph.Graph graph, string target, PartitionKey partition)
    {
        var back = graph.GetBackEdges().Select(edge => (edge.SourceNodeId, edge.TargetNodeId)).ToHashSet();
        var upstream = graph.Edges
            .Where(edge => !back.Contains((edge.From, edge.To)))
            .Select(edge => (edge.From, edge.To))
            .Concat(Abstractions.Artifacts.ArtifactDependencies.Of(graph).Select(dependency => (From: dependency.Producer, To: dependency.Requirer)))
            .GroupBy(edge => edge.To, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.From).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);

        var keys = new Dictionary<string, List<PartitionKey>>(StringComparer.Ordinal) { [target] = [partition] };
        var mapped = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>([target]);
        while (pending.TryDequeue(out var id))
        {
            var node = graph.GetNode(id);
            if (node is null || !upstream.TryGetValue(id, out var sources))
                continue;
            var needed = node.PartitionDependencies is { } mapping
                ? keys[id].SelectMany(mapping.MapInputPartitions).Distinct().ToList()
                : keys[id];
            foreach (var source in sources)
            {
                var known = keys.TryGetValue(source, out var existing) ? existing : keys[source] = [];
                var added = needed.Where(key => !known.Contains(key)).ToList();
                if (node.PartitionDependencies is not null || mapped.Contains(id))
                    mapped.Add(source);
                if (added.Count == 0 && existing is not null)
                    continue;
                known.AddRange(added);
                pending.Enqueue(source);
            }
        }
        return keys.ToDictionary(
            pair => pair.Key,
            pair => new Context.PartitionPlanEntry(pair.Value, mapped.Contains(pair.Key)),
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Clear all ephemeral channels to prevent state leakage across loop iterations.
    /// Ephemeral channels are designed for temporary routing decisions and should be
    /// cleared after each execution step to avoid stale data affecting future iterations.
    /// </summary>
    private static void ClearEphemeralChannels(TContext context)
    {
        foreach (var channelName in context.Channels.ChannelNames.ToList())
        {
            var channel = context.Channels[channelName];
            if (channel is EphemeralChannel ephemeral)
            {
                ephemeral.Clear();
            }
        }
    }

    #endregion

    /// <summary>
    /// Materialize an artifact by executing only the necessary nodes.
    /// Thin wrapper around existing ExecuteAsync() infrastructure.
    /// Requires graph registry to be configured and graph to be registered.
    /// </summary>
    /// <param name="graphId">The ID of the graph to use for materialization (registered in graph registry)</param>
    /// <param name="artifactKey">The artifact to materialize</param>
    /// <param name="partition">Optional partition key</param>
    /// <param name="options">Materialization options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public Task<Artifact<T>> MaterializeAsync<T>(
        string graphId,
        ArtifactKey artifactKey,
        PartitionKey? partition = null,
        MaterializationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_graphRegistry == null)
        {
            throw new InvalidOperationException(
                "Graph registry is not configured. Provide IGraphRegistry in constructor to use graph-ID-based materialization.");
        }

        var graph = _graphRegistry.GetGraph(graphId);
        if (graph == null)
        {
            throw new InvalidOperationException(
                $"Graph with ID '{graphId}' is not registered. Available graphs: {string.Join(", ", _graphRegistry.GetGraphIds())}");
        }

        // Delegate to internal implementation with the resolved graph
        return MaterializeAsync<T>(graph, artifactKey, partition, options, cancellationToken);
    }

    /// <summary>
    /// Materialize an artifact by executing only the necessary nodes.
    /// This is the core implementation that accepts an explicit graph.
    /// </summary>
    internal async Task<Artifact<T>> MaterializeAsync<T>(
        Abstractions.Graph.Graph graph,
        ArtifactKey artifactKey,
        PartitionKey? partition = null,
        MaterializationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_artifactRegistry == null)
            throw new InvalidOperationException("Artifact registry is required for demand-driven execution. Provide IArtifactRegistry in constructor.");

        if (_artifactIndex == null)
            throw new InvalidOperationException("Artifact index is required for demand-driven execution.");

        options ??= new MaterializationOptions();

        // Apply partition to artifact key if provided
        var fullArtifactKey = partition != null
            ? new ArtifactKey { Path = artifactKey.Path, Partition = partition }
            : artifactKey;

        // Build artifact index from graph
        _artifactIndex.BuildIndex(graph);

        // 1. Acquire distributed lock (prevent concurrent materialization)
        await using var lockHandle = options.WaitForLock
            ? await _artifactRegistry.TryAcquireMaterializationLockAsync(
                fullArtifactKey, partition, options.LockTimeout, cancellationToken)
            : await _artifactRegistry.TryAcquireMaterializationLockAsync(
                fullArtifactKey, partition, TimeSpan.Zero, cancellationToken);

        if (lockHandle == null)
            throw new InvalidOperationException(
                $"Failed to acquire lock for artifact {fullArtifactKey}. " +
                $"Another process may be materializing this artifact.");

        // 2. Resolve producing node via artifact index
        var producingNodeIds = _artifactIndex.GetProducers(artifactKey);
        if (producingNodeIds.Count == 0)
            throw new InvalidOperationException(
                $"No node produces artifact {artifactKey}. " +
                $"Ensure the graph contains a node with ProducesArtifact = {artifactKey}.");

        // For now, use first producer (multi-producer resolution will be added later)
        var producingNodeId = producingNodeIds.First();

        // 3. Check if artifact exists with current version
        if (!options.ForceRecompute)
        {
            var latestVersion = await _artifactRegistry.GetLatestVersionAsync(fullArtifactKey, partition, cancellationToken);

            if (latestVersion != null && _fingerprintCalculator != null && _cacheStore != null)
            {
                // Try to load from cache
                var cacheResult = await _cacheStore.GetAsync(latestVersion, cancellationToken);
                if (cacheResult != null)
                {
                    // Found cached artifact
                    var metadata = await _artifactRegistry.GetMetadataAsync(fullArtifactKey, latestVersion, cancellationToken);
                    if (metadata != null)
                    {
                        // Extract value from cache result
                        var value = cacheResult.Outputs.Values.FirstOrDefault();
                        if (value is T typedValue)
                        {
                            return new Artifact<T>
                            {
                                Key = fullArtifactKey,
                                Version = latestVersion,
                                Value = typedValue,
                                CreatedAt = metadata.CreatedAt,
                                InputVersions = metadata.InputVersions,
                                ProducedByNodeId = metadata.ProducedByNodeId,
                                ExecutionId = metadata.ExecutionId
                            };
                        }
                    }
                }
            }
        }

        // 4. Build minimal subgraph using AffectedNodeDetector (if available)
        Abstractions.Graph.Graph minimalGraph;
        HashSet<string>? affectedNodes = null;

        if (_affectedNodeDetector != null && _snapshotStore != null && !options.ForceRecompute)
        {
            // Load previous snapshot to compute affected nodes
            var previousSnapshot = await _snapshotStore.GetLatestSnapshotAsync(graph.Id, cancellationToken);

            // Create empty inputs for now (TODO: Extract from context if needed)
            var currentInputs = new Abstractions.Handlers.HandlerInputs();

            // Compute which nodes are affected (need re-execution)
            affectedNodes = await _affectedNodeDetector.GetAffectedNodesAsync(
                previousSnapshot, graph, currentInputs, _serviceProvider, cancellationToken);

            // Build minimal subgraph containing only affected nodes + the producing node
            if (!affectedNodes.Contains(producingNodeId))
            {
                affectedNodes.Add(producingNodeId);
            }

            minimalGraph = BuildMinimalSubgraph(graph, affectedNodes, producingNodeId);
            // Use a unique ID so ExecuteAcyclicAsync's own incremental detection
            // doesn't find the existing snapshot and fast-exit (we already handled incrementality above).
            minimalGraph = minimalGraph with { Id = $"{graph.Id}-mat-{Guid.NewGuid():N}" };
        }
        else
        {
            // No incremental execution (ForceRecompute or no detector/store).
            // Use a snapshot-exempt copy so ExecuteAcyclicAsync's incremental detection
            // doesn't fire and skip nodes that must be re-executed.
            minimalGraph = graph with { Id = $"{graph.Id}-force-{Guid.NewGuid():N}" };
        }

        // 5. Create context and execute
        var executionId = $"materialize-{fullArtifactKey.Path.Last()}-{Guid.NewGuid():N}";

        // We need to create a GraphContext to execute - use the GraphContext constructor
        var context = new Context.GraphContext(executionId, minimalGraph, _serviceProvider);

        // Set CurrentPartition if a specific partition was requested
        // This ensures partitioned nodes only execute for the requested partition
        if (partition != null)
        {
            context.SetCurrentPartition(partition);
            context.SetPartitionPlan(PlanPartitions(minimalGraph, producingNodeId, partition));
        }

        // Execute the graph
        await ExecuteAsync(context as TContext ?? throw new InvalidOperationException("Failed to cast context"), cancellationToken);

        // 6. Get version from fingerprint (computed during execution)
        var version = _fingerprintCalculator != null
            ? context.InternalCurrentFingerprints.GetValueOrDefault(producingNodeId, Guid.NewGuid().ToString("N"))
            : Guid.NewGuid().ToString("N");

        // 7. Extract artifact value directly from context channels (not cache, to avoid race conditions)
        // The cache write is fire-and-forget, so we retrieve from the execution context instead
        var port0ChannelName = NodeOutputChannelName(producingNodeId);
        T typedArtifactValue;

        if (context.Channels.ChannelNames.Contains(port0ChannelName))
        {
            var channel = context.Channels[port0ChannelName];
            var port0Outputs = channel.Get<Dictionary<string, object>>();
            if (port0Outputs != null && port0Outputs.Count > 0)
            {
                var artifactValue = port0Outputs.Values.FirstOrDefault();
                if (artifactValue is not T value)
                {
                    throw new InvalidOperationException(
                        $"Node {producingNodeId} produced value of type {artifactValue?.GetType().Name ?? "null"}, expected {typeof(T).Name}");
                }
                typedArtifactValue = value;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Node {producingNodeId} did not produce any output.");
            }
        }
        else
        {
            throw new InvalidOperationException(
                $"Node {producingNodeId} did not execute or produce output. Channel {port0ChannelName} not found.");
        }

        // 8. Extract input artifact versions for lineage tracking
        var producingNode = graph.Nodes.FirstOrDefault(n => n.Id == producingNodeId);
        var inputVersions = producingNode != null && context is TContext typedContext
            ? GetInputArtifactVersions(typedContext, producingNode)
            : new Dictionary<ArtifactKey, string>();

        // 9. Register artifact in registry
        var artifactMetadata = new ArtifactMetadata
        {
            CreatedAt = DateTimeOffset.UtcNow,
            InputVersions = inputVersions,
            ProducedByNodeId = producingNodeId,
            ExecutionId = executionId
        };

        await _artifactRegistry.RegisterAsync(fullArtifactKey, version, artifactMetadata, cancellationToken);

        // 10. Save snapshot for future incremental execution (if snapshot store is available)
        if (_snapshotStore != null)
        {
            var snapshot = new Abstractions.Caching.GraphSnapshot
            {
                ExecutionId = executionId,
                Timestamp = DateTimeOffset.UtcNow,
                NodeFingerprints = context.InternalCurrentFingerprints.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                GraphHash = ComputeGraphHash(graph)
            };
            await _snapshotStore.SaveSnapshotAsync(graph.Id, snapshot, cancellationToken);
        }

        return new Artifact<T>
        {
            Key = fullArtifactKey,
            Version = version,
            Value = typedArtifactValue,
            CreatedAt = artifactMetadata.CreatedAt,
            InputVersions = artifactMetadata.InputVersions,
            ProducedByNodeId = producingNodeId,
            ExecutionId = executionId
        };
    }

    /// <summary>
    /// Compute a hash of the graph structure for snapshot validation.
    /// Uses the built-in ComputeStructureHash() method from Graph class.
    /// </summary>
    private string ComputeGraphHash(Abstractions.Graph.Graph graph)
    {
        return graph.Id + graph.Version;
    }

    /// <summary>
    /// Build a minimal subgraph containing only the necessary nodes to materialize a target artifact.
    /// Includes the target node and all its transitive dependencies (backward traversal).
    /// </summary>
    /// <param name="graph">Full graph</param>
    /// <param name="affectedNodes">Set of nodes that need re-execution (from AffectedNodeDetector)</param>
    /// <param name="targetNodeId">Target node that produces the artifact</param>
    /// <returns>Minimal subgraph</returns>
    private Abstractions.Graph.Graph BuildMinimalSubgraph(
        Abstractions.Graph.Graph graph,
        HashSet<string> affectedNodes,
        string targetNodeId)
    {
        // Build dependency graph (reverse edges for backward traversal)
        var dependencies = new Dictionary<string, HashSet<string>>();
        foreach (var edge in graph.Edges)
        {
            if (!dependencies.ContainsKey(edge.To))
            {
                dependencies[edge.To] = new HashSet<string>();
            }
            dependencies[edge.To].Add(edge.From);
        }

        // A node that requires an artifact needs the nodes that produce it.
        foreach (var dependency in Abstractions.Artifacts.ArtifactDependencies.Of(graph))
        {
            if (!dependencies.TryGetValue(dependency.Requirer, out var producers))
                dependencies[dependency.Requirer] = producers = new HashSet<string>();
            producers.Add(dependency.Producer);
        }

        // Backward traversal from target node to collect all necessary nodes
        var necessaryNodes = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(targetNodeId);
        necessaryNodes.Add(targetNodeId);

        // Always include start and end nodes
        necessaryNodes.Add(graph.EntryNodeId);
        necessaryNodes.Add(graph.ExitNodeId);

        while (queue.Count > 0)
        {
            var nodeId = queue.Dequeue();

            // Add all dependencies of this node
            if (dependencies.TryGetValue(nodeId, out var deps))
            {
                foreach (var depNodeId in deps)
                {
                    // Only include if it's affected or if we haven't seen it yet
                    if (necessaryNodes.Add(depNodeId))
                    {
                        queue.Enqueue(depNodeId);
                    }
                }
            }
        }

        // Filter nodes and edges to only include necessary ones
        var filteredNodes = graph.Nodes
            .Where(n => necessaryNodes.Contains(n.Id))
            .ToList();

        var filteredEdges = graph.Edges
            .Where(e => necessaryNodes.Contains(e.From) && necessaryNodes.Contains(e.To))
            .ToList();

        // Create minimal subgraph
        return new Abstractions.Graph.Graph
        {
            Id = $"{graph.Id}-minimal-{targetNodeId}",
            Name = $"{graph.Name} (Minimal for {targetNodeId})",
            Version = graph.Version,
            Nodes = filteredNodes,
            Edges = filteredEdges,
            EntryNodeId = graph.EntryNodeId,
            ExitNodeId = graph.ExitNodeId,
            Metadata = graph.Metadata,
            MaxIterations = graph.MaxIterations,
            IterationOptions = graph.IterationOptions,
            ExecutionTimeout = graph.ExecutionTimeout,
            CloningPolicy = graph.CloningPolicy
        };
    }

    /// <summary>
    /// Materialize multiple artifacts in parallel.
    /// Requires graph registry to be configured and graph to be registered.
    /// </summary>
    /// <param name="graphId">The ID of the graph to use for materialization (registered in graph registry)</param>
    /// <param name="artifactKeys">The artifacts to materialize</param>
    /// <param name="partition">Optional partition key</param>
    /// <param name="options">Materialization options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task<IReadOnlyDictionary<ArtifactKey, object>> MaterializeManyAsync(
        string graphId,
        IEnumerable<ArtifactKey> artifactKeys,
        PartitionKey? partition = null,
        MaterializationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_artifactRegistry == null)
            throw new InvalidOperationException("Artifact registry is required for demand-driven execution. Provide IArtifactRegistry in constructor.");

        if (_graphRegistry == null)
        {
            throw new InvalidOperationException(
                "Graph registry is not configured. Provide IGraphRegistry in constructor to use graph-ID-based materialization.");
        }

        var artifactList = artifactKeys.ToList();
        if (artifactList.Count == 0)
            return new Dictionary<ArtifactKey, object>();

        options ??= new MaterializationOptions();

        // Resolve graph from registry
        if (_graphRegistry == null)
        {
            throw new InvalidOperationException(
                "Graph registry is not configured. Provide IGraphRegistry in constructor to use graph-ID-based materialization.");
        }

        var graph = _graphRegistry.GetGraph(graphId);
        if (graph == null)
        {
            throw new InvalidOperationException(
                $"Graph with ID '{graphId}' is not registered. Available graphs: {string.Join(", ", _graphRegistry.GetGraphIds())}");
        }

        // Delegate to internal implementation (which handles lock acquisition)
        return await MaterializeManyAsync(graph, artifactList, partition, options, cancellationToken);
    }

    /// <summary>
    /// Internal overload: Materialize multiple artifacts in parallel (with graph parameter).
    /// Automatically deduplicates shared upstream dependencies by building a unified minimal subgraph.
    /// </summary>
    internal async Task<IReadOnlyDictionary<ArtifactKey, object>> MaterializeManyAsync(
        Abstractions.Graph.Graph graph,
        IEnumerable<ArtifactKey> artifactKeys,
        PartitionKey? partition = null,
        MaterializationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_artifactRegistry == null)
            throw new InvalidOperationException("Artifact registry is required for demand-driven execution. Provide IArtifactRegistry in constructor.");

        if (_artifactIndex == null)
            throw new InvalidOperationException("Artifact index is required for demand-driven execution.");

        var artifactList = artifactKeys.ToList();
        if (artifactList.Count == 0)
            return new Dictionary<ArtifactKey, object>();

        options ??= new MaterializationOptions();

        // Build artifact index from graph
        _artifactIndex.BuildIndex(graph);

        // Strategy: Build a unified minimal subgraph that produces ALL requested artifacts,
        // then execute once. This automatically deduplicates shared upstream dependencies.

        // 1. Resolve producing nodes for all artifacts
        var artifactToProducerMap = new Dictionary<ArtifactKey, string>();
        var allProducingNodeIds = new HashSet<string>();

        foreach (var artifactKey in artifactList)
        {
            var producingNodeIds = _artifactIndex.GetProducers(artifactKey);
            if (producingNodeIds.Count == 0)
                throw new InvalidOperationException($"No node produces artifact {artifactKey}");

            // Use first producer (multi-producer resolution can be enhanced later)
            var producingNodeId = producingNodeIds.First();
            artifactToProducerMap[artifactKey] = producingNodeId;
            allProducingNodeIds.Add(producingNodeId);
        }

        // 2. Acquire locks for all artifacts (prevents concurrent materialization)
        // CRITICAL: Sort artifacts to ensure deterministic lock ordering and prevent deadlocks
        // When multiple concurrent requests need overlapping artifacts, they must acquire locks
        // in the same order to avoid circular wait conditions.
        var sortedArtifactList = artifactList
            .OrderBy(a => a.ToString(), StringComparer.Ordinal)
            .ToList();

        var lockHandles = new List<IAsyncDisposable>();
        try
        {
            foreach (var artifactKey in sortedArtifactList)
            {
                var fullArtifactKey = partition != null
                    ? new ArtifactKey { Path = artifactKey.Path, Partition = partition }
                    : artifactKey;

                var lockHandle = options.WaitForLock
                    ? await _artifactRegistry.TryAcquireMaterializationLockAsync(
                        fullArtifactKey, partition, options.LockTimeout, cancellationToken)
                    : await _artifactRegistry.TryAcquireMaterializationLockAsync(
                        fullArtifactKey, partition, TimeSpan.Zero, cancellationToken);

                if (lockHandle == null)
                    throw new InvalidOperationException(
                        $"Failed to acquire lock for artifact {fullArtifactKey}. " +
                        $"Another process may be materializing this artifact.");

                lockHandles.Add(lockHandle);
            }

            // 3. Build unified minimal subgraph containing all necessary producing nodes
            // Use backward traversal to collect all dependencies for ALL target nodes
            var allNecessaryNodes = new HashSet<string>();

            // Build dependency graph (reverse edges for backward traversal)
            var dependencies = new Dictionary<string, HashSet<string>>();
            foreach (var edge in graph.Edges)
            {
                if (!dependencies.ContainsKey(edge.To))
                {
                    dependencies[edge.To] = new HashSet<string>();
                }
                dependencies[edge.To].Add(edge.From);
            }

            // Always include start and end nodes
            allNecessaryNodes.Add(graph.EntryNodeId);
            allNecessaryNodes.Add(graph.ExitNodeId);

            // Backward traversal from ALL producing nodes (deduplication happens naturally)
            var queue = new Queue<string>();
            foreach (var producingNodeId in allProducingNodeIds)
            {
                if (allNecessaryNodes.Add(producingNodeId))
                {
                    queue.Enqueue(producingNodeId);
                }
            }

            while (queue.Count > 0)
            {
                var nodeId = queue.Dequeue();

                // Add all dependencies of this node
                if (dependencies.TryGetValue(nodeId, out var deps))
                {
                    foreach (var depNodeId in deps)
                    {
                        if (allNecessaryNodes.Add(depNodeId))
                        {
                            queue.Enqueue(depNodeId);
                        }
                    }
                }
            }

            // 4. Build minimal subgraph with affected nodes (incremental execution)
            HashSet<string>? affectedNodes = null;

            if (_affectedNodeDetector != null && _snapshotStore != null && !options.ForceRecompute)
            {
                // Load previous snapshot to compute affected nodes
                var previousSnapshot = await _snapshotStore.GetLatestSnapshotAsync(graph.Id, cancellationToken);

                // Create empty inputs for now
                var currentInputs = new Abstractions.Handlers.HandlerInputs();

                // Compute which nodes are affected (need re-execution)
                affectedNodes = await _affectedNodeDetector.GetAffectedNodesAsync(
                    previousSnapshot, graph, currentInputs, _serviceProvider, cancellationToken);

                // Only prune if there are actually dirty nodes to filter by.
                // When affectedNodes is non-empty, intersect to limit execution scope.
                // When empty (nothing changed), keep the full dependency graph — producing nodes
                // and their upstream dependencies must still execute to emit output channels.
                if (affectedNodes.Count > 0)
                {
                    // Always keep producing nodes and start/end
                    foreach (var pid in allProducingNodeIds) affectedNodes.Add(pid);
                    affectedNodes.Add(graph.EntryNodeId);
                    affectedNodes.Add(graph.ExitNodeId);
                    allNecessaryNodes.IntersectWith(affectedNodes);
                }
            }

            // Filter nodes and edges to only include necessary ones
            var filteredNodes = graph.Nodes
                .Where(n => allNecessaryNodes.Contains(n.Id))
                .ToList();

            var filteredEdges = graph.Edges
                .Where(e => allNecessaryNodes.Contains(e.From) && allNecessaryNodes.Contains(e.To))
                .ToList();

            // Create minimal subgraph
            var minimalGraph = new Abstractions.Graph.Graph
            {
                Id = $"{graph.Id}-mat-many-{Guid.NewGuid():N}",
                Name = $"{graph.Name} (Minimal for {artifactList.Count} artifacts)",
                Version = graph.Version,
                Nodes = filteredNodes,
                Edges = filteredEdges,
                EntryNodeId = graph.EntryNodeId,
                ExitNodeId = graph.ExitNodeId,
                Metadata = graph.Metadata,
                MaxIterations = graph.MaxIterations,
                IterationOptions = graph.IterationOptions,
                ExecutionTimeout = graph.ExecutionTimeout,
                CloningPolicy = graph.CloningPolicy
            };

            // 5. Execute minimal subgraph
            var executionId = $"materialize-many-{Guid.NewGuid():N}";
            var context = new Context.GraphContext(executionId, minimalGraph, _serviceProvider);

            // Cast to TContext and execute
            if (context is not TContext executionContext)
                throw new InvalidOperationException($"Context must be of type {typeof(TContext).Name}");

            await ExecuteAsync(executionContext, cancellationToken);

            // 6. Extract artifacts from execution results and register them
            var results = new Dictionary<ArtifactKey, object>();

            foreach (var artifactKey in artifactList)
            {
                var producingNodeId = artifactToProducerMap[artifactKey];
                var producingNode = graph.Nodes.FirstOrDefault(n => n.Id == producingNodeId);

                if (producingNode == null)
                    throw new InvalidOperationException($"Producing node {producingNodeId} not found in graph");

                // Extract value from context outputs
                var outputKey = NodeOutputChannelName(producingNodeId);
                if (!executionContext.Channels.Contains(outputKey))
                    throw new InvalidOperationException($"Node {producingNodeId} did not produce output");

                var outputChannel = executionContext.Channels[outputKey];
                var outputs = outputChannel.Get<Dictionary<string, object>>();
                var value = outputs.Values.FirstOrDefault()
                    ?? throw new InvalidOperationException($"Node {producingNodeId} produced empty output");

                results[artifactKey] = value;

                // 7. Get fingerprint from execution (populated during ExecuteAsync)
                var fingerprint = context.InternalCurrentFingerprints.TryGetValue(producingNodeId, out var fp)
                    ? fp
                    : Guid.NewGuid().ToString("N");

                // 8. Extract input artifact versions for lineage tracking
                var inputVersions = GetInputArtifactVersions(executionContext, producingNode);

                // 9. Register artifact in registry
                var metadata = new ArtifactMetadata
                {
                    CreatedAt = DateTimeOffset.UtcNow,
                    InputVersions = inputVersions,
                    ProducedByNodeId = producingNodeId,
                    ExecutionId = executionId
                };

                var fullArtifactKey = partition != null
                    ? new ArtifactKey { Path = artifactKey.Path, Partition = partition }
                    : artifactKey;

                await _artifactRegistry.RegisterAsync(fullArtifactKey, fingerprint, metadata, cancellationToken);
            }

            // 10. Save snapshot for future incremental execution
            if (_snapshotStore != null)
            {
                // Use fingerprints from the execution context (same object, but accessed via TContext)
                var fingerprints = executionContext.InternalCurrentFingerprints.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                var snapshot = new Abstractions.Caching.GraphSnapshot
                {
                    ExecutionId = executionId,
                    Timestamp = DateTimeOffset.UtcNow,
                    GraphHash = graph.Id + graph.Version,
                    NodeFingerprints = fingerprints
                };

                await _snapshotStore.SaveSnapshotAsync(graph.Id, snapshot, cancellationToken);
            }

            return results;
        }
        finally
        {
            // Release all locks
            foreach (var lockHandle in lockHandles)
            {
                await lockHandle.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Backfill: materialize an artifact for a range of partitions.
    /// Requires graph registry to be configured and graph to be registered.
    /// </summary>
    /// <param name="graphId">ID of the graph to use (registered in graph registry)</param>
    /// <param name="artifactKey">Artifact to backfill</param>
    /// <param name="partitions">Partitions to materialize</param>
    /// <param name="options">Backfill options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async IAsyncEnumerable<Event> BackfillAsync<T>(
        string graphId,
        ArtifactKey artifactKey,
        IEnumerable<PartitionKey> partitions,
        BackfillOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_artifactRegistry == null)
            throw new InvalidOperationException("Artifact registry is required for demand-driven execution. Provide IArtifactRegistry in constructor.");

        if (_graphRegistry == null)
        {
            throw new InvalidOperationException(
                "Graph registry is not configured. Provide IGraphRegistry in constructor to use graph-ID-based materialization.");
        }

        var graph = _graphRegistry.GetGraph(graphId);
        if (graph == null)
        {
            throw new InvalidOperationException(
                $"Graph with ID '{graphId}' is not registered. Available graphs: {string.Join(", ", _graphRegistry.GetGraphIds())}");
        }

        // Delegate to internal implementation with the resolved graph
        await foreach (var evt in BackfillAsync<T>(graph, artifactKey, partitions, options, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Internal overload: Backfill an artifact for a range of partitions (with graph parameter).
    /// Processes partitions in parallel and streams events as they complete.
    /// </summary>
    internal async IAsyncEnumerable<Event> BackfillAsync<T>(
        Abstractions.Graph.Graph graph,
        ArtifactKey artifactKey,
        IEnumerable<PartitionKey> partitions,
        BackfillOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_artifactRegistry == null)
            throw new InvalidOperationException("Artifact registry is required for demand-driven execution. Provide IArtifactRegistry in constructor.");

        if (_artifactIndex == null)
            throw new InvalidOperationException("Artifact index is required for demand-driven execution.");

        options ??= new BackfillOptions();

        var partitionList = partitions.ToList();
        if (partitionList.Count == 0)
            yield break;

        var startTime = DateTimeOffset.UtcNow;

        // Build artifact index from graph
        _artifactIndex.BuildIndex(graph);

        // Filter partitions based on SkipExisting option
        var partitionsToProcess = new List<PartitionKey>();
        var partitionsSkipped = 0;

        if (options.SkipExisting)
        {
            foreach (var partition in partitionList)
            {
                var version = await _artifactRegistry.GetLatestVersionAsync(artifactKey, partition, cancellationToken);
                if (version == null)
                {
                    partitionsToProcess.Add(partition);
                }
                else
                {
                    partitionsSkipped++;
                }
            }
        }
        else
        {
            partitionsToProcess.AddRange(partitionList);
        }

        // Emit BackfillStartedEvent
        if (options.EmitProgressEvents)
        {
            yield return new Abstractions.Events.BackfillStartedEvent
            {
                ArtifactKey = artifactKey,
                TotalPartitions = partitionList.Count,
                PartitionsToProcess = partitionsToProcess.Count,
                PartitionsSkipped = partitionsSkipped,
                MaxParallelPartitions = options.MaxParallelPartitions
            };
        }

        if (partitionsToProcess.Count == 0)
        {
            // All partitions already exist and SkipExisting is true - emit completion
            if (options.EmitProgressEvents)
            {
                yield return new Abstractions.Events.BackfillCompletedEvent
                {
                    ArtifactKey = artifactKey,
                    Duration = DateTimeOffset.UtcNow - startTime,
                    SuccessfulPartitions = 0,
                    FailedPartitions = 0,
                    SkippedPartitions = partitionsSkipped
                };
            }
            yield break;
        }

        // Use SemaphoreSlim to limit concurrent partition processing
        using var semaphore = new SemaphoreSlim(options.MaxParallelPartitions, options.MaxParallelPartitions);

        // Create a channel for streaming events
        var eventChannel = Channel.CreateUnbounded<Event>();
        var processingTasks = new List<Task>();

        var completedCount = 0;
        var totalCount = partitionsToProcess.Count;
        var successfulCount = 0;
        var failedPartitions = new List<(PartitionKey Partition, Exception Error)>();

        // Start processing partitions in parallel
        foreach (var partition in partitionsToProcess)
        {
            var task = Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                var partitionStartTime = DateTimeOffset.UtcNow;
                try
                {
                    // Materialize the artifact for this partition
                    var artifact = await MaterializeAsync<T>(graph, artifactKey, partition,
                        new MaterializationOptions { ForceRecompute = !options.SkipExisting },
                        cancellationToken);

                    // Track progress
                    var completed = Interlocked.Increment(ref completedCount);
                    Interlocked.Increment(ref successfulCount);

                    // Emit completion event with artifact
                    if (options.EmitProgressEvents)
                    {
                        var completionEvent = new Abstractions.Events.BackfillPartitionCompletedEvent
                        {
                            ArtifactKey = artifactKey,
                            Partition = partition,
                            Version = artifact.Version,
                            CompletedCount = completed,
                            TotalCount = totalCount,
                            Duration = DateTimeOffset.UtcNow - partitionStartTime,
                            Success = true,
                            Artifact = artifact // Include the artifact in the event
                        };
                        await eventChannel.Writer.WriteAsync(completionEvent, cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    failedPartitions.Add((partition, ex));

                    // Track progress even on failure
                    var completed = Interlocked.Increment(ref completedCount);

                    // Emit failure event
                    if (options.EmitProgressEvents)
                    {
                        var failureEvent = new Abstractions.Events.BackfillPartitionCompletedEvent
                        {
                            ArtifactKey = artifactKey,
                            Partition = partition,
                            Version = string.Empty,
                            CompletedCount = completed,
                            TotalCount = totalCount,
                            Duration = DateTimeOffset.UtcNow - partitionStartTime,
                            Success = false,
                            ErrorMessage = ex.Message,
                            Artifact = null
                        };
                        await eventChannel.Writer.WriteAsync(failureEvent, cancellationToken);
                    }

                    if (options.FailFast)
                    {
                        // Close the channel and stop processing
                        eventChannel.Writer.Complete(ex);
                        throw;
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken);

            processingTasks.Add(task);
        }

        // Complete the channel when all tasks finish
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(processingTasks);
                eventChannel.Writer.Complete();
            }
            catch (Exception ex)
            {
                eventChannel.Writer.Complete(ex);
            }
        }, cancellationToken);

        // Stream events as they become available
        await foreach (var evt in eventChannel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return evt;
        }

        // Emit final BackfillCompletedEvent
        if (options.EmitProgressEvents)
        {
            yield return new Abstractions.Events.BackfillCompletedEvent
            {
                ArtifactKey = artifactKey,
                Duration = DateTimeOffset.UtcNow - startTime,
                SuccessfulPartitions = successfulCount,
                FailedPartitions = failedPartitions.Count,
                SkippedPartitions = partitionsSkipped
            };
        }

        // Check for failures after all processing is complete
        if (failedPartitions.Count > 0 && !options.FailFast)
        {
            // Aggregate all failures into a single exception
            var failureMessages = string.Join(", ", failedPartitions.Select(f => $"{f.Partition}: {f.Error.Message}"));
            throw new AggregateException(
                $"Backfill completed with {failedPartitions.Count} failures out of {totalCount} partitions: {failureMessages}",
                failedPartitions.Select(f => f.Error));
        }
    }
}

/// <summary>
/// Exception thrown when graph execution fails.
/// </summary>
public class GraphExecutionException : Exception
{
    public GraphExecutionException(string message) : base(message) { }
    public GraphExecutionException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Exception thrown when a node suspends execution (human-in-the-loop). The suspension is in the execution's journal;
/// answer it, or wait for its deadline, then resume the execution.
/// </summary>
public class GraphSuspendedException : Exception
{
    public string NodeId { get; }
    public string SuspendToken { get; }

    /// <summary>Why the node suspended: one of <see cref="Abstractions.Journal.GraphSuspensionReasons"/>.</summary>
    public string Reason { get; init; } = Abstractions.Journal.GraphSuspensionReasons.External;

    /// <summary>When the suspension ends by itself, for a delay or a retry.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>The value the node suspended with.</summary>
    public object? ResumeValue { get; init; }

    // Whether the suspension is in the journal already.
    internal bool Journaled { get; set; }

    public GraphSuspendedException(string nodeId, string suspendToken, string? message = null)
        : base(message ?? $"Graph suspended at node {nodeId}")
    {
        NodeId = nodeId;
        SuspendToken = suspendToken;
    }
}

/// <summary>
/// Map item execution state for polling support.
/// </summary>
internal enum MapItemStatus
{
    Pending,
    Polling,
    Succeeded,
    Failed
}

/// <summary>
/// Per-item state tracking for Map node polling.
/// Tracks the execution state, timing, and results for each mapped item.
/// </summary>
internal class MapItemState
{
    public MapItemStatus Status { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset LastAttempt { get; set; }
    public TimeSpan RetryAfter { get; set; }
    public int AttemptNumber { get; set; }
    public NodeExecutionResult? Result { get; set; }
    public Abstractions.Context.IGraphContext? Context { get; set; }

    /// <summary>
    /// Check if this item has reached a terminal state (succeeded or failed).
    /// </summary>
    public bool IsTerminal() => Status == MapItemStatus.Succeeded || Status == MapItemStatus.Failed;
}
