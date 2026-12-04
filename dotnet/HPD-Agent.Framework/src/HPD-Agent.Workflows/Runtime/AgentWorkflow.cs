using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Serialization;

namespace HPD.Agent.Workflows;

/// <summary>Starts a workflow in code, or reads one written as YAML or JSON.</summary>
public static class AgentWorkflow
{
    // Where a loaded graph's files were, so that the relative paths inside its agents start from there.
    private static readonly ConditionalWeakTable<GraphConfig, Dictionary<string, string>> Loaded = new();

    /// <summary>
    /// Starts a workflow as an HPD-Graph builder. Add agents with <c>AddAgent</c>, say where it starts, and
    /// register it with <c>AddWorkflow</c>.
    /// </summary>
    public static GraphBuilder Create(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new GraphBuilder().WithId(name).WithName(name).WithAutoSequentialEdges(false);
    }

    /// <summary>
    /// Reads a workflow from a YAML or JSON file, to register with <c>AddWorkflow</c> or save with
    /// <c>runtime.Workflows</c>. An <c>agentFile</c> is read relative to the file and becomes part of the graph.
    /// </summary>
    /// <exception cref="WorkflowInvalidException">An agent file cannot be read.</exception>
    public static GraphConfig FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full)!;
        var name = Path.GetFileNameWithoutExtension(full);
        var document = Document(File.ReadAllText(full), HpdConfigSerializer.InferFormat(full));
        var directories = new Dictionary<string, string>(StringComparer.Ordinal) { [string.Empty] = directory };
        var errors = new List<string>();
        if (document["nodes"] is JsonObject nodes)
        {
            foreach (var (nodeId, node) in nodes)
                IncludeAgentFiles(node, nodeId, directory, directories, errors);
        }

        if (errors.Count > 0)
            throw new WorkflowInvalidException(name, errors);
        var config = Read(document, name);
        Loaded.AddOrUpdate(config, directories);
        return config;
    }

    /// <summary>
    /// Reads a workflow written as text. It has no folder, so it cannot use <c>agentFile</c>.
    /// </summary>
    public static GraphConfig Parse(string text, HpdConfigFormat format = HpdConfigFormat.Yaml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Read(Document(text, format), "workflow");
    }

    internal static IReadOnlyDictionary<string, string>? DirectoriesOf(GraphConfig config) =>
        Loaded.TryGetValue(config, out var directories) ? directories : null;

    private static JsonObject Document(string text, HpdConfigFormat format) =>
        (format == HpdConfigFormat.Yaml ? HpdConfigSerializer.ParseYamlToJsonNode(text) : JsonNode.Parse(text))
        as JsonObject ?? throw new JsonException("A workflow must be an object.");

    // The id and name a graph needs are given when the workflow is registered or saved, so a file may leave them out.
    private static GraphConfig Read(JsonObject document, string name)
    {
        document["graphId"] ??= name;
        document["name"] ??= name;
        return GraphConfigSerializer.DeserializeConfig(
                document.ToJsonString(), HpdConfigFormat.Json,
                new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })
            ?? throw new JsonException("The workflow is empty.");
    }

    private static void IncludeAgentFiles(
        JsonNode? node,
        string nodeId,
        string directory,
        Dictionary<string, string> directories,
        List<string> errors)
    {
        if (node is JsonArray items)
        {
            foreach (var item in items)
                IncludeAgentFiles(item, nodeId, directory, directories, errors);
            return;
        }

        if (node is not JsonObject members)
            return;

        // Beside 'agent' or 'agentId' the node is wrong as written, which its own check says.
        if (members["agentFile"] is JsonValue value && value.TryGetValue<string>(out var file) &&
            !string.IsNullOrWhiteSpace(file) && !members.ContainsKey("agent") && !members.ContainsKey("agentId"))
        {
            var full = Path.GetFullPath(file, directory);
            try
            {
                var agent = Document(File.ReadAllText(full), HpdConfigSerializer.InferFormat(full));
                members.Remove("agentFile");
                members["agent"] = agent;
                directories[nodeId] = Path.GetDirectoryName(full)!;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                errors.Add($"Node '{nodeId}': cannot load the agent file '{full}'. {exception.Message}");
            }
        }

        foreach (var (_, child) in members.ToList())
            IncludeAgentFiles(child, nodeId, directory, directories, errors);
    }
}
