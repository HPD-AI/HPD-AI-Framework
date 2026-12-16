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
/// all nodes, and for the workflow and the node. The six layers fold with <see cref="AgentRunConfig.Layer"/>, so a node and a
/// subagent given the same layers resolve the same: each setting combines by its own rule (a sandbox denial is kept, tool
/// permission overrides append) and a layer that would loosen a narrowing setting is an error naming the item and the layer.
/// A node's <c>resets</c> return settings to the node agent's definition, whatever the workflow-wide settings gave.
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
    AgentClientInheritance? ClientInheritance,
    string Name);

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
        var position = -1;
        foreach (var entry in (features ?? []).OfType<WorkflowRunConfig>())
        {
            position++;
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
                AgentRunConfig.Layer(entry), entry.SubAgents?.ToArray(), entry.ClientInheritance, $"workflowRunConfigs[{position}]");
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
                LayerInheritance(layers),
                $"node '{node}'");
        }

        return new WorkflowRunSettings(nodes, features?.ToArray());
    }

    // The layers fold in order, so a family a more specific entry gives replaces the one beneath it, in either direction.
    private static AgentClientInheritance? LayerInheritance(IReadOnlyList<NodeRunSettings> entries)
    {
        AgentClientInheritance? result = null;
        string? below = null;
        foreach (var entry in entries)
        {
            if (entry.ClientInheritance is not { } inheritance)
                continue;
            result = result is null ? inheritance : AgentClientInheritance.Layer(result, inheritance, below!, entry.Name, "clientInheritance");
            below = below is null ? entry.Name : $"the run configs before {entry.Name}";
        }

        return result;
    }

    // Definition, workflow settings for all nodes, the node, then the entries: one fold, so every setting combines by its own rule.
    private static AgentRunConfig LayerNodeRunConfig(
        AgentRunConfig? workflow,
        AgentRunConfig? node,
        IReadOnlyList<NodeRunSettings> entries) =>
        AgentRunConfig.LayerInto(
            new AgentRunConfig(),
            composition: null,
            ["the workflow's run config for all nodes", "the node's run config", .. entries.Select(entry => entry.Name)],
            [workflow, node, .. entries.Select(entry => entry.Config)]);
}
