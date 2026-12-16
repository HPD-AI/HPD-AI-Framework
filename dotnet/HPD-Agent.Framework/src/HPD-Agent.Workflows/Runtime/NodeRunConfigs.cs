using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Graph.Core.Builders;

namespace HPD.Agent.Workflows;

/// <summary>What a workflow built in code gives one node, or every node, as the objects it was given.</summary>
internal sealed record NodeCode
{
    public AgentRunConfig? Run { get; init; }

    public IReadOnlyList<SubAgentRunConfig>? SubAgents { get; init; }
}

/// <summary>
/// The run configurations a workflow gives its nodes. A node takes what any run does: an <see cref="AgentRunConfig"/>, and
/// <see cref="SubAgentRunConfig"/>s for the agent's subagents.
/// In a graph's data it is written as run configurations are everywhere; one built in code is also kept as the object
/// it was given as, so that what only exists in code is not lost.
/// </summary>
internal static class NodeRunConfigs
{
    /// <summary>Written in the graph's data for a configuration that cannot be written as data.</summary>
    public const string InCode = "code";

    // By node id; the empty id is the configuration for every node.
    private static readonly ConditionalWeakTable<GraphBuilder, Dictionary<string, NodeCode>> Built = new();

    public static JsonNode Keep(GraphBuilder builder, string nodeId, AgentRunConfig config)
    {
        var kept = AgentRunConfig.Layer(config);
        var nodes = Built.GetOrCreateValue(builder);
        nodes[nodeId] = (nodes.GetValueOrDefault(nodeId) ?? new NodeCode()) with { Run = kept };
        // What only exists in code is not part of the document: the object is kept and the graph says so.
        if (RuntimeOnlyMember(kept) is not null)
            return JsonValue.Create(InCode);
        try { return Write(kept, providers: null); }
        catch (AgentRunConfigurationException exception) when (exception.Code == AgentConfigCopies.RuntimeOnlyCode)
        {
            return JsonValue.Create(InCode);
        }
    }

    public static JsonNode KeepSubAgents(
        GraphBuilder builder,
        string nodeId,
        IReadOnlyList<SubAgentRunConfig> configs)
    {
        var kept = configs.ToArray();
        var nodes = Built.GetOrCreateValue(builder);
        nodes[nodeId] = (nodes.GetValueOrDefault(nodeId) ?? new NodeCode()) with { SubAgents = kept };
        return TryWrite(kept, providers: null) is { } data ? data : JsonValue.Create(InCode);
    }

    public static Dictionary<string, NodeCode> Of(GraphBuilder builder) =>
        Built.TryGetValue(builder, out var nodes)
            ? new Dictionary<string, NodeCode>(nodes, StringComparer.Ordinal)
            : new Dictionary<string, NodeCode>(StringComparer.Ordinal);

    public static bool IsSubAgentData(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ||
        (value.ValueKind == JsonValueKind.String && value.GetString() == InCode);

    public static IReadOnlyList<SubAgentRunConfig>? ReadSubAgents(
        string where,
        JsonElement data,
        AgentRuntimeFeatureContext context,
        List<string> errors)
    {
        if (data.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"{where}: its subagent run configs were set in code and are not part of the graph.");
            return null;
        }

        try
        {
            return data.EnumerateArray().Select(item => ReadSubAgent(item.GetRawText(), context.Providers)).ToList();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            errors.Add($"{where}: its subagent run configs are not valid. {exception.Message}");
            return null;
        }
    }

    public static SubAgentRunConfig ReadSubAgent(string json, ProviderComposition? providers) =>
        (providers is null
            ? HpdAgentConfigSerializer.DeserializeSubAgentRunConfig(json)
            : HpdAgentConfigSerializer.DeserializeSubAgentRunConfig(json, providers))
        ?? throw new JsonException("A subagent run config cannot be null.");

    // Null when something in one of them exists only in code.
    public static JsonArray? TryWrite(IReadOnlyList<SubAgentRunConfig> configs, ProviderComposition? providers)
    {
        var written = new JsonArray();
        try
        {
            foreach (var config in configs)
            {
                if (RuntimeOnlyMember(config) is not null)
                    return null;
                written.Add(JsonNode.Parse(providers is null
                    ? HpdAgentConfigSerializer.Serialize(config)
                    : HpdAgentConfigSerializer.Serialize(config, providers)));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }

        return written;
    }

    public static bool IsData(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ||
        (value.ValueKind == JsonValueKind.String && value.GetString() == InCode);

    public static AgentRunConfig? Read(
        string where,
        JsonElement data,
        AgentRuntimeFeatureContext context,
        List<string> errors)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{where}: its run config was set in code and is not part of the graph.");
            return null;
        }

        try
        {
            return context.ParseRunConfig(data.GetRawText());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            errors.Add($"{where}: its run config is not valid. {exception.Message}");
            return null;
        }
    }

    /// <summary>The first member of the configuration that exists only in this process, so it has no place in a document; null when there is none.</summary>
    internal static string? RuntimeOnlyMember(AgentRunConfig config)
    {
        foreach (var (member, _, isSet) in AgentInputCodec.NonPortableRunConfigMembers)
            if (isSet(config))
                return member;
        return null;
    }

    /// <summary>
    /// Writes exactly the members the configuration gives, each with its own resets: a member that is not given is not written, so
    /// nothing else overrides the agent. Choosing security is giving it, so security is written whenever it is given.
    /// </summary>
    /// <exception cref="AgentRunConfigurationException">The configuration has a runtime-only member, which is not part of a document.</exception>
    internal static JsonObject Write(AgentRunConfig config, ProviderComposition? providers)
    {
        if (RuntimeOnlyMember(config) is { } member)
            throw new AgentRunConfigurationException(
                "run_config_runtime_only", "run." + member,
                $"run.{member} exists only in this process and cannot be saved in a workflow document.");
        var written = JsonNode.Parse(Serialize(config, providers))!.AsObject();
        // An empty list or an unset client section is not a setting.
        foreach (var name in new[] { "harnesses", "middlewares" })
            if (written[name] is JsonArray { Count: 0 })
                written.Remove(name);
        if (written["clients"] is JsonObject { Count: 0 })
            written.Remove("clients");
        return written;
    }

    private static string Serialize(AgentRunConfig config, ProviderComposition? providers) =>
        providers is null
            ? HpdAgentConfigSerializer.Serialize(config)
            : HpdAgentConfigSerializer.Serialize(config, providers);
}
