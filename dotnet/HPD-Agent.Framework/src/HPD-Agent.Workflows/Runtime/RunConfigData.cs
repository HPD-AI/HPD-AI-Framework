using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;

namespace HPD.Agent.Workflows;

/// <summary>
/// The entries of a run written as data: <c>[{ "workflow", "node", "run", "subAgents", "clientInheritance" }]</c>, where
/// <c>run</c> is an ordinary run config. A run is saved with them, and they are sent this way over HTTP.
/// </summary>
internal static class RunConfigData
{
    /// <summary>Null when an entry has something that only exists in code.</summary>
    public static string? TryWrite(IReadOnlyList<WorkflowRunConfig> entries, ProviderComposition? providers)
    {
        var written = new JsonArray();
        foreach (var entry in entries)
        {
            // A workflow selected by the tool that declares it is selected by a type, which is not data; neither is a runtime-only member.
            if (entry.Workflow.Harness is not null || NodeRunConfigs.RuntimeOnlyMember(entry) is not null)
                return null;
            JsonObject run;
            try { run = NodeRunConfigs.Write(entry, providers); }
            // A provider client object or callback in a family has no place in a document either.
            catch (AgentRunConfigurationException exception) when (exception.Code == AgentConfigCopies.RuntimeOnlyCode)
            {
                return null;
            }

            var item = new JsonObject { ["run"] = run };
            if (entry.Workflow.Id is { } workflow)
                item["workflow"] = workflow;
            if (entry.Target.NodeId is { } node)
                item["node"] = node;
            if (entry.SubAgents is { } subAgents)
            {
                if (NodeRunConfigs.TryWrite(subAgents, providers) is not { } list)
                    return null;
                item["subAgents"] = list;
            }

            if (entry.ClientInheritance is { } inheritance)
                item["clientInheritance"] = JsonNode.Parse(inheritance.ToJson().GetRawText());
            written.Add(item);
        }

        return written.ToJsonString();
    }

    public static IReadOnlyList<WorkflowRunConfig> Read(string json, ProviderComposition? providers)
    {
        var entries = JsonNode.Parse(json) as JsonArray ?? throw new JsonException("Run configs must be an array.");
        return entries.Select(node =>
        {
            var item = node as JsonObject ?? throw new JsonException("A run config entry must be an object.");
            var unknown = item.Select(member => member.Key)
                .FirstOrDefault(key => key is not ("workflow" or "node" or "run" or "subAgents" or "clientInheritance"));
            if (unknown is not null)
                throw new JsonException($"'{unknown}' is not part of a workflow run config entry.");
            var run = item["run"] as JsonObject ?? new JsonObject();
            var config = providers is null
                ? HpdAgentConfigSerializer.DeserializeRunConfig(run.ToJsonString())
                : HpdAgentConfigSerializer.DeserializeRunConfig(run.ToJsonString(), providers);
            var entry = AgentRunConfig.LayerInto(new WorkflowRunConfig(), providers, null, [config]);
            if (item["workflow"]?.GetValue<string>() is { } workflow)
                entry.Workflow = WorkflowSelector.Registered(workflow);
            if (item["node"]?.GetValue<string>() is { } target)
                entry.Target = WorkflowTarget.Node(target);
            if (item["subAgents"] is JsonArray subAgents)
            {
                entry.SubAgents = subAgents
                    .Select(subAgent => NodeRunConfigs.ReadSubAgent(subAgent!.ToJsonString(), providers))
                    .ToList();
            }

            if (item["clientInheritance"] is JsonObject inheritance)
            {
                using var document = JsonDocument.Parse(inheritance.ToJsonString());
                entry.ClientInheritance = AgentClientInheritance.FromJson(document.RootElement, "clientInheritance");
            }
            return entry;
        }).ToList();
    }
}
