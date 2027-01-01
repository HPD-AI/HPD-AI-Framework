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

    /// <summary>The error code of a workflow-wide run config that carries the security section.</summary>
    public const string SectionNotWorkflowSettable = "override_section_not_workflow_settable";

    /// <summary>
    /// Refuses a run config that is shared by every node of a workflow (the workflow's own, or an entry for all nodes) when it
    /// carries the <c>security</c> section or a reset of it. A node's permissions belong to its agent: only a config for one
    /// known node may set them.
    /// </summary>
    /// <param name="where">Where the config was found, used as the error path.</param>
    public static void RefuseSecurity(AgentRunConfig config, string where)
    {
        if (config.Security is null && !(config.Resets ?? []).Any(IsSecurityPointer))
            return;
        throw Settings.Error(
            SectionNotWorkflowSettable,
            where + ".security",
            $"{where}: a run config for every node of a workflow cannot set 'security'; a node's permissions are its agent's own. " +
            "Set it in the run config of one node instead.");
    }

    private static bool IsSecurityPointer(string pointer) =>
        pointer == "/security" || pointer.StartsWith("/security/", StringComparison.Ordinal);

    public static JsonNode Keep(GraphBuilder builder, string nodeId, AgentRunConfig config)
    {
        if (nodeId.Length == 0)
            RefuseSecurity(config, "workflow.run");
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
                    config.Evaluations is not null || RunSections.All.Any(section => section.LocalSet(config).Count > 0))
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
            config.Evaluations is not null || RunSections.All.Any(section => section.LocalSet(config).Count > 0))
            return null;
        try
        {
            // Only what differs from an untouched configuration is written, so that nothing else overrides the agent.
            var written = JsonNode.Parse(Serialize(config, providers))!.AsObject();
            var untouched = JsonNode.Parse(Serialize(new AgentRunConfig(), providers))!.AsObject();
            Prune(written, untouched);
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
