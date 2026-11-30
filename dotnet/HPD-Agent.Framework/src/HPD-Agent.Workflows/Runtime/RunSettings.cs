using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Providers;

namespace HPD.Agent.Workflows;

/// <summary>
/// The run settings a workflow can carry in its file: which model, how it generates, and extra instructions. Settings
/// that grant access, such as security or a workspace, can only be given in code when the workflow is run, with
/// <see cref="WorkflowRunConfig"/>, so that whoever writes a workflow cannot loosen them.
/// </summary>
public sealed record AgentRunSettings
{
    /// <summary>A provider the application has configured.</summary>
    public string? Provider { get; init; }

    public string? Model { get; init; }

    public double? Temperature { get; init; }

    public double? TopP { get; init; }

    public int? TopK { get; init; }

    public int? MaxOutputTokens { get; init; }

    public double? FrequencyPenalty { get; init; }

    public double? PresencePenalty { get; init; }

    public long? Seed { get; init; }

    public IReadOnlyList<string>? StopSequences { get; init; }

    /// <summary>Appended to the agent's instructions.</summary>
    public string? Instructions { get; init; }

    internal AgentRunConfig ToRunConfig()
    {
        var config = new AgentRunConfig();
        if (Instructions is not null)
            config.SystemInstructions = new SystemInstructionsRunConfig { Append = Instructions };
        if (Provider is null && Model is null && Temperature is null && TopP is null && TopK is null &&
            MaxOutputTokens is null && FrequencyPenalty is null && PresencePenalty is null && Seed is null &&
            StopSequences is null)
            return config;
        config.Clients.Chat = new ChatClientConfig
        {
            Provider = Provider is null ? null : new ProviderReference { Key = Provider },
            ModelName = Model,
            Temperature = Temperature,
            TopP = TopP,
            TopK = TopK,
            MaxOutputTokens = MaxOutputTokens,
            FrequencyPenalty = FrequencyPenalty,
            PresencePenalty = PresencePenalty,
            Seed = Seed,
            StopSequences = StopSequences
        };
        return config;
    }

    internal JsonObject ToJson()
    {
        var json = new JsonObject();
        void Add(string name, JsonNode? value)
        {
            if (value is not null)
                json[name] = value;
        }

        Add("provider", Provider);
        Add("model", Model);
        Add("temperature", Temperature);
        Add("topP", TopP);
        Add("topK", TopK);
        Add("maxOutputTokens", MaxOutputTokens);
        Add("frequencyPenalty", FrequencyPenalty);
        Add("presencePenalty", PresencePenalty);
        Add("seed", Seed);
        Add("stopSequences", StopSequences is null
            ? null
            : new JsonArray([.. StopSequences.Select(value => (JsonNode?)JsonValue.Create(value))]));
        Add("instructions", Instructions);
        return json;
    }

    internal static bool TryRead(JsonElement element, out AgentRunSettings settings, out string error)
    {
        settings = new AgentRunSettings();
        error = string.Empty;
        if (element.ValueKind != JsonValueKind.Object)
        {
            error = "run settings must be an object.";
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            var value = property.Value;
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            double? number = value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
            long? whole = value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed) ? parsed : null;
            int? small = whole is >= int.MinValue and <= int.MaxValue ? (int)whole.Value : null;
            AgentRunSettings? next = property.Name switch
            {
                "provider" when text is not null => settings with { Provider = text },
                "model" when text is not null => settings with { Model = text },
                "instructions" when text is not null => settings with { Instructions = text },
                "temperature" when number is not null => settings with { Temperature = number },
                "topP" when number is not null => settings with { TopP = number },
                "frequencyPenalty" when number is not null => settings with { FrequencyPenalty = number },
                "presencePenalty" when number is not null => settings with { PresencePenalty = number },
                "topK" when small is not null => settings with { TopK = small },
                "maxOutputTokens" when small is not null => settings with { MaxOutputTokens = small },
                "seed" when whole is not null => settings with { Seed = whole },
                "stopSequences" when value.ValueKind == JsonValueKind.Array &&
                    value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) =>
                    settings with { StopSequences = value.EnumerateArray().Select(item => item.GetString()!).ToList() },
                _ => null
            };
            if (next is null)
            {
                error = $"'{property.Name}' cannot be set in a workflow's run settings, or has the wrong kind of value.";
                return false;
            }

            settings = next;
        }

        return true;
    }
}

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
/// The caller's own run settings do not reach a workflow's agents; only these entries do.
/// </remarks>
public sealed class WorkflowRunConfig : AgentRunConfig, IAgentFeatureRunConfig
{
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
        foreach (var node in workflow.Agents.Keys)
        {
            var layers = new[] { (false, (string?)null), (false, node), (true, null), (true, node) }
                .Where(entries.ContainsKey)
                .Select(key => entries[key])
                .ToList();
            nodes[node] = new NodeRunSettings(
                AgentRunConfig.Layer([.. layers.Select(layer => layer.Config)]),
                layers.Select(layer => layer.SubAgents).LastOrDefault(subAgents => subAgents is not null),
                layers.Select(layer => layer.ClientInheritance).LastOrDefault(inheritance => inheritance is not null));
        }

        return new WorkflowRunSettings(nodes, features?.ToArray());
    }
}
