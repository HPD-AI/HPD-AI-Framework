using System.Collections.Concurrent;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Channels;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Abstractions.State;
using HPD.Graph.Core.Channels;
using HPD.Graph.Core.State;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Core.Context;

/// <summary>
/// Base implementation of IGraphContext.
/// Can be extended for domain-specific contexts: a derived context overrides <see cref="CreateIsolatedCopy"/> to
/// create its own type, passing <see cref="CreateStagedChannels"/> as its channels and returning
/// <see cref="InitializeIsolatedCopy{T}"/> of the copy.
/// </summary>
/// <remarks>
/// Every node body runs on an isolated copy. When the node settles, what the copy changed is captured as a
/// <see cref="GraphNodeCommit"/>, journaled, and applied to the shared context.
/// </remarks>
public class GraphContext : IGraphContext
{
    public HPD.Graph.Abstractions.Execution.NodeInvocation? Invocation { get; set; }

    private HPD.Graph.Abstractions.Execution.GraphExecutionLedger _ledger = new();
    private HPD.Events.IEventCoordinator? _eventCoordinator;

    public HPD.Graph.Abstractions.Execution.GraphExecutionLedger ExecutionLedger
    {
        get => _ledger;
        init => _ledger = value;
    }

    // Thread-safe collections for parallel execution
    private readonly ConcurrentDictionary<string, byte> _completedNodes = new();
    private readonly ConcurrentDictionary<string, int> _nodeExecutionCounts = new();
    private readonly ConcurrentQueue<GraphLogEntry> _logEntries = new();
    // Tag values in the order they were last added; read newest first.
    private readonly ConcurrentDictionary<string, List<string>> _tags = new();
    private readonly ConcurrentDictionary<string, object>? _sharedData;

    // Iteration tracking for cyclic graphs
    private int _currentIteration;

    // Partitioning (Phase 2: Data Orchestration Primitives)
    private PartitionKey? _currentPartition;
    private IReadOnlyDictionary<string, PartitionPlanEntry>? _partitionPlan;

    // Hierarchical namespaces (Phase 5: Hierarchical Namespaces)
    private IReadOnlyList<string>? _currentNamespace;

    // Internal execution state (moved from Orchestrator for statelessness)
    private readonly ConcurrentDictionary<string, string> _internalCurrentFingerprints = new();
    private readonly ConcurrentDictionary<string, Exception> _internalFailedNodes = new();
    private readonly ConcurrentDictionary<string, string> _internalOutputHashes = new();
    private ConcurrentDictionary<string, HashSet<string>> _internalConsumedOutputs = new();

    // What the shared context held when this isolated copy was made.
    private Baseline? _baseline;

    public string ExecutionId { get; init; }
    public GraphDefinition Graph { get; init; }
    public string? CurrentNodeId { get; private set; }
    public IReadOnlySet<string> CompletedNodes => _completedNodes.Keys.ToHashSet();
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset LastUpdatedAt { get; private set; }
    public bool IsComplete { get; private set; }
    public bool IsCancelled { get; private set; }
    public IGraphChannelSet Channels { get; init; }
    public IManagedContext Managed { get; init; }
    public IReadOnlyList<GraphLogEntry> LogEntries => _logEntries.ToList();
    public IServiceProvider Services { get; init; }

    public HPD.Events.IEventCoordinator? EventCoordinator
    {
        get => _eventCoordinator;
        init => _eventCoordinator = value;
    }

    public IDictionary<string, List<string>> Tags => _tags.ToDictionary(
        kvp => kvp.Key,
        kvp =>
        {
            lock (kvp.Value)
                return Enumerable.Reverse(kvp.Value).ToList();
        });

    public IDictionary<string, object>? SharedData => _sharedData;
    public int CurrentIteration => _currentIteration;
    public PartitionKey? CurrentPartition => _currentPartition;
    public IReadOnlyList<string>? CurrentNamespace => _currentNamespace;

    /// <summary>
    /// What the execution belongs to, such as a session. Written to the journal when the execution starts; journal
    /// stores list and delete executions by it.
    /// </summary>
    public string? OwnerKey { get; init; }

    /// <summary>What the host needs to carry the execution on, written to the journal when the execution starts.</summary>
    public IReadOnlyDictionary<string, string>? ExecutionMetadata { get; init; }

    // Internal execution state properties (IGraphContext implementation)
    public ConcurrentDictionary<string, string> InternalCurrentFingerprints => _internalCurrentFingerprints;
    public ConcurrentDictionary<string, Exception> InternalFailedNodes => _internalFailedNodes;
    public ConcurrentDictionary<string, string> InternalOutputHashes => _internalOutputHashes;
    public ConcurrentDictionary<string, HashSet<string>> InternalConsumedOutputs => _internalConsumedOutputs;

    /// <summary>The share of the graph's nodes that have completed.</summary>
    public float Progress
    {
        get
        {
            var total = Graph.Nodes.Count(node => !node.RecoveryOnly &&
                node.Type is not (Abstractions.Graph.NodeType.Start or Abstractions.Graph.NodeType.End));
            return total == 0 ? 0f : Math.Min(1f, (float)_completedNodes.Count / total);
        }
    }

    /// <summary>What the orchestrator knows about the node this isolated copy runs.</summary>
    internal Orchestration.NodeRun? NodeRun { get; set; }

    public GraphContext(
        string executionId,
        GraphDefinition graph,
        IServiceProvider services,
        IGraphChannelSet? channels = null,
        IManagedContext? managed = null,
        bool enableSharedData = false)
    {
        ExecutionId = executionId ?? throw new ArgumentNullException(nameof(executionId));
        Graph = graph ?? throw new ArgumentNullException(nameof(graph));
        Services = services ?? throw new ArgumentNullException(nameof(services));
        Channels = channels ?? new GraphChannelSet();
        Managed = managed ?? new ManagedContext();
        _sharedData = enableSharedData ? new ConcurrentDictionary<string, object>() : null;
        StartedAt = DateTimeOffset.UtcNow;
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    public IGraphStateScope GetScope(string? scopeName = null)
    {
        return new GraphStateScope(Channels, scopeName);
    }

    public void SetCurrentNode(string? nodeId)
    {
        CurrentNodeId = nodeId;
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkNodeComplete(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new ArgumentException("Node ID cannot be null or whitespace.", nameof(nodeId));
        }

        _completedNodes.TryAdd(nodeId, 0);
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    public bool IsNodeComplete(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return false;
        }

        return _completedNodes.ContainsKey(nodeId);
    }

    public void UnmarkNodeComplete(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new ArgumentException("Node ID cannot be null or whitespace.", nameof(nodeId));
        }

        _completedNodes.TryRemove(nodeId, out _);
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UnmarkNodesComplete(IEnumerable<string> nodeIds)
    {
        if (nodeIds == null)
        {
            throw new ArgumentNullException(nameof(nodeIds));
        }

        foreach (var nodeId in nodeIds)
        {
            if (!string.IsNullOrWhiteSpace(nodeId))
            {
                _completedNodes.TryRemove(nodeId, out _);
            }
        }
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    public int GetNodeExecutionCount(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return 0;
        }

        return _nodeExecutionCounts.TryGetValue(nodeId, out var count) ? count : 0;
    }

    public void IncrementNodeExecutionCount(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            throw new ArgumentException("Node ID cannot be null or whitespace.", nameof(nodeId));
        }

        _nodeExecutionCounts.AddOrUpdate(nodeId, 1, (_, count) => count + 1);
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Log(string source, string message, LogLevel level = LogLevel.Information,
                    string? nodeId = null, Exception? exception = null)
    {
        _logEntries.Enqueue(new GraphLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Source = source,
            Level = level,
            Message = message,
            NodeId = nodeId,
            Exception = exception
        });

        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    public void AddTag(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key cannot be null or whitespace.", nameof(key));
        }

        var values = _tags.GetOrAdd(key, _ => new List<string>());
        lock (values)
        {
            values.Remove(value);
            values.Add(value);
        }
    }

    public void RemoveTag(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key cannot be null or whitespace.", nameof(key));
        }

        _tags.TryRemove(key, out _);
    }

    /// <summary>
    /// Creates the copy a node body runs on: it reads the shared state as it is now and keeps its own changes until
    /// the node settles.
    /// </summary>
    public virtual IGraphContext CreateIsolatedCopy()
    {
        var copy = new GraphContext(
            ExecutionId, Graph, Services, CreateStagedChannels(), Managed,
            enableSharedData: _sharedData != null)
        {
            StartedAt = StartedAt,
            OwnerKey = OwnerKey,
            ExecutionMetadata = ExecutionMetadata
        };
        return InitializeIsolatedCopy(copy);
    }

    /// <summary>Channels for an isolated copy: the shared channels as they are now, with writes kept apart.</summary>
    protected IGraphChannelSet CreateStagedChannels() => new StagedChannelSet(Channels);

    /// <summary>
    /// Gives an isolated copy, created with <see cref="CreateStagedChannels"/>, this context's execution state, and
    /// remembers it so the copy's changes can be committed.
    /// </summary>
    protected T InitializeIsolatedCopy<T>(T copy) where T : GraphContext
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (copy.Channels is not StagedChannelSet)
            throw new InvalidOperationException("An isolated copy must use the channels CreateStagedChannels returns.");

        copy._ledger = _ledger;
        copy._eventCoordinator = _eventCoordinator;
        copy._currentIteration = _currentIteration;
        copy._currentPartition = _currentPartition;
        copy._partitionPlan = _partitionPlan;
        copy.PartitionOf = PartitionOf;
        copy.Caching = Caching;
        copy._currentNamespace = _currentNamespace;
        copy._internalConsumedOutputs = _internalConsumedOutputs;
        copy.LastUpdatedAt = DateTimeOffset.UtcNow;

        foreach (var nodeId in _completedNodes.Keys)
            copy._completedNodes.TryAdd(nodeId, 0);
        foreach (var (nodeId, count) in _nodeExecutionCounts)
            copy._nodeExecutionCounts[nodeId] = count;
        foreach (var (key, values) in _tags)
        {
            lock (values)
                copy._tags[key] = new List<string>(values);
        }

        foreach (var (key, value) in _internalCurrentFingerprints)
            copy._internalCurrentFingerprints[key] = value;
        foreach (var (key, value) in _internalOutputHashes)
            copy._internalOutputHashes[key] = value;
        foreach (var (key, value) in _internalFailedNodes)
            copy._internalFailedNodes[key] = value;
        if (_sharedData != null && copy._sharedData != null)
        {
            foreach (var (key, value) in _sharedData)
                copy._sharedData[key] = value;
        }

        copy._baseline = Baseline.Of(copy);
        return copy;
    }

    /// <summary>What this isolated copy changed since it was made.</summary>
    internal CapturedCommit CaptureCommit()
    {
        var baseline = _baseline ?? throw new InvalidOperationException("Only an isolated copy has changes to commit.");
        var staged = (StagedChannelSet)Channels;
        var writes = staged.Writes;
        var created = new Dictionary<string, IGraphChannel>(StringComparer.Ordinal);
        foreach (var write in writes)
        {
            if (write.Created is { } channel)
                created[write.Channel] = channel;
        }

        var tags = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (key, values) in _tags)
        {
            List<string> now;
            lock (values)
                now = new List<string>(values);
            if (!baseline.Tags.TryGetValue(key, out var before) || !before.SequenceEqual(now))
                tags[key] = now;
        }

        var failures = _internalFailedNodes
            .Where(pair => !baseline.Failures.TryGetValue(pair.Key, out var before) || !ReferenceEquals(before, pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var shared = _sharedData?
            .Where(pair => !baseline.SharedData.TryGetValue(pair.Key, out var before) || !ReferenceEquals(before, pair.Value))
            .ToDictionary(pair => pair.Key, pair => GraphJournalValue.Of(pair.Value), StringComparer.Ordinal)
            ?? new Dictionary<string, GraphJournalValue>(StringComparer.Ordinal);

        var commit = new GraphNodeCommit
        {
            Writes = writes.Select(write => new GraphChannelWrite
            {
                Channel = write.Channel,
                Kind = write.Kind,
                Value = write.Kind is GraphChannelWriteKind.Set or GraphChannelWriteKind.Update
                    ? GraphJournalValue.Of(write.Value)
                    : null,
                Semantics = write.Kind == GraphChannelWriteKind.Create ? write.Semantics : null
            }).ToList(),
            Completed = _completedNodes.Keys.Where(id => !baseline.Completed.Contains(id)).Order(StringComparer.Ordinal).ToList(),
            Uncompleted = baseline.Completed.Where(id => !_completedNodes.ContainsKey(id)).Order(StringComparer.Ordinal).ToList(),
            Failures = failures.ToDictionary(pair => pair.Key, pair => pair.Value.Message, StringComparer.Ordinal),
            Tags = tags,
            RemovedTags = baseline.Tags.Keys.Where(key => !_tags.ContainsKey(key)).Order(StringComparer.Ordinal).ToList(),
            ExecutionCounts = _nodeExecutionCounts
                .Select(pair => (pair.Key, Delta: pair.Value - baseline.Counts.GetValueOrDefault(pair.Key)))
                .Where(item => item.Delta != 0)
                .ToDictionary(item => item.Key, item => item.Delta, StringComparer.Ordinal),
            OutputHashes = Changed(_internalOutputHashes, baseline.OutputHashes),
            Fingerprints = Changed(_internalCurrentFingerprints, baseline.Fingerprints),
            SharedData = shared,
            RemovedSharedData = baseline.SharedData.Keys.Where(key => _sharedData?.ContainsKey(key) != true)
                .Order(StringComparer.Ordinal).ToList()
        };

        return new CapturedCommit(
            commit,
            created,
            failures,
            _logEntries.ToList(),
            writes.Where(write => write.Kind != GraphChannelWriteKind.Create)
                .Select(write => write.Channel)
                .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Applies a node's changes: channel writes through each channel's semantics, in order, then the node state.
    /// </summary>
    internal void ApplyCommit(GraphNodeCommit commit, CapturedCommit? live = null)
    {
        ArgumentNullException.ThrowIfNull(commit);
        foreach (var write in commit.Writes)
        {
            switch (write.Kind)
            {
                case GraphChannelWriteKind.Set:
                    Channels[write.Channel].Set(write.Value?.ToObject());
                    break;
                case GraphChannelWriteKind.Update:
                    Channels[write.Channel].Update(
                        write.Value?.ToObject() as IEnumerable<object?> ?? Array.Empty<object?>());
                    break;
                case GraphChannelWriteKind.Clear:
                    if (Channels.Contains(write.Channel))
                        Channels[write.Channel].Clear();
                    break;
                case GraphChannelWriteKind.Remove:
                    Channels.Remove(write.Channel);
                    break;
                case GraphChannelWriteKind.Create:
                    if (!Channels.Contains(write.Channel))
                        AddChannel(live?.Created.GetValueOrDefault(write.Channel) ?? Recreate(write));
                    break;
            }
        }

        foreach (var nodeId in commit.Completed)
            _completedNodes.TryAdd(nodeId, 0);
        foreach (var nodeId in commit.Uncompleted)
            _completedNodes.TryRemove(nodeId, out _);
        foreach (var (nodeId, message) in commit.Failures)
        {
            _internalFailedNodes[nodeId] = live?.Failures.GetValueOrDefault(nodeId)
                ?? new GraphJournalReplayedException(message, null);
        }

        foreach (var (key, values) in commit.Tags)
            _tags[key] = values.ToList();
        foreach (var key in commit.RemovedTags)
            _tags.TryRemove(key, out _);
        foreach (var (nodeId, delta) in commit.ExecutionCounts)
            _nodeExecutionCounts.AddOrUpdate(nodeId, delta, (_, count) => count + delta);
        foreach (var (nodeId, hash) in commit.OutputHashes)
            _internalOutputHashes[nodeId] = hash;
        foreach (var (nodeId, fingerprint) in commit.Fingerprints)
            _internalCurrentFingerprints[nodeId] = fingerprint;
        if (_sharedData != null)
        {
            foreach (var (key, value) in commit.SharedData)
            {
                if (value.ToObject() is { } data)
                    _sharedData[key] = data;
            }

            foreach (var key in commit.RemovedSharedData)
                _sharedData.TryRemove(key, out _);
        }

        if (live is not null)
        {
            foreach (var entry in live.Logs)
                _logEntries.Enqueue(entry);
        }

        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    private void AddChannel(IGraphChannel channel)
    {
        switch (Channels)
        {
            case GraphChannelSet set:
                set.Add(channel);
                break;
            case StagedChannelSet staged:
                staged.Add(channel);
                break;
            default:
                throw new InvalidOperationException(
                    $"Channel '{channel.Name}' cannot be added to a channel set of type {Channels.GetType().Name}.");
        }
    }

    // A channel a node added, rebuilt from the journal: its semantics are known, not its value type.
    private static IGraphChannel Recreate(GraphChannelWrite write) => write.Semantics switch
    {
        ChannelUpdateSemantics.Append => new AppendChannel<object>(write.Channel),
        ChannelUpdateSemantics.Ephemeral => new EphemeralChannel(write.Channel),
        _ => new LastValueChannel(write.Channel)
    };

    private static Dictionary<string, string> Changed(
        ConcurrentDictionary<string, string> now,
        IReadOnlyDictionary<string, string> before) =>
        now.Where(pair => !before.TryGetValue(pair.Key, out var was) || was != pair.Value)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    /// <summary>Key prefix that marks shared data among the inputs an execution's journal records.</summary>
    internal const string SharedInputPrefix = "$shared:";

    /// <summary>What the execution starts from: its channels and shared data, as the journal records them.</summary>
    internal Dictionary<string, GraphJournalValue> CaptureInputs()
    {
        var inputs = new Dictionary<string, GraphJournalValue>(StringComparer.Ordinal);
        foreach (var name in Channels.ChannelNames)
        {
            var channel = Channels[name];
            if (channel.UpdateSemantics is not (ChannelUpdateSemantics.LastValue or ChannelUpdateSemantics.Ephemeral))
                continue;
            if (channel.Get<object?>() is { } value)
                inputs[name] = GraphJournalValue.Of(value);
        }

        if (_sharedData != null)
        {
            foreach (var (key, value) in _sharedData)
                inputs[SharedInputPrefix + key] = GraphJournalValue.Of(value);
        }

        return inputs;
    }

    /// <summary>Sets the execution's channels and shared data to what the journal recorded when it started.</summary>
    internal void RestoreInputs(IReadOnlyDictionary<string, GraphJournalValue> inputs)
    {
        foreach (var (name, value) in inputs)
        {
            if (value.ToObject() is not { } input)
                continue;
            if (name.StartsWith(SharedInputPrefix, StringComparison.Ordinal))
            {
                if (_sharedData != null)
                    _sharedData[name[SharedInputPrefix.Length..]] = input;
            }
            else if (!Channels.Contains(name) || Channels[name].Get<object?>() is null)
            {
                Channels[name].Set(input);
            }
        }
    }

    internal void MarkComplete()
    {
        IsComplete = true;
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    internal void MarkCancelled()
    {
        IsCancelled = true;
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    internal void IncrementIteration()
    {
        Interlocked.Increment(ref _currentIteration);
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    internal void SetCurrentIteration(int iteration)
    {
        _currentIteration = iteration;
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Internal setter called by Map execution loop.
    /// Sets the current partition for partition-aware execution.
    /// </summary>
    internal void SetCurrentPartition(PartitionKey? partition)
    {
        _currentPartition = partition;
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// When one partition is materialized: the partitions each node it depends on runs, by node id. A node not in it
    /// runs <see cref="CurrentPartition"/>.
    /// </summary>
    internal IReadOnlyDictionary<string, PartitionPlanEntry>? PartitionPlan => _partitionPlan;

    internal void SetPartitionPlan(IReadOnlyDictionary<string, PartitionPlanEntry>? plan) => _partitionPlan = plan;

    /// <summary>
    /// For one partition of a partitioned node, which runs in a graph of its own: the graph the node belongs to,
    /// whose edges say where its inputs come from.
    /// </summary>
    internal HPD.Graph.Abstractions.Graph.Graph? PartitionOf { get; set; }

    /// <summary>How this graph's nodes use the cache, when it is not a graph run by itself.</summary>
    internal CacheScope? Caching { get; set; }

    /// <summary>
    /// Internal setter called by SubGraph execution.
    /// Sets the current namespace for hierarchical artifact resolution (Phase 5).
    /// </summary>
    internal void SetCurrentNamespace(IReadOnlyList<string>? namespacePath)
    {
        _currentNamespace = namespacePath;
        LastUpdatedAt = DateTimeOffset.UtcNow;
    }

    private sealed record Baseline(
        HashSet<string> Completed,
        Dictionary<string, int> Counts,
        Dictionary<string, List<string>> Tags,
        Dictionary<string, Exception> Failures,
        Dictionary<string, string> OutputHashes,
        Dictionary<string, string> Fingerprints,
        Dictionary<string, object> SharedData)
    {
        internal static Baseline Of(GraphContext copy) => new(
            copy._completedNodes.Keys.ToHashSet(StringComparer.Ordinal),
            copy._nodeExecutionCounts.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            copy._tags.ToDictionary(pair => pair.Key, pair => new List<string>(pair.Value), StringComparer.Ordinal),
            copy._internalFailedNodes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            copy._internalOutputHashes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            copy._internalCurrentFingerprints.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            copy._sharedData?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                ?? new Dictionary<string, object>(StringComparer.Ordinal));
    }
}

/// <summary>A node's changes as the journal keeps them, with what only the running process has.</summary>
internal sealed record CapturedCommit(
    GraphNodeCommit Commit,
    IReadOnlyDictionary<string, IGraphChannel> Created,
    IReadOnlyDictionary<string, Exception> Failures,
    IReadOnlyList<GraphLogEntry> Logs,
    IReadOnlySet<string> WrittenChannels);

/// <summary>How the nodes of a graph that runs for another graph, or to make an artifact, use the cache.</summary>
/// <param name="Graph">The graph their fingerprints belong to.</param>
/// <param name="Materializing">The graph runs to make an artifact.</param>
/// <param name="Ignored">Every node runs, whatever the cache holds.</param>
/// <param name="Upstream">Fingerprints of the nodes before this graph's one node, when it runs a partition of it.</param>
internal sealed record CacheScope(
    string Graph,
    bool Materializing = false,
    bool Ignored = false,
    IReadOnlyDictionary<string, string>? Upstream = null);

/// <summary>
/// The partitions a node runs when a partition is materialized. <paramref name="Mapped"/> keys came from a
/// <see cref="HPD.Graph.Abstractions.Artifacts.PartitionDependencyMapping"/>, so only those the node's own
/// partition definition has are run.
/// </summary>
internal sealed record PartitionPlanEntry(IReadOnlyList<PartitionKey> Keys, bool Mapped);
