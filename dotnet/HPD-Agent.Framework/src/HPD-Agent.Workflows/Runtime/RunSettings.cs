using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using HPD.Agent.Providers;

namespace HPD.Agent.Workflows;

/// <summary>Which nodes a <see cref="WorkflowRunConfig"/> applies to.</summary>
public sealed record WorkflowTarget
{
    private WorkflowTarget(string? nodeId) => NodeId = nodeId;

    /// <summary>Every agent node.</summary>
    public static WorkflowTarget All { get; } = new((string?)null);

    /// <summary>The node this applies to; null for every node.</summary>
    public string? NodeId { get; }

    public static WorkflowTarget Node(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        return new WorkflowTarget(nodeId);
    }
}

/// <summary>Which workflows a <see cref="WorkflowRunConfig"/> applies to.</summary>
public sealed record WorkflowSelector
{
    private WorkflowSelector(string? id, Type? harness, string? member) => (Id, Harness, Member) = (id, harness, member);

    /// <summary>Every workflow the run reaches.</summary>
    public static WorkflowSelector All { get; } = new(null, null, null);

    /// <summary>The registered workflow's id, when this selects one by id.</summary>
    public string? Id { get; }

    /// <summary>The tool harness that declares the workflow, when this selects a declaration.</summary>
    public Type? Harness { get; }

    /// <summary>The <c>[Workflow]</c> method of <see cref="Harness"/>.</summary>
    public string? Member { get; }

    /// <summary>A workflow registered with the runtime.</summary>
    public static WorkflowSelector Registered(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new WorkflowSelector(id, null, null);
    }

    /// <summary>The workflow a tool harness declares, named by its method: <c>nameof(Harness.Method)</c>.</summary>
    public static WorkflowSelector Declared<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] THarness>(
        string memberName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memberName);
        var declared = typeof(THarness)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(method => method.Name == memberName)
            .Any(method => method.GetCustomAttributesData().Any(attribute =>
                attribute.AttributeType == typeof(WorkflowAttribute) ||
                (attribute.AttributeType.IsGenericType &&
                 attribute.AttributeType.GetGenericTypeDefinition() == typeof(WorkflowAttribute<>))));
        return declared
            ? new WorkflowSelector(null, typeof(THarness), memberName)
            : throw new ArgumentException(
                $"'{typeof(THarness).Name}' has no [Workflow] method named '{memberName}'.", nameof(memberName));
    }

    internal static WorkflowSelector Declaration(Type harness, string member) => new(null, harness, member);
}

/// <summary>
/// Run settings for the agents inside workflows. Give them to <c>RunWorkflowAsync</c>, or, for workflows an agent
/// calls as tools, to a normal run in <see cref="AgentRunConfig.FeatureRunConfigs"/>.
/// </summary>
/// <remarks>
/// Settings stack, and the later one wins: the agent's definition, the workflow's settings for all nodes, the node's
/// settings, then the entries: for all workflows and all nodes, for all workflows and the node, for the workflow and
/// all nodes, and for the workflow and the node. See <see cref="AgentRunConfig.Layer"/> for how two layers combine.
/// Workflow run entries preserve an existing sandbox denial and accumulate tool permission overrides.
/// The caller's own run settings do not reach a workflow's agents; only these entries do.
/// </remarks>
public sealed class WorkflowRunConfig : AgentRunConfig, IAgentFeatureRunConfig
{
    /// <summary>
    /// Reads entries written as a run is saved and sent over HTTP:
    /// <c>[{ "node": "write", "run": { ... run config ... } }]</c>.
    /// </summary>
    public static IReadOnlyList<WorkflowRunConfig> Read(
        System.Text.Json.JsonElement entries,
        ProviderComposition? providers = null) =>
        RunConfigData.Read(entries.GetRawText(), providers);

    public WorkflowSelector Workflow { get; set; } = WorkflowSelector.All;

    public WorkflowTarget Target { get; set; } = WorkflowTarget.All;

    /// <summary>
    /// Settings for the subagents of the targeted nodes' agents. The most specific entry that has a list wins. An entry
    /// for all nodes can only target all subagents, unless every agent declares the one it names.
    /// </summary>
    public IReadOnlyList<SubAgentRunConfig>? SubAgents { get; set; }

    /// <summary>
    /// How the targeted nodes' agents borrow clients from the agent that called the workflow as a tool. By default an
    /// agent borrows a client it has none of. The most specific entry that sets this wins. A workflow run by name has
    /// no calling agent, so there is nothing to borrow.
    /// </summary>
    public AgentClientInheritance? ClientInheritance { get; set; }
}

/// <summary>What one run's entries say about one node.</summary>
internal sealed record NodeRunSettings(
    AgentRunConfig Config,
    IReadOnlyList<SubAgentRunConfig>? SubAgents,
    AgentClientInheritance? ClientInheritance);

/// <summary>The run settings of one workflow run, resolved for each node when it starts.</summary>
/// <param name="Inherited">The entries as given, which workflows called from inside this one read too.</param>
internal sealed record WorkflowRunSettings(
    IReadOnlyDictionary<string, NodeRunSettings> Nodes,
    IReadOnlyList<IAgentFeatureRunConfig>? Inherited)
{
    /// <param name="selectors">The selectors that mean this workflow.</param>
    /// <param name="direct">
    /// Whether the workflow was run by name, so that an entry for all workflows naming a node must name one of its.
    /// </param>
    public static WorkflowRunSettings Capture(
        CompiledWorkflow workflow,
        IReadOnlyList<IAgentFeatureRunConfig>? features,
        IReadOnlyCollection<WorkflowSelector> selectors,
        IReadOnlySet<string> registered,
        bool direct)
    {
        var entries = new Dictionary<(bool Named, string? Node), NodeRunSettings>();
        foreach (var entry in (features ?? []).OfType<WorkflowRunConfig>())
        {
            if (entry.Workflow.Id is { } id && !registered.Contains(id))
                throw new ArgumentException($"A run config names workflow '{id}', which is not registered.");
            var named = entry.Workflow != WorkflowSelector.All;
            if (named && !selectors.Contains(entry.Workflow))
                continue;
            if (entry.Target.NodeId is { } nodeId && !workflow.Agents.ContainsKey(nodeId))
            {
                if (named || direct)
                    throw new ArgumentException($"Workflow '{workflow.Id}' has no agent node '{nodeId}'.");
                continue;
            }

            var settings = new NodeRunSettings(
                AgentRunConfig.Layer(entry), entry.SubAgents?.ToArray(), entry.ClientInheritance);
            if (!entries.TryAdd((named, entry.Target.NodeId), settings))
            {
                throw new ArgumentException(
                    $"Two run configs apply to {entry.Target.NodeId ?? "all nodes"} of workflow '{workflow.Id}'.");
            }
        }

        var nodes = new Dictionary<string, NodeRunSettings>(StringComparer.Ordinal);
        foreach (var (node, plan) in workflow.Agents)
        {
            var layers = new[] { (false, (string?)null), (false, node), (true, null), (true, node) }
                .Where(entries.ContainsKey)
                .Select(key => entries[key])
                .ToList();
            nodes[node] = new NodeRunSettings(
                LayerNodeRunConfig(workflow.Run, plan.Run, layers),
                layers.Select(layer => layer.SubAgents).LastOrDefault(subAgents => subAgents is not null),
                layers.Select(layer => layer.ClientInheritance).LastOrDefault(inheritance => inheritance is not null));
        }

        return new WorkflowRunSettings(nodes, features?.ToArray());
    }

    private static AgentRunConfig LayerNodeRunConfig(
        AgentRunConfig? workflow,
        AgentRunConfig? node,
        IReadOnlyList<NodeRunSettings> entries)
    {
        var defaults = AgentRunConfig.Layer(workflow, node);
        var overrides = AgentRunConfig.Layer([.. entries.Select(entry => entry.Config)]);
        var config = AgentRunConfig.Layer(workflow, node, overrides);
        var security = defaults.EffectiveSecurity();
        foreach (var entry in entries)
        {
            // Every entry that assigns security merges, auto-approval included: an entry's approval policy wins, but
            // it never lifts a sandbox denial or drops the permission overrides beneath it.
            if (entry.Config.Security is null)
                continue;

            var next = entry.Config.EffectiveSecurity();
            security = next with
            {
                Sandbox = security.Sandbox.Escape == AgentSandboxEscapePolicy.Deny ? security.Sandbox : next.Sandbox,
                PermissionOverrides = next.PermissionOverrides.Length > 0
                    ? security.PermissionOverrides.AddRange(next.PermissionOverrides)
                    : security.PermissionOverrides
            };
            config.Security = AgentSecuritySettingsOverrides.FromDefinition(security);
        }

        return config;
    }
}
