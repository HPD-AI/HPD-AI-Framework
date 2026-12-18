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
        return TryWrite(kept, providers: null) is { } data ? data : JsonValue.Create(InCode);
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
                if (config.RuntimeMiddleware is { Count: > 0 } || config.FeatureRunConfigs is { Count: > 0 } ||
                    config.Evaluations is not null || config.Tools?.Additional is { Length: > 0 })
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

    // Null when something in the configuration exists only in code.
    internal static JsonObject? TryWrite(AgentRunConfig config, ProviderComposition? providers)
    {
        if (config.RuntimeMiddleware is { Count: > 0 } || config.FeatureRunConfigs is { Count: > 0 } ||
            config.Evaluations is not null || config.Tools?.Additional is { Length: > 0 })
            return null;
        try
        {
            // Only what differs from an untouched configuration is written, so that nothing else overrides the agent.
            var written = JsonNode.Parse(Serialize(config, providers))!.AsObject();
            var untouched = JsonNode.Parse(Serialize(new AgentRunConfig(), providers))!.AsObject();
            var security = written["security"]?.DeepClone();
            Prune(written, untouched);
            // Security chosen to be the default still overrides what is beneath it, so it stays written.
            if (security is not null && !written.ContainsKey("security") && ChoosesSecurity(config))
                written["security"] = security;
            return written;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string Serialize(AgentRunConfig config, ProviderComposition? providers) =>
        providers is null
            ? HpdAgentConfigSerializer.Serialize(config)
            : HpdAgentConfigSerializer.Serialize(config, providers);

    // Whether layering the configuration over a looser one tightens it, which only chosen security does.
    internal static bool ChoosesSecurity(AgentRunConfig config) =>
        AgentRunConfig.Layer(
            new AgentRunConfig { Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove } },
            config).Security?.Approval != AgentApprovalPolicy.AutoApprove;

    private static void Prune(JsonObject written, JsonObject untouched)
    {
        foreach (var name in written.Select(member => member.Key).ToList())
        {
            var value = written[name];
            if (value is null || (untouched.TryGetPropertyValue(name, out var same) && JsonNode.DeepEquals(value, same)))
            {
                written.Remove(name);
                continue;
            }

            if (value is JsonObject inner && untouched[name] is JsonObject other)
                Prune(inner, other);
        }
    }
}
