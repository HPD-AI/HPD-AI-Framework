using System.Text.Json;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Validation;


namespace HPD.Graph.Core.Builders;

/// <summary>
/// Fluent API for programmatically constructing graphs.
/// Provides a chainable interface for adding nodes and edges.
/// </summary>
public class GraphBuilder
{
    private string? _id;
    private string? _name;
    private string _version = "1.0.0";
    private readonly List<Node> _nodes = new();
    private readonly List<Edge> _edges = new();
    private string _entryNodeId = "START";
    private string _exitNodeId = "END";
    private readonly Dictionary<string, string> _metadata = new();
    private int? _maxIterations;
    private int? _maxParallelExecutions;
    private TimeSpan? _executionTimeout;
    private Abstractions.Execution.CloningPolicy _cloningPolicy = Abstractions.Execution.CloningPolicy.LazyClone;
    private IterationOptions? _iterationOptions;
    private bool _autoSequentialEdges = true;
    private string[]? _startNodeIds;
    private string[]? _outputNodeIds;
    private JsonElement? _settings;
    private bool _autoSequentialEdgesExplicitlyConfigured;

    /// <summary>
    /// Creates a new GraphBuilder instance.
    /// </summary>
    public GraphBuilder()
    {
        // Auto-generate ID if not specified
        _id = Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// Creates a graph builder seeded from an existing runtime graph.
    /// </summary>
    public GraphBuilder(Abstractions.Graph.Graph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        LoadFromGraph(graph);
    }

    /// <summary>
    /// Sets the graph ID.
    /// </summary>
    public GraphBuilder WithId(string id)
    {
        _id = id ?? throw new ArgumentNullException(nameof(id));
        return this;
    }

    /// <summary>
    /// Sets the graph name.
    /// </summary>
    public GraphBuilder WithName(string name)
    {
        _name = name ?? throw new ArgumentNullException(nameof(name));
        return this;
    }

    /// <summary>
    /// Sets the graph version.
    /// </summary>
    public GraphBuilder WithVersion(string version)
    {
        _version = version ?? throw new ArgumentNullException(nameof(version));
        return this;
    }

    /// <summary>
    /// Sets the entry node ID (default: "START").
    /// </summary>
    public GraphBuilder WithEntryNode(string entryNodeId)
    {
        _entryNodeId = entryNodeId ?? throw new ArgumentNullException(nameof(entryNodeId));
        return this;
    }

    /// <summary>
    /// Sets the exit node ID (default: "END").
    /// </summary>
    public GraphBuilder WithExitNode(string exitNodeId)
    {
        _exitNodeId = exitNodeId ?? throw new ArgumentNullException(nameof(exitNodeId));
        return this;
    }

    /// <summary>
    /// Limits how many times a graph with loops passes over them. Without it there is no limit.
    /// </summary>
    public GraphBuilder WithMaxIterations(int maxIterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        _maxIterations = maxIterations;
        return this;
    }

    /// <summary>
    /// Limits how many node bodies of one execution run at once. Without it there is no limit.
    /// </summary>
    public GraphBuilder WithMaxParallelExecutions(int maxParallelExecutions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallelExecutions, 1);
        _maxParallelExecutions = maxParallelExecutions;
        return this;
    }

    /// <summary>
    /// Sets the global execution timeout.
    /// </summary>
    public GraphBuilder WithExecutionTimeout(TimeSpan timeout)
    {
        _executionTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Adds metadata to the graph.
    /// </summary>
    public GraphBuilder WithMetadata(string key, string value)
    {
        _metadata[key] = value;
        return this;
    }

    /// <summary>
    /// Sets the graph-level cloning policy for output propagation.
    /// Default: LazyClone (optimal for most workloads).
    /// </summary>
    public GraphBuilder WithCloningPolicy(Abstractions.Execution.CloningPolicy policy)
    {
        _cloningPolicy = policy;
        return this;
    }

    /// <summary>
    /// Sets iteration options for cyclic graphs (change-aware iteration, auto-convergence, etc.).
    /// When set, overrides <see cref="WithMaxIterations"/> for the max iterations value.
    /// </summary>
    public GraphBuilder WithIterationOptions(IterationOptions options)
    {
        _iterationOptions = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>
    /// Enables or disables automatic sequential edge wiring when no explicit edges are added.
    /// </summary>
    public GraphBuilder WithAutoSequentialEdges(bool enabled = true)
    {
        _autoSequentialEdges = enabled;
        _autoSequentialEdgesExplicitlyConfigured = true;
        return this;
    }

    /// <summary>
    /// Adds a node to the graph.
    /// </summary>
    public GraphBuilder AddNode(
        string id,
        string name,
        NodeType type,
        string? handlerName = null,
        Action<NodeBuilder>? configure = null)
    {
        var builder = new NodeBuilder(id, name, type, handlerName);
        configure?.Invoke(builder);
        _nodes.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds a START node to the graph.
    /// </summary>
    public GraphBuilder AddStartNode(string id = "START", string name = "Start")
    {
        _entryNodeId = id;
        _nodes.Add(new Node
        {
            Id = id,
            Name = name,
            Type = NodeType.Start
        });
        return this;
    }

    /// <summary>
    /// Adds an END node to the graph.
    /// </summary>
    public GraphBuilder AddEndNode(string id = "END", string name = "End")
    {
        _exitNodeId = id;
        _nodes.Add(new Node
        {
            Id = id,
            Name = name,
            Type = NodeType.End
        });
        return this;
    }

    /// <summary>
    /// Adds a handler node to the graph.
    /// </summary>
    public GraphBuilder AddHandlerNode(
        string id,
        string name,
        string handlerName,
        Action<NodeBuilder>? configure = null)
    {
        return AddNode(id, name, NodeType.Handler, handlerName, configure);
    }

    /// <summary>
    /// Adds a router node to the graph.
    /// </summary>
    public GraphBuilder AddRouterNode(
        string id,
        string name,
        string handlerName,
        Action<NodeBuilder>? configure = null)
    {
        return AddNode(id, name, NodeType.Router, handlerName, configure);
    }

    /// <summary>
    /// Adds a node that runs <paramref name="each"/> once for every item of a list. Its output is <c>results</c>, one
    /// entry per item.
    /// </summary>
    public GraphBuilder AddMapNode(
        string id,
        Abstractions.Graph.Graph each,
        string? over = null,
        int? maxParallel = null,
        Action<NodeBuilder>? configure = null)
    {
        var builder = new NodeBuilder(id, id, NodeType.Map, null);
        builder.WithMap(each, over, maxParallel);
        configure?.Invoke(builder);
        _nodes.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds a subgraph node to the graph.
    /// </summary>
    public GraphBuilder AddSubGraphNode(
        string id,
        string name,
        Abstractions.Graph.Graph subGraph,
        Action<NodeBuilder>? configure = null)
    {
        var builder = new NodeBuilder(id, name, NodeType.SubGraph, null);
        builder.WithSubGraph(subGraph);
        configure?.Invoke(builder);
        _nodes.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds an edge between two nodes.
    /// </summary>
    public GraphBuilder AddEdge(
        string from,
        string to,
        Action<EdgeBuilder>? configure = null)
    {
        var builder = new EdgeBuilder(from, to);
        configure?.Invoke(builder);
        _edges.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Names the nodes a run begins with, instead of drawing edges from the entry node. A node that then has no edge
    /// of its own leads to the exit.
    /// </summary>
    public GraphBuilder Start(params string[] nodeIds)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (nodeIds.Length == 0 || nodeIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Name at least one node to start with.", nameof(nodeIds));
        _startNodeIds = [.. nodeIds];
        return this;
    }

    /// <summary>Names the nodes whose outputs are the graph's result.</summary>
    public GraphBuilder Output(params string[] nodeIds)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (nodeIds.Length == 0 || nodeIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Name at least one output node.", nameof(nodeIds));
        _outputNodeIds = [.. nodeIds];
        return this;
    }

    /// <summary>
    /// The settings box of the graph so far, so that a package can add to it.
    /// </summary>
    public JsonElement? Settings => _settings;

    /// <summary>Sets the settings that belong to whatever runs the graph.</summary>
    public GraphBuilder WithSettings(JsonElement settings)
    {
        _settings = settings.Clone();
        return this;
    }

    /// <summary>
    /// Routes from a node to the first case whose condition holds, in the order given, or to the default when none
    /// does.
    /// </summary>
    /// <param name="maxTraversals">How many times each of these edges may be followed; null does not limit them.</param>
    public GraphBuilder AddSwitch(
        string from,
        IReadOnlyList<(Expression When, string To)> cases,
        string? defaultTo = null,
        int? maxTraversals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(from);
        ArgumentNullException.ThrowIfNull(cases);
        if (cases.Count == 0)
            throw new ArgumentException("A switch needs at least one case.", nameof(cases));
        // One node may have several switches; each is its own group.
        var group = $"switch{_edges.Count(edge => edge.From == from && edge.CaseGroup is not null)}";
        var all = cases.Select(item => ((Expression?)item.When, item.To))
            .Concat(defaultTo is null ? [] : [((Expression?)null, defaultTo)])
            .ToList();
        for (var index = 0; index < all.Count; index++)
        {
            var (when, to) = all[index];
            AddEdge(from, to, edge =>
            {
                if (when is null)
                    edge.AsDefault();
                else
                    edge.When(when);
                edge.InCaseGroup(group).WithPriority(index);
                if (maxTraversals is { } limit)
                    edge.WithMaxTraversals(limit);
            });
        }
        return this;
    }

    /// <summary>
    /// Starts fluent edge chaining from a source node.
    /// </summary>
    public NodeChainBuilder From(string sourceNodeId)
    {
        return From([sourceNodeId]);
    }

    /// <summary>
    /// Starts fluent edge chaining from one or more source nodes.
    /// </summary>
    public NodeChainBuilder From(params string[] sourceNodeIds)
    {
        return new NodeChainBuilder(this, sourceNodeIds);
    }

    /// <summary>
    /// Adds an unconditional edge between two nodes.
    /// </summary>
    public GraphBuilder AddEdge(string from, string to)
    {
        return AddEdge(from, to, null);
    }

    /// <summary>
    /// Adds an edge or replaces an existing edge with the same source, target, and ports.
    /// Useful for DSLs that register a route before applying its final condition.
    /// </summary>
    public GraphBuilder AddOrReplaceEdge(
        string from,
        string to,
        Action<EdgeBuilder>? configure = null)
    {
        var builder = new EdgeBuilder(from, to);
        configure?.Invoke(builder);
        var edge = builder.Build();

        var index = _edges.FindIndex(existing =>
            string.Equals(existing.From, edge.From, StringComparison.Ordinal) &&
            string.Equals(existing.To, edge.To, StringComparison.Ordinal) &&
            existing.FromPort == edge.FromPort &&
            existing.ToPort == edge.ToPort);

        if (index >= 0)
        {
            _edges[index] = edge;
        }
        else
        {
            _edges.Add(edge);
        }

        return this;
    }

    // ========================================
    // Upstream State Conditions
    // ========================================

    /// <summary>
    /// Sets how the upstream nodes of <paramref name="targetNodeId"/> must have settled, on every edge into it.
    /// The edges keep their conditions; both must hold.
    /// </summary>
    /// <exception cref="InvalidOperationException">The node has no incoming edges, or one of them is a default edge.</exception>
    public GraphBuilder WithUpstream(string targetNodeId, UpstreamRule rule)
    {
        var incoming = _edges.Where(e => e.To == targetNodeId).ToList();
        if (incoming.Count == 0)
            throw new InvalidOperationException($"Node {targetNodeId} has no incoming edges");
        if (incoming.FirstOrDefault(e => e.IsDefault) is { } fallback)
            throw new InvalidOperationException(
                $"Cannot set an upstream rule on node {targetNodeId}: the edge {fallback.From} → {fallback.To} is a default edge.");

        for (var i = 0; i < _edges.Count; i++)
        {
            if (_edges[i].To == targetNodeId)
                _edges[i] = _edges[i] with { Upstream = rule };
        }

        return this;
    }

    /// <summary>
    /// Convenience: Execute if at least one upstream succeeded (parallel fallback).
    /// </summary>
    /// <param name="targetNodeId">Node ID to apply condition to</param>
    /// <returns>This builder for chaining</returns>
    public GraphBuilder RequireOneSuccess(string targetNodeId)
    {
        return WithUpstream(targetNodeId, UpstreamRule.OneSuccess);
    }

    /// <summary>
    /// Convenience: Execute when all upstreams completed (aggregation).
    /// </summary>
    /// <param name="targetNodeId">Node ID to apply condition to</param>
    /// <returns>This builder for chaining</returns>
    public GraphBuilder RequireAllDone(string targetNodeId)
    {
        return WithUpstream(targetNodeId, UpstreamRule.AllDone);
    }

    /// <summary>
    /// Convenience: Execute when all done AND at least one succeeded (partial success).
    /// </summary>
    /// <param name="targetNodeId">Node ID to apply condition to</param>
    /// <returns>This builder for chaining</returns>
    public GraphBuilder RequirePartialSuccess(string targetNodeId)
    {
        return WithUpstream(targetNodeId, UpstreamRule.AllDoneOneSuccess);
    }

    /// <summary>
    /// Builds the graph.
    /// </summary>
    public Abstractions.Graph.Graph Build()
    {
        var graph = BuildRuntimeGraph();
        HPD.Graph.Core.Validation.RecoveryValidation.Validate(graph);
        if (HasRuntimeOnlyState(graph))
        {
            return graph;
        }

        var compilerOptions = new GraphConfigCompilerOptions();
        foreach (var output in graph.Nodes.SelectMany(n => n.OutputContract?.Values ?? []))
        {
            if (output.RuntimeType is not null) compilerOptions.RegisterType(output.TypeName, output.RuntimeType);
            if (output.SchemaIdentity is not null && output.SchemaValidator is not null)
                compilerOptions.RegisterOutputSchema(output.SchemaIdentity, output.SchemaVersion!, output.SchemaValidator);
        }
        foreach (var type in graph.Nodes.SelectMany(n => n.RetryPolicy?.RetryableExceptions ?? []))
            compilerOptions.RegisterType(type.AssemblyQualifiedName!, type);
        RegisterInputSchemaTypes(graph, compilerOptions);

        var config = new GraphConfigExporter().Export(graph);
        return new GraphConfigCompiler(compilerOptions).Compile(config);
    }

    /// <summary>
    /// Builds a serializable graph configuration from the current builder state.
    /// </summary>
    public GraphConfig ToConfig()
        => new GraphConfigExporter().Export(BuildRuntimeGraph());

    // Draws the edges that Start leaves implied. Building again adds nothing.
    private void AddEndpointEdges()
    {
        bool Linked(string from, string to) => _edges.Any(edge => edge.From == from && edge.To == to);

        foreach (var start in _startNodeIds!)
        {
            if (!Linked(_entryNodeId, start))
                AddEdge(_entryNodeId, start);
        }

        var finishers = _nodes
            .Select(node => node.Id)
            .Where(id => id != _entryNodeId && id != _exitNodeId)
            .Where(id => !_edges.Any(edge => edge.From == id))
            .Concat(_outputNodeIds ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var id in finishers)
        {
            if (!Linked(id, _exitNodeId))
                AddEdge(id, _exitNodeId);
        }
    }

    private Abstractions.Graph.Graph BuildRuntimeGraph()
    {
        if (string.IsNullOrWhiteSpace(_name))
            throw new InvalidOperationException("Graph name is required. Call WithName() before Build().");

        // Ensure START and END nodes exist
        if (!_nodes.Any(n => n.Id == _entryNodeId))
        {
            AddStartNode(_entryNodeId);
        }

        if (!_nodes.Any(n => n.Id == _exitNodeId))
        {
            AddEndNode(_exitNodeId);
        }

        if (_autoSequentialEdges && _edges.Count == 0 && _startNodeIds is null)
        {
            AddAutoSequentialEdges();
        }

        if (_startNodeIds is not null)
        {
            AddEndpointEdges();
        }

        return new Abstractions.Graph.Graph
        {
            Id = _id!,
            Name = _name,
            Version = _version,
            OutputNodes = _outputNodeIds,
            Config = _settings,
            Nodes = _nodes,
            Edges = _edges,
            EntryNodeId = _entryNodeId,
            ExitNodeId = _exitNodeId,
            Metadata = _metadata,
            MaxIterations = _maxIterations,
            MaxParallelExecutions = _maxParallelExecutions,
            ExecutionTimeout = _executionTimeout,
            CloningPolicy = _cloningPolicy,
            IterationOptions = _iterationOptions
        };
    }

    private void LoadFromGraph(Abstractions.Graph.Graph graph)
    {
        _id = graph.Id;
        _name = graph.Name;
        _version = graph.Version;
        _entryNodeId = graph.EntryNodeId;
        _exitNodeId = graph.ExitNodeId;
        _maxIterations = graph.MaxIterations;
        _maxParallelExecutions = graph.MaxParallelExecutions;
        _executionTimeout = graph.ExecutionTimeout;
        _cloningPolicy = graph.CloningPolicy;
        _iterationOptions = graph.IterationOptions;

        _metadata.Clear();
        foreach (var (key, value) in graph.Metadata)
        {
            _metadata[key] = value;
        }

        _nodes.Clear();
        _nodes.AddRange(graph.Nodes);

        _edges.Clear();
        _edges.AddRange(graph.Edges);
    }

    private static bool HasRuntimeOnlyState(Abstractions.Graph.Graph graph)
    {
        return graph.Nodes.Any(node =>
                node.ErrorPolicy?.ShouldPropagate is not null ||
                HasRuntimeOnlySubGraph(node.SubGraph)) ||
            graph.Edges.Any(edge =>
                edge.Predicate is not null ||
                edge.RetryPolicy?.RetryCondition is not null);
    }

    private static bool HasRuntimeOnlySubGraph(Abstractions.Graph.Graph? graph)
        => graph is not null && HasRuntimeOnlyState(graph);

    private static void RegisterInputSchemaTypes(Abstractions.Graph.Graph graph, GraphConfigCompilerOptions compilerOptions)
    {
        foreach (var node in graph.Nodes)
        {
            if (node.InputSchemas is null)
            {
                continue;
            }

            foreach (var schema in node.InputSchemas.Values)
            {
                RegisterTypeAliases(compilerOptions, schema.Type);
                if (schema.Validator is IRuntimeEnumValidator enumValidator)
                {
                    RegisterTypeAliases(compilerOptions, enumValidator.EnumType);
                }
            }

            if (node.SubGraph is not null)
            {
                RegisterInputSchemaTypes(node.SubGraph, compilerOptions);
            }
        }
    }

    private static void RegisterTypeAliases(GraphConfigCompilerOptions compilerOptions, Type type)
    {
        if (!string.IsNullOrWhiteSpace(type.Name))
        {
            compilerOptions.RegisterType(type.Name, type);
        }

        if (!string.IsNullOrWhiteSpace(type.FullName))
        {
            compilerOptions.RegisterType(type.FullName, type);
        }

        if (!string.IsNullOrWhiteSpace(type.AssemblyQualifiedName))
        {
            compilerOptions.RegisterType(type.AssemblyQualifiedName, type);
        }
    }

    internal void AddBuiltEdge(Edge edge)
    {
        _edges.Add(edge);
    }

    private void AddAutoSequentialEdges()
    {
        var sequence = _nodes
            .Where(node => node.Id != _entryNodeId && node.Id != _exitNodeId)
            .ToList();

        if (sequence.Count == 0)
        {
            return;
        }

        var canAutoWire = sequence.All(node => node.Type == NodeType.Handler);
        if (!canAutoWire && !_autoSequentialEdgesExplicitlyConfigured)
        {
            return;
        }

        var previous = _entryNodeId;
        foreach (var node in sequence)
        {
            _edges.Add(new Edge { From = previous, To = node.Id });
            previous = node.Id;
        }

        _edges.Add(new Edge { From = previous, To = _exitNodeId });
    }

    /// <summary>
    /// Creates a simple linear graph from a sequence of handler names.
    /// </summary>
    public static Abstractions.Graph.Graph Linear(string graphName, params string[] handlerNames)
    {
        if (handlerNames == null || handlerNames.Length == 0)
            throw new ArgumentException("At least one handler name is required", nameof(handlerNames));

        var builder = new GraphBuilder()
            .WithName(graphName)
            .AddStartNode();

        string previousNodeId = "START";

        for (int i = 0; i < handlerNames.Length; i++)
        {
            var nodeId = $"node_{i + 1}";
            var handlerName = handlerNames[i];

            builder.AddHandlerNode(nodeId, handlerName, handlerName);
            builder.AddEdge(previousNodeId, nodeId);

            previousNodeId = nodeId;
        }

        builder.AddEndNode();
        builder.AddEdge(previousNodeId, "END");

        return builder.Build();
    }
}

/// <summary>
/// Builder for individual nodes.
/// </summary>
public class NodeBuilder
{
    private bool _recoveryOnly;
    private NodeOutputContract? _outputContract;
    public NodeBuilder AsRecoveryOnly() { _recoveryOnly = true; return this; }
    public NodeBuilder WithOutputContract(NodeOutputContract contract)
    { _outputContract = contract with { Values = contract.Values.Select(v => v with { }).ToArray() }; return this; }

    private readonly string _id;
    private readonly string _name;
    private readonly NodeType _type;
    private readonly string? _handlerName;
    private readonly Dictionary<string, object> _config = new();
    private TimeSpan? _timeout;
    private RetryPolicy? _retryPolicy;
    private readonly Dictionary<string, string> _metadata = new();
    private int? _maxExecutions;
    private NodeJoin _join;
    private Abstractions.Graph.Graph? _subGraph;
    private string? _subGraphRef;
    private Abstractions.Graph.Graph? _mapProcessor;
    private string? _mapProcessorRef;
    private string? _mapOver;
    private System.Text.Json.JsonElement? _mapItems;
    private int? _maxParallelMapTasks;
    private Abstractions.Graph.MapErrorMode? _mapErrorMode;
    private int? _maxInputBufferSize;
    private NodeReplayPolicy _replay;
    private ErrorPropagationPolicy? _errorPolicy;
    private Abstractions.Execution.NodeApproval? _approval;
    private string? _inputTemplate;
    private int _outputPortCount = 1;
    private Dictionary<string, Abstractions.Validation.InputSchema>? _inputSchemas;
    private Abstractions.Caching.CacheOptions? _cache;
    private ArtifactKey? _producesArtifact;
    private IReadOnlyList<ArtifactKey>? _requiresArtifacts;
    private PartitionDefinition? _partitions;
    private PartitionDependencyMapping? _partitionDependencies;
    private IReadOnlyList<string>? _artifactNamespace;

    internal NodeBuilder(string id, string name, NodeType type, string? handlerName)
    {
        _id = id;
        _name = name;
        _type = type;
        _handlerName = handlerName;
    }

    /// <summary>
    /// Adds a configuration key-value pair.
    /// </summary>
    public NodeBuilder WithConfig(string key, object value)
    {
        _config[key] = value;
        return this;
    }

    /// <summary>
    /// Replaces the node configuration with raw JSON.
    /// </summary>
    public NodeBuilder WithConfig(JsonElement config)
    {
        _config.Clear();
        _config["$value"] = config.Clone();
        return this;
    }

    /// <summary>
    /// Sets the node timeout.
    /// </summary>
    public NodeBuilder WithTimeout(TimeSpan timeout)
    {
        _timeout = timeout;
        return this;
    }

    /// <summary>
    /// Sets the retry policy.
    /// </summary>
    public NodeBuilder WithRetryPolicy(RetryPolicy policy)
    {
        policy.Validate();
        _retryPolicy = policy;
        return this;
    }

    /// <summary>
    /// Adds metadata.
    /// </summary>
    public NodeBuilder WithMetadata(string key, string value)
    {
        _metadata[key] = value;
        return this;
    }

    /// <summary>
    /// Sets the maximum execution count.
    /// </summary>
    public NodeBuilder WithMaxExecutions(int maxExecutions)
    {
        _maxExecutions = maxExecutions;
        return this;
    }

    /// <summary>Sets when the node runs given how its dependencies settled; see <see cref="NodeJoin"/>.</summary>
    public NodeBuilder WithJoin(NodeJoin join)
    {
        _join = join;
        return this;
    }

    /// <summary>Runs the node only when every node it depends on succeeded; see <see cref="NodeJoin.AllSucceeded"/>.</summary>
    public NodeBuilder JoinAllSucceeded() => WithJoin(NodeJoin.AllSucceeded);

    /// <summary>
    /// Sets the subgraph for SubGraph nodes.
    /// </summary>
    public NodeBuilder WithSubGraph(Abstractions.Graph.Graph subGraph)
    {
        _subGraph = subGraph;
        return this;
    }

    /// <summary>
    /// Writes what the node receives from other nodes' outputs: <c>"Review {{research}}"</c>. See
    /// <see cref="Orchestration.NodeTemplate"/>.
    /// </summary>
    public NodeBuilder WithInputTemplate(string template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        _inputTemplate = template;
        return this;
    }

    /// <summary>
    /// Makes this a map: <paramref name="each"/> runs once for every item of a list.
    /// </summary>
    /// <param name="over">
    /// The list: a field of the node before, <c>$nodes.id.field</c>, or <c>$input.field</c>.
    /// </param>
    /// <param name="maxParallel">How many items run at once; all of them when not set.</param>
    public NodeBuilder WithMap(
        Abstractions.Graph.Graph each,
        string? over = null,
        int? maxParallel = null,
        Abstractions.Graph.MapErrorMode? onError = null)
    {
        ArgumentNullException.ThrowIfNull(each);
        _mapProcessor = each;
        _mapOver = over;
        _maxParallelMapTasks = maxParallel;
        _mapErrorMode = onError;
        return this;
    }

    /// <summary>
    /// Makes this a map whose item graph is named by reference: the graph registered as <paramref name="each"/> in
    /// the orchestrator's graph registry runs once for every item. It is looked up when the run starts.
    /// </summary>
    public NodeBuilder WithMapRef(
        string each,
        string? over = null,
        int? maxParallel = null,
        Abstractions.Graph.MapErrorMode? onError = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(each);
        _mapProcessorRef = each;
        _mapOver = over;
        _maxParallelMapTasks = maxParallel;
        _mapErrorMode = onError;
        return this;
    }

    /// <summary>The list the map runs over, written in the graph (a JSON array), instead of one an earlier node produced.</summary>
    public NodeBuilder WithMapItems(System.Text.Json.JsonElement items)
    {
        _mapItems = items.Clone();
        return this;
    }

    /// <summary>
    /// Makes this sub-graph node run the graph registered as <paramref name="subGraphRef"/> in the orchestrator's graph
    /// registry. It is looked up when the run starts.
    /// </summary>
    public NodeBuilder WithSubGraphRef(string subGraphRef)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subGraphRef);
        _subGraphRef = subGraphRef;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of parallel executions for this node.
    /// </summary>
    public NodeBuilder WithMaxParallelExecutions(int maxParallelExecutions)
    {
        _maxInputBufferSize = maxParallelExecutions;
        return this;
    }

    /// <summary>
    /// Sets whether the node may run again when a resumed execution cannot tell whether its effect happened.
    /// </summary>
    public NodeBuilder WithReplay(NodeReplayPolicy replay)
    {
        _replay = replay;
        return this;
    }

    /// <summary>
    /// Sets the error propagation policy.
    /// </summary>
    public NodeBuilder WithErrorPolicy(ErrorPropagationPolicy policy)
    {
        _errorPolicy = policy;
        return this;
    }

    /// <summary>
    /// Needs an approval before the graph uses this node's outputs.
    /// </summary>
    public NodeBuilder RequiresApproval(
        string message = Abstractions.Execution.NodeApproval.DefaultMessage,
        TimeSpan? timeout = null,
        Abstractions.Execution.ApprovalTimeoutAction onTimeout = Abstractions.Execution.ApprovalTimeoutAction.Fail,
        Expression? when = null,
        string? description = null,
        bool autoApprove = false) =>
        RequiresApproval(new Abstractions.Execution.NodeApproval
        {
            Message = message,
            Timeout = timeout,
            OnTimeout = onTimeout,
            When = when,
            Description = description,
            AutoApprove = autoApprove
        });

    /// <summary>
    /// Needs an approval before the graph uses this node's outputs.
    /// </summary>
    public NodeBuilder RequiresApproval(Abstractions.Execution.NodeApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        _approval = approval;
        return this;
    }

    /// <summary>
    /// Sets the number of output ports for this node.
    /// Default: 1 (single output on port 0).
    /// Use for multi-output routing patterns (e.g., routers, splitters).
    /// </summary>
    public NodeBuilder WithOutputPorts(int portCount)
    {
        if (portCount < 1)
            throw new ArgumentOutOfRangeException(nameof(portCount), "Port count must be at least 1");
        _outputPortCount = portCount;
        return this;
    }

    /// <summary>
    /// Declares the artifact produced by this node.
    /// </summary>
    public NodeBuilder WithProducesArtifact(ArtifactKey artifactKey)
    {
        _producesArtifact = artifactKey ?? throw new ArgumentNullException(nameof(artifactKey));
        return this;
    }

    /// <summary>
    /// Declares artifact dependencies for this node.
    /// </summary>
    public NodeBuilder WithRequiresArtifacts(params ArtifactKey[] artifactKeys)
    {
        ArgumentNullException.ThrowIfNull(artifactKeys);
        _requiresArtifacts = artifactKeys.ToArray();
        return this;
    }

    /// <summary>
    /// Declares artifact dependencies for this node.
    /// </summary>
    public NodeBuilder WithRequiresArtifacts(IEnumerable<ArtifactKey> artifactKeys)
    {
        ArgumentNullException.ThrowIfNull(artifactKeys);
        _requiresArtifacts = artifactKeys.ToArray();
        return this;
    }

    /// <summary>
    /// Declares the partitions produced or consumed by this node.
    /// </summary>
    public NodeBuilder WithPartitions(PartitionDefinition partitions)
    {
        _partitions = partitions ?? throw new ArgumentNullException(nameof(partitions));
        return this;
    }

    /// <summary>
    /// Declares how output partitions map to required input partitions.
    /// </summary>
    public NodeBuilder WithPartitionDependencies(PartitionDependencyMapping partitionDependencies)
    {
        _partitionDependencies = partitionDependencies ?? throw new ArgumentNullException(nameof(partitionDependencies));
        return this;
    }

    /// <summary>
    /// Declares a namespace prefix for artifacts produced by this node or subgraph.
    /// </summary>
    public NodeBuilder WithArtifactNamespace(params string[] namespaceSegments)
    {
        ArgumentNullException.ThrowIfNull(namespaceSegments);
        _artifactNamespace = namespaceSegments.ToArray();
        return this;
    }

    /// <summary>
    /// Declares a namespace prefix for artifacts produced by this node or subgraph.
    /// </summary>
    public NodeBuilder WithArtifactNamespace(IEnumerable<string> namespaceSegments)
    {
        ArgumentNullException.ThrowIfNull(namespaceSegments);
        _artifactNamespace = namespaceSegments.ToArray();
        return this;
    }

    internal Node Build()
    {
        return new Node
        {
            RecoveryOnly = _recoveryOnly,
            OutputContract = _outputContract,
            Id = _id,
            Name = _name,
            Type = _type,
            HandlerName = _handlerName,
            Config = BuildConfig(),
            Timeout = _timeout,
            RetryPolicy = _retryPolicy,
            Metadata = _metadata,
            MaxExecutions = _maxExecutions,
            Join = _join,
            SubGraph = _subGraph,
            SubGraphRef = _subGraphRef,
            MapProcessorGraph = _mapProcessor,
            MapProcessorGraphRef = _mapProcessorRef,
            MapOver = _mapOver,
            MapItems = _mapItems,
            MaxParallelMapTasks = _maxParallelMapTasks,
            MapErrorMode = _mapErrorMode,
            MaxParallelExecutions = _maxInputBufferSize,
            Replay = _replay,
            ErrorPolicy = _errorPolicy,
            Approval = _approval,
            InputTemplate = _inputTemplate,
            OutputPortCount = _outputPortCount,
            InputSchemas = _inputSchemas,
            Cache = _cache,
            ProducesArtifact = _producesArtifact,
            RequiresArtifacts = _requiresArtifacts,
            Partitions = _partitions,
            PartitionDependencies = _partitionDependencies,
            ArtifactNamespace = _artifactNamespace
        };
    }

    private JsonElement? BuildConfig()
    {
        if (_config.Count == 0)
        {
            return null;
        }

        if (_config.Count == 1 &&
            _config.TryGetValue("$value", out var rawConfig) &&
            rawConfig is JsonElement rawElement)
        {
            return rawElement.Clone();
        }

        return GraphJsonValue.ToJsonElement(_config, "node config");
    }

    /// <summary>
    /// Adds an input schema for validation.
    /// </summary>
    public NodeBuilder WithInputSchema(string inputName, Abstractions.Validation.InputSchema schema)
    {
        _inputSchemas ??= new Dictionary<string, Abstractions.Validation.InputSchema>();
        _inputSchemas[inputName] = schema;
        return this;
    }

    /// <summary>
    /// Sets cache configuration for this node.
    /// </summary>
    public NodeBuilder WithCache(Abstractions.Caching.CacheOptions cache)
    {
        _cache = cache;
        return this;
    }
}

/// <summary>
/// Builder for individual edges.
/// </summary>
public class EdgeBuilder
{
    private readonly string _from;
    private readonly string _to;
    private Expression? _when;
    private UpstreamRule? _upstream;
    private bool _isDefault;
    private Func<EdgePredicateContext, bool>? _predicate;
    private readonly Dictionary<string, string> _metadata = new();
    private string? _caseGroup;
    private int? _maxTraversals;
    private bool _followUnchangedOutput;
    private int? _fromPort;
    private int? _toPort;
    private int? _priority;
    private Abstractions.Execution.CloningPolicy? _cloningPolicy;
    private TimeSpan? _delay;
    private EdgeRetryPolicy? _retryPolicy;

    internal EdgeBuilder(string from, string to)
    {
        _from = from;
        _to = to;
    }

    /// <summary>Follows the edge when <paramref name="condition"/>, an expression computing a boolean, holds.</summary>
    public EdgeBuilder When(Expression condition)
    {
        _when = condition ?? throw new ArgumentNullException(nameof(condition));
        return this;
    }

    /// <summary>Follows the edge only when the target's upstream nodes have settled as <paramref name="rule"/> says.</summary>
    public EdgeBuilder WithUpstream(UpstreamRule rule)
    {
        _upstream = rule;
        return this;
    }

    /// <summary>Makes the edge the fallback of its source port and case group.</summary>
    public EdgeBuilder AsDefault()
    {
        _isDefault = true;
        return this;
    }

    /// <summary>
    /// Sets a runtime-only predicate for this edge.
    /// Predicates are intentionally not serialized. Use When(Expression) for persisted graphs.
    /// </summary>
    public EdgeBuilder When(Func<EdgePredicateContext, bool> predicate)
    {
        _predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        return this;
    }

    /// <summary>
    /// Sets the source output port number (0-indexed).
    /// </summary>
    public EdgeBuilder FromPort(int portNumber)
    {
        if (portNumber < 0)
            throw new ArgumentOutOfRangeException(nameof(portNumber), "Port number must be non-negative");
        _fromPort = portNumber;
        return this;
    }

    /// <summary>
    /// Sets the destination input port number (0-indexed).
    /// Reserved for future multi-input support.
    /// </summary>
    public EdgeBuilder ToPort(int portNumber)
    {
        if (portNumber < 0)
            throw new ArgumentOutOfRangeException(nameof(portNumber), "Port number must be non-negative");
        _toPort = portNumber;
        return this;
    }

    /// <summary>
    /// Sets the priority for edge traversal ordering (lower = higher priority).
    /// Used to ensure deterministic lazy cloning behavior.
    /// </summary>
    public EdgeBuilder WithPriority(int priority)
    {
        if (priority < 0)
            throw new ArgumentOutOfRangeException(nameof(priority), "Priority must be non-negative");
        _priority = priority;
        return this;
    }

    /// <summary>
    /// Overrides the graph-level cloning policy for this specific edge.
    /// Use to optimize specific edges (e.g., NeverClone for read-only handlers).
    /// </summary>
    public EdgeBuilder WithCloningPolicy(Abstractions.Execution.CloningPolicy policy)
    {
        _cloningPolicy = policy;
        return this;
    }

    /// <summary>
    /// Sets a delay before traversing this edge.
    /// </summary>
    public EdgeBuilder WithDelay(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay), "Delay must be non-negative");
        _delay = delay;
        return this;
    }

    /// <summary>
    /// Sets an edge-level retry policy for this edge.
    /// </summary>
    public EdgeBuilder WithRetryPolicy(EdgeRetryPolicy retryPolicy)
    {
        _retryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
        return this;
    }

    /// <summary>
    /// Sets an edge-level retry policy using a retry interval.
    /// </summary>
    public EdgeBuilder RetryEvery(
        TimeSpan retryInterval,
        TimeSpan? maxWaitTime = null,
        int? maxRetries = null,
        EdgeRetryExhaustedBehavior exhaustedBehavior = EdgeRetryExhaustedBehavior.FailGraph,
        Func<IGraphContext, Task<bool>>? retryCondition = null)
    {
        if (retryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryInterval), "Retry interval must be positive");
        if (maxWaitTime.HasValue && maxWaitTime.Value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxWaitTime), "Max wait time must be positive");
        if (maxRetries.HasValue && maxRetries.Value <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetries), "Max retries must be positive");

        return WithRetryPolicy(new EdgeRetryPolicy
        {
            RetryInterval = retryInterval,
            MaxWaitTime = maxWaitTime,
            MaxRetries = maxRetries,
            ExhaustedBehavior = exhaustedBehavior,
            RetryCondition = retryCondition
        });
    }

    /// <summary>
    /// Sets an edge-level retry policy using a retry interval.
    /// </summary>
    public EdgeBuilder WithRetry(
        TimeSpan retryInterval,
        TimeSpan? maxWaitTime = null,
        int? maxRetries = null,
        EdgeRetryExhaustedBehavior exhaustedBehavior = EdgeRetryExhaustedBehavior.FailGraph,
        Func<IGraphContext, Task<bool>>? retryCondition = null)
    {
        return RetryEvery(retryInterval, maxWaitTime, maxRetries, exhaustedBehavior, retryCondition);
    }

    /// <summary>
    /// Adds metadata.
    /// </summary>
    public EdgeBuilder WithMetadata(string key, string value)
    {
        _metadata[key] = value;
        return this;
    }

    /// <summary>Makes this edge one of the ordered alternatives named by <paramref name="group"/>.</summary>
    public EdgeBuilder InCaseGroup(string group)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        _caseGroup = group;
        return this;
    }

    /// <summary>Lets one execution follow this edge at most <paramref name="count"/> times.</summary>
    public EdgeBuilder WithMaxTraversals(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        _maxTraversals = count;
        return this;
    }

    /// <summary>
    /// Follows this loop edge whenever its condition holds, even when its source's output is unchanged; see
    /// <see cref="Edge.FollowUnchangedOutput"/>.
    /// </summary>
    public EdgeBuilder FollowUnchangedOutput()
    {
        _followUnchangedOutput = true;
        return this;
    }

    internal Edge Build()
    {
        return new Edge
        {
            From = _from,
            To = _to,
            FromPort = _fromPort,
            ToPort = _toPort,
            Priority = _priority,
            CaseGroup = _caseGroup,
            MaxTraversals = _maxTraversals,
            FollowUnchangedOutput = _followUnchangedOutput,
            When = _when,
            Upstream = _upstream,
            IsDefault = _isDefault,
            Predicate = _predicate,
            CloningPolicy = _cloningPolicy,
            Delay = _delay,
            RetryPolicy = _retryPolicy,
            Metadata = _metadata
        };
    }
}

/// <summary>
/// Builder for fluent edges from one source node.
/// </summary>
public sealed class NodeChainBuilder
{
    private readonly GraphBuilder _graphBuilder;
    private readonly IReadOnlyList<string> _sourceNodeIds;
    private int? _sourcePort;

    internal NodeChainBuilder(GraphBuilder graphBuilder, IReadOnlyList<string> sourceNodeIds)
    {
        _graphBuilder = graphBuilder ?? throw new ArgumentNullException(nameof(graphBuilder));
        if (sourceNodeIds.Count == 0)
            throw new ArgumentException("At least one source node is required.", nameof(sourceNodeIds));
        if (sourceNodeIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Source node IDs cannot be empty.", nameof(sourceNodeIds));

        _sourceNodeIds = sourceNodeIds;
    }

    public NodeChainBuilder Port(int sourcePort)
    {
        if (sourcePort < 0)
            throw new ArgumentOutOfRangeException(nameof(sourcePort), "Port number must be non-negative");
        _sourcePort = sourcePort;
        return this;
    }

    public EdgeTargetBuilder To(string targetNodeId)
    {
        return To([targetNodeId]);
    }

    public EdgeTargetBuilder To(params string[] targetNodeIds)
    {
        if (targetNodeIds.Length == 0)
            throw new ArgumentException("At least one target node is required.", nameof(targetNodeIds));
        if (targetNodeIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Target node IDs cannot be empty.", nameof(targetNodeIds));

        var edges = new List<EdgeBuilder>();
        foreach (var sourceNodeId in _sourceNodeIds)
        {
            foreach (var targetNodeId in targetNodeIds)
            {
                var edge = new EdgeBuilder(sourceNodeId, targetNodeId);
                if (_sourcePort.HasValue)
                {
                    edge.FromPort(_sourcePort.Value);
                }

                edges.Add(edge);
            }
        }

        return new EdgeTargetBuilder(_graphBuilder, this, edges);
    }

    public FieldRouteBuilder RouteBy(string field)
    {
        return new FieldRouteBuilder(this, field);
    }

    public GraphBuilder Done()
    {
        return _graphBuilder;
    }
}

/// <summary>
/// Builder for configuring a fluent edge target.
/// </summary>
public sealed class EdgeTargetBuilder
{
    private readonly GraphBuilder _graphBuilder;
    private readonly NodeChainBuilder _chainBuilder;
    private readonly IReadOnlyList<EdgeBuilder> _edgeBuilders;
    private readonly IReadOnlyList<string> _targetNodeIds;
    private bool _committed;

    internal EdgeTargetBuilder(GraphBuilder graphBuilder, NodeChainBuilder chainBuilder, IReadOnlyList<EdgeBuilder> edgeBuilders)
    {
        _graphBuilder = graphBuilder;
        _chainBuilder = chainBuilder;
        _edgeBuilders = edgeBuilders;
        _targetNodeIds = edgeBuilders
            .Select(edgeBuilder => edgeBuilder.Build().To)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public EdgeTargetBuilder ToPort(int targetPort)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.ToPort(targetPort);
        }
        return this;
    }

    // Each of these writes one operator over a field of the source's outputs; When(Expression) writes any expression.

    public EdgeTargetBuilder WhenEquals(string field, object? value) =>
        value is null ? On(ExpressionOperators.IsNull, field) : On(ExpressionOperators.Equals, field, value);

    public EdgeTargetBuilder WhenNotEquals(string field, object? value) =>
        value is null ? On(ExpressionOperators.Exists, field) : On(ExpressionOperators.NotEquals, field, value);

    public EdgeTargetBuilder WhenGreaterThan(string field, IComparable value) => On(ExpressionOperators.Gt, field, value);

    public EdgeTargetBuilder WhenGreaterThanOrEqual(string field, IComparable value) => On(ExpressionOperators.Gte, field, value);

    public EdgeTargetBuilder WhenLessThan(string field, IComparable value) => On(ExpressionOperators.Lt, field, value);

    public EdgeTargetBuilder WhenLessThanOrEqual(string field, IComparable value) => On(ExpressionOperators.Lte, field, value);

    public EdgeTargetBuilder WhenContains(string field, object value) => On(ExpressionOperators.Contains, field, value);

    public EdgeTargetBuilder WhenContainsAny(string field, params object[] values) =>
        On(ExpressionOperators.ContainsAny, field, (object)values);

    public EdgeTargetBuilder WhenContainsAll(string field, params object[] values) =>
        On(ExpressionOperators.ContainsAll, field, (object)values);

    public EdgeTargetBuilder WhenStartsWith(string field, string value, bool ignoreCase = false) =>
        On(ExpressionOperators.StartsWith, field, value, ignoreCase);

    public EdgeTargetBuilder WhenEndsWith(string field, string value, bool ignoreCase = false) =>
        On(ExpressionOperators.EndsWith, field, value, ignoreCase);

    public EdgeTargetBuilder WhenMatchesRegex(string field, string pattern) => On(ExpressionOperators.Matches, field, pattern);

    public EdgeTargetBuilder WhenExists(string field) => On(ExpressionOperators.Exists, field);

    public EdgeTargetBuilder WhenNotExists(string field) => On(ExpressionOperators.NotExists, field);

    public EdgeTargetBuilder WhenEmpty(string field) => On(ExpressionOperators.IsEmpty, field);

    public EdgeTargetBuilder WhenNotEmpty(string field) => On(ExpressionOperators.IsNotEmpty, field);

    /// <summary>Follows these edges when <paramref name="condition"/>, an expression computing a boolean, holds.</summary>
    public EdgeTargetBuilder When(Expression condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        foreach (var edgeBuilder in _edgeBuilders)
            edgeBuilder.When(condition);
        return this;
    }

    /// <summary>
    /// Sets a runtime-only predicate for this edge.
    /// Predicates are intentionally not serialized. Use declarative condition helpers for persisted graphs.
    /// </summary>
    public EdgeTargetBuilder When(Func<EdgePredicateContext, bool> predicate)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.When(predicate);
        }

        return this;
    }

    public EdgeTargetBuilder AsDefault()
    {
        foreach (var edgeBuilder in _edgeBuilders)
            edgeBuilder.AsDefault();
        return this;
    }

    public EdgeTargetBuilder WithDelay(TimeSpan delay)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.WithDelay(delay);
        }
        return this;
    }

    public EdgeTargetBuilder WithRetryPolicy(EdgeRetryPolicy retryPolicy)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.WithRetryPolicy(retryPolicy);
        }
        return this;
    }

    public EdgeTargetBuilder RetryEvery(
        TimeSpan retryInterval,
        TimeSpan? maxWaitTime = null,
        int? maxRetries = null,
        EdgeRetryExhaustedBehavior exhaustedBehavior = EdgeRetryExhaustedBehavior.FailGraph,
        Func<IGraphContext, Task<bool>>? retryCondition = null)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.RetryEvery(retryInterval, maxWaitTime, maxRetries, exhaustedBehavior, retryCondition);
        }
        return this;
    }

    public EdgeTargetBuilder WithRetry(
        TimeSpan retryInterval,
        TimeSpan? maxWaitTime = null,
        int? maxRetries = null,
        EdgeRetryExhaustedBehavior exhaustedBehavior = EdgeRetryExhaustedBehavior.FailGraph,
        Func<IGraphContext, Task<bool>>? retryCondition = null)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.WithRetry(retryInterval, maxWaitTime, maxRetries, exhaustedBehavior, retryCondition);
        }
        return this;
    }

    public EdgeTargetBuilder WithPriority(int priority)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.WithPriority(priority);
        }
        return this;
    }

    public EdgeTargetBuilder WithCloningPolicy(Abstractions.Execution.CloningPolicy policy)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.WithCloningPolicy(policy);
        }
        return this;
    }

    public EdgeTargetBuilder WithMetadata(string key, string value)
    {
        foreach (var edgeBuilder in _edgeBuilders)
        {
            edgeBuilder.WithMetadata(key, value);
        }
        return this;
    }

    public NodeChainBuilder And()
    {
        Commit();
        return _chainBuilder;
    }

    /// <summary>Finishes these edges and starts others from <paramref name="sourceNodeIds"/>.</summary>
    public NodeChainBuilder From(params string[] sourceNodeIds)
    {
        Commit();
        return _graphBuilder.From(sourceNodeIds);
    }

    public EdgeTargetBuilder WhenIn(string field, params object[] values) => On(ExpressionOperators.In, field, (object)values);

    public EdgeTargetBuilder WhenNotIn(string field, params object[] values) => On(ExpressionOperators.NotIn, field, (object)values);

    public EdgeTargetBuilder WhenTrue(string field) => On(ExpressionOperators.IsTrue, field);

    public EdgeTargetBuilder WhenFalse(string field) => On(ExpressionOperators.IsFalse, field);

    /// <summary>Follows these edges when no other conditional edge from the node is followed.</summary>
    public EdgeTargetBuilder Otherwise() => AsDefault();

    /// <summary>Follows these edges only when the targets' upstream nodes have settled as <paramref name="rule"/> says.</summary>
    public EdgeTargetBuilder WithUpstream(UpstreamRule rule)
    {
        foreach (var edgeBuilder in _edgeBuilders)
            edgeBuilder.WithUpstream(rule);
        return this;
    }

    public EdgeTargetBuilder To(string nextTargetNodeId)
    {
        Commit();
        return ContinueFromTargets().To(nextTargetNodeId);
    }

    public EdgeTargetBuilder To(params string[] nextTargetNodeIds)
    {
        Commit();
        return ContinueFromTargets().To(nextTargetNodeIds);
    }

    public GraphBuilder Done()
    {
        Commit();
        return _graphBuilder;
    }

    private static readonly JsonElement IgnoreCaseOption = JsonDocument.Parse("""{"ignoreCase": true}""").RootElement.Clone();

    private EdgeTargetBuilder On(string op, string field, object? value = null, bool ignoreCase = false)
    {
        if (string.IsNullOrWhiteSpace(field))
            throw new ArgumentException("Field is required.", nameof(field));
        var descriptor = ExpressionOperators.Descriptor(op)!;
        var arguments = new List<Expression> { Expression.Path(field) };
        if (descriptor.MinArity > 1)
            arguments.Add(Expression.Constant(value));
        return When(new OperatorExpression(op, arguments, ignoreCase ? IgnoreCaseOption : null));
    }

    private void Commit()
    {
        if (_committed)
        {
            return;
        }

        foreach (var edgeBuilder in _edgeBuilders)
        {
            _graphBuilder.AddBuiltEdge(edgeBuilder.Build());
        }
        _committed = true;
    }

    private NodeChainBuilder ContinueFromTargets()
    {
        return new NodeChainBuilder(_graphBuilder, _targetNodeIds);
    }
}

/// <summary>
/// Builder for routing one or more source nodes to targets by a source output field.
/// </summary>
public sealed class FieldRouteBuilder
{
    private readonly NodeChainBuilder _chainBuilder;
    private readonly string _field;

    internal FieldRouteBuilder(NodeChainBuilder chainBuilder, string field)
    {
        _chainBuilder = chainBuilder;
        if (string.IsNullOrWhiteSpace(field))
            throw new ArgumentException("Field is required.", nameof(field));
        _field = field;
    }

    public FieldRouteBuilder When(object? value, params string[] targetNodeIds)
    {
        _chainBuilder.To(targetNodeIds).WhenEquals(_field, value).Done();
        return this;
    }

    public FieldRouteBuilder WhenAny(IEnumerable<object?> values, params string[] targetNodeIds)
    {
        ArgumentNullException.ThrowIfNull(values);
        _chainBuilder.To(targetNodeIds).WhenIn(_field, values.ToArray()!).Done();
        return this;
    }

    public FieldRouteBuilder Default(params string[] targetNodeIds)
    {
        _chainBuilder.To(targetNodeIds).AsDefault().Done();
        return this;
    }

    public NodeChainBuilder And()
    {
        return _chainBuilder;
    }

    public GraphBuilder Done()
    {
        return _chainBuilder.Done();
    }
}
