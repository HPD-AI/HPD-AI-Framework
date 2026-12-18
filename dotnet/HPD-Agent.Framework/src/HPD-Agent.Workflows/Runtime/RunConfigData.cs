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
            // A workflow selected by the tool that declares it is selected by a type, which is not data.
            if (entry.Workflow.Harness is not null || NodeRunConfigs.TryWrite(entry, providers) is not { } run)
                return null;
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
                item["clientInheritance"] = Write(inheritance);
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
            var entry = Copy(config ?? new AgentRunConfig(), run.ContainsKey("security"));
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
                entry.ClientInheritance = ReadInheritance(inheritance);
            return entry;
        }).ToList();
    }

    private static WorkflowRunConfig Copy(AgentRunConfig from, bool hasSecurity)
    {
        var to = new WorkflowRunConfig
        {
            Harnesses = from.Harnesses,
            Middlewares = from.Middlewares,
            ToolOutputs = from.ToolOutputs,
            Resets = from.Resets?.ToList(),
            AllowUserQuestions = from.AllowUserQuestions,
            EnableParentCommunication = from.EnableParentCommunication,
            Clients = from.Clients,
            SystemInstructions = from.SystemInstructions,
            Tools = from.Tools,
            Context = from.Context,
            Workspace = from.Workspace,
            Streaming = from.Streaming,
            UploadStrategy = from.UploadStrategy,
            Voice = from.Voice,
            Compaction = from.Compaction,
            Goals = from.Goals,
            Collapsing = from.Collapsing,
            ToolGraph = from.ToolGraph,
            StructuredOutput = from.StructuredOutput
        };
        // Assigning security is what makes it override, so it is assigned only when the entry says something.
        if (hasSecurity)
            to.Security = from.Security;
        return to;
    }

    private static JsonObject Write(AgentClientInheritance value) => new()
    {
        ["chat"] = value.Chat.ToString(),
        ["realtime"] = value.Realtime.ToString(),
        ["imageGeneration"] = value.ImageGeneration.ToString(),
        ["embeddings"] = value.Embeddings.ToString(),
        ["textToSpeech"] = value.TextToSpeech.ToString(),
        ["speechToText"] = value.SpeechToText.ToString(),
        ["hostedFiles"] = value.HostedFiles.ToString(),
        ["voiceActivityDetection"] = value.VoiceActivityDetection.ToString(),
        ["endOfTurnDetection"] = value.EndOfTurnDetection.ToString(),
        ["decision"] = value.Decision.ToString(),
        ["modelCatalog"] = value.ModelCatalog.ToString()
    };

    // A family that is left out keeps its default.
    private static AgentClientInheritance ReadInheritance(JsonObject written)
    {
        var value = new AgentClientInheritance();
        foreach (var (family, node) in written)
        {
            if (!Enum.TryParse<ClientFamilyInheritanceMode>(node?.GetValue<string>(), ignoreCase: true, out var mode))
                throw new JsonException($"'{node}' is not a client inheritance mode.");
            value = family switch
            {
                "chat" => value with { Chat = mode },
                "realtime" => value with { Realtime = mode },
                "imageGeneration" => value with { ImageGeneration = mode },
                "embeddings" => value with { Embeddings = mode },
                "textToSpeech" => value with { TextToSpeech = mode },
                "speechToText" => value with { SpeechToText = mode },
                "hostedFiles" => value with { HostedFiles = mode },
                "voiceActivityDetection" => value with { VoiceActivityDetection = mode },
                "endOfTurnDetection" => value with { EndOfTurnDetection = mode },
                "decision" => value with { Decision = mode },
                "modelCatalog" => value with { ModelCatalog = mode },
                _ => throw new JsonException($"'{family}' is not a client family.")
            };
        }

        return value;
    }
}
