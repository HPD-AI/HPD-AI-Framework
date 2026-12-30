using System.Text.Json;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Graph.Abstractions.Config;

/// <summary>
/// Serializable graph definition used for persistence, APIs, and workflow builders.
/// Runtime execution still uses Graph/Node/Edge.
/// </summary>
public sealed record GraphConfig
{
    public string SchemaVersion { get; init; } = "2.1";
    public required string GraphId { get; init; }
    public string GraphVersion { get; init; } = "1.0.0";
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string EntryNodeId { get; init; } = "START";
    public string ExitNodeId { get; init; } = "END";
    public int? MaxIterations { get; init; }
    public int? MaxParallelExecutions { get; init; }

    /// <summary>The nodes whose outputs are the graph's result, when it names them.</summary>
    public IReadOnlyList<string>? OutputNodes { get; init; }

    /// <summary>
    /// Settings that belong to whatever runs the graph. HPD-Graph keeps them as written and gives them no meaning.
    /// </summary>
    public JsonElement? Config { get; init; }
    public TimeSpan? ExecutionTimeout { get; init; }
    public IterationOptionsConfig? IterationOptions { get; init; }
    public CloningPolicyConfig? CloningPolicy { get; init; }

    /// <summary>The bounds on each of the graph's expressions. Null keeps <see cref="ExpressionLimits.Default"/>.</summary>
    public ExpressionLimits? ExpressionLimits { get; init; }
    public IReadOnlyDictionary<string, NodeConfig> Nodes { get; init; } = new Dictionary<string, NodeConfig>();
    public IReadOnlyList<EdgeConfig> Edges { get; init; } = Array.Empty<EdgeConfig>();
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public sealed record NodeConfig
{
    public bool RecoveryOnly { get; init; }
    public HPD.Graph.Abstractions.Graph.NodeOutputContract? OutputContract { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required NodeKindConfig Type { get; init; }
    public string? HandlerName { get; init; }
    public JsonElement? Config { get; init; }
    public TimeSpan? Timeout { get; init; }
    public RetryPolicyConfig? RetryPolicy { get; init; }
    public ErrorPropagationPolicyConfig? ErrorPolicy { get; init; }
    public NodeApprovalConfig? Approval { get; init; }
    public string? InputTemplate { get; init; }
    public int? MaxExecutions { get; init; }
    /// <summary>See <see cref="HPD.Graph.Abstractions.Graph.Node.Join"/>.</summary>
    public HPD.Graph.Abstractions.Graph.NodeJoin Join { get; init; }
    public int? MaxParallelExecutions { get; init; }
    public HPD.Graph.Abstractions.Graph.NodeReplayPolicy Replay { get; init; }
    public int OutputPortCount { get; init; } = 1;
    public string? SubGraphRef { get; init; }
    public GraphConfig? SubGraph { get; init; }
    public GraphConfig? MapProcessorGraph { get; init; }
    public string? MapProcessorGraphRef { get; init; }
    public int? MaxParallelMapTasks { get; init; }
    public string? MapInputChannel { get; init; }
    public string? MapOver { get; init; }
    /// <summary>See <see cref="HPD.Graph.Abstractions.Graph.Node.MapItems"/>.</summary>
    public System.Text.Json.JsonElement? MapItems { get; init; }
    public string? MapOutputChannel { get; init; }
    public MapErrorModeConfig? MapErrorMode { get; init; }
    public string? MapItemType { get; init; }
    public string? MapResultType { get; init; }
    public IReadOnlyDictionary<string, GraphConfig>? MapProcessorGraphs { get; init; }
    public string? MapRouterName { get; init; }
    public GraphConfig? MapDefaultGraph { get; init; }
    public ArtifactDependencyConfig? Artifacts { get; init; }
    public PartitionDefinitionConfig? Partitions { get; init; }
    public PartitionDependencyConfig? PartitionDependencies { get; init; }
    public CacheOptionsConfig? Cache { get; init; }
    public IReadOnlyList<string>? ArtifactNamespace { get; init; }
    public IReadOnlyDictionary<string, InputSchemaConfig>? InputSchemas { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public enum MapErrorModeConfig
{
    FailFast,
    ContinueWithNulls,
    ContinueOmitFailures
}

public sealed record EdgeConfig
{
    public required string From { get; init; }
    public required string To { get; init; }
    public int? FromPort { get; init; }
    public int? ToPort { get; init; }
    public int? Priority { get; init; }

    /// <summary>See <see cref="HPD.Graph.Abstractions.Graph.Edge.CaseGroup"/>.</summary>
    public string? CaseGroup { get; init; }

    /// <summary>See <see cref="HPD.Graph.Abstractions.Graph.Edge.MaxTraversals"/>.</summary>
    public int? MaxTraversals { get; init; }

    /// <summary>See <see cref="HPD.Graph.Abstractions.Graph.Edge.FollowUnchangedOutput"/>.</summary>
    public bool FollowUnchangedOutput { get; init; }

    /// <summary>See <see cref="Edge.When"/>.</summary>
    public Expression? When { get; init; }

    /// <summary>See <see cref="Edge.Upstream"/>.</summary>
    public UpstreamRule? Upstream { get; init; }

    /// <summary>See <see cref="Edge.IsDefault"/>.</summary>
    public bool IsDefault { get; init; }
    public TimeSpan? Delay { get; init; }
    public EdgeRetryPolicyConfig? RetryPolicy { get; init; }
    public CloningPolicyConfig? CloningPolicy { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public enum NodeKindConfig
{
    Start,
    End,
    Handler,
    Router,
    SubGraph,
    Map
}

/// <summary>The saved form of a <see cref="HPD.Graph.Abstractions.Execution.NodeApproval"/>.</summary>
public sealed record NodeApprovalConfig
{
    public string? Message { get; init; }
    public string? Description { get; init; }
    public Expression? When { get; init; }
    public TimeSpan? Timeout { get; init; }
    public HPD.Graph.Abstractions.Execution.ApprovalTimeoutAction OnTimeout { get; init; }
    /// <summary>See <see cref="HPD.Graph.Abstractions.Execution.NodeApproval.AutoApprove"/>.</summary>
    public bool AutoApprove { get; init; }
}
