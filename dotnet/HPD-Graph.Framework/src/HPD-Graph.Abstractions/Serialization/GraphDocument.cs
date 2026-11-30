using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using HPD.Graph.Abstractions.Config;
using HPD.Serialization;

namespace HPD.Graph.Abstractions.Serialization;

/// <summary>
/// The document form of a graph, which <see cref="GraphConfig"/> is written in everywhere:
/// <list type="bullet">
/// <item>the key under <c>nodes</c> is the node's id, and defaults are left out;</item>
/// <item><c>start</c> and <c>output</c> replace edges to and from the entry and exit nodes;</item>
/// <item><c>handler</c> and <c>with</c> describe a handler node, <c>graph</c> a sub-graph, and registered node kinds
/// use their own keys;</item>
/// <item>edges say <c>when</c> and <c>limit</c>, or ordered <c>cases</c> with a <c>default</c>.</item>
/// </list>
/// Each of these has one spelling. A node of another kind says its <c>type</c>.
/// </summary>
internal static class GraphDocument
{
    internal static GraphConfig Read(JsonObject document, GraphDocumentOptions options) =>
        Expand(document, options).Deserialize(GraphConfigShapeContext.Default.GraphConfig)
        ?? throw new JsonException("A graph must be an object.");

    internal static JsonObject Write(GraphConfig config, GraphDocumentOptions options) =>
        Shorten(
            JsonSerializer.SerializeToNode(config, GraphConfigShapeContext.Default.GraphConfig)!.AsObject(),
            options);

    internal static GraphConfig Parse(string text, HpdConfigFormat format, GraphDocumentOptions options)
    {
        ArgumentNullException.ThrowIfNull(text);
        JsonNode? parsed;
        try
        {
            parsed = format switch
            {
                HpdConfigFormat.Json => JsonNode.Parse(text),
                HpdConfigFormat.Yaml => HpdConfigSerializer.ParseYamlToJsonNode(text),
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            };
        }
        catch (Exception exception) when (exception is not (JsonException or ArgumentException or OutOfMemoryException))
        {
            // Callers handle one exception type for either format.
            throw new JsonException("The graph is not valid YAML: " + exception.Message, exception);
        }
        return parsed is JsonObject root ? Read(root, options) : throw new JsonException("A graph must be an object.");
    }

    internal static string Print(GraphConfig config, HpdConfigFormat format, GraphDocumentOptions options)
    {
        ArgumentNullException.ThrowIfNull(config);
        var document = Write(config, options);
        return format switch
        {
            HpdConfigFormat.Json => document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            HpdConfigFormat.Yaml => HpdConfigSerializer.WriteYaml(document),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    private static HpdConfigFormat Format(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".yaml" or ".yml" ? HpdConfigFormat.Yaml : HpdConfigFormat.Json;

    internal static HpdConfigFormat FormatOf(string path) => Format(path);

    // ── Reading ──────────────────────────────────────────────────────────────

    private static JsonObject Expand(JsonObject source, GraphDocumentOptions options)
    {
        var graph = (JsonObject)source.DeepClone();
        Refuse(graph, "outputNodes", "output");
        var name = Text(graph, "name") ?? Text(graph, "graphId") ?? "graph";
        graph["name"] = name;
        graph["graphId"] ??= name;
        Fill(graph, Json(new GraphConfig { GraphId = name, Name = name }));
        var entry = Text(graph, "entryNodeId") ?? "START";
        var exit = Text(graph, "exitNodeId") ?? "END";

        var nodes = new JsonObject();
        foreach (var (id, value) in graph["nodes"] as JsonObject ?? [])
            nodes[id] = ExpandNode(id, value as JsonObject
                ?? throw new JsonException($"Node '{id}' must be an object."), options);
        graph["nodes"] = nodes;

        var start = Take(graph, "start");
        var output = Take(graph, "output");
        if (output is not null)
            graph["outputNodes"] = new JsonArray([.. output.Select(id => (JsonNode?)JsonValue.Create(id))]);

        var edges = new JsonArray();
        foreach (var id in start ?? [])
            edges.Add((JsonNode)new JsonObject { ["from"] = entry, ["to"] = id });
        var switches = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in graph["edges"] as JsonArray ?? [])
        {
            var edge = item as JsonObject ?? throw new JsonException("An edge must be an object.");
            foreach (var expanded in ExpandEdge(edge, switches))
                edges.Add((JsonNode)expanded);
        }

        if (start is not null)
        {
            // The exits that `start` leaves implied.
            var all = edges.Select(edge => edge!.AsObject()).ToList();
            var finishers = nodes.Select(pair => pair.Key)
                .Where(id => !all.Any(edge => Text(edge, "from") == id))
                .Concat((output ?? []).Where(nodes.ContainsKey))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var id in finishers)
            {
                if (!all.Any(edge => Text(edge, "from") == id && Text(edge, "to") == exit))
                    edges.Add((JsonNode)new JsonObject { ["from"] = id, ["to"] = exit });
            }
        }
        foreach (var edge in edges)
            Fill(edge!.AsObject(), Json(new EdgeConfig { From = "", To = "" }));
        graph["edges"] = edges;
        return graph;
    }

    // The generated reader leaves an absent member empty rather than at its default, so absent members are written in.
    private static void Fill(JsonObject target, JsonObject defaults)
    {
        foreach (var (key, value) in defaults)
        {
            if (value is not null && !target.ContainsKey(key))
                target[key] = value.DeepClone();
        }
    }

    private static JsonObject ExpandNode(string id, JsonObject source, GraphDocumentOptions options)
    {
        var node = (JsonObject)source.DeepClone();
        if (Text(node, "id") is { } written && written != id)
            throw new JsonException($"Node '{id}' declares another id, '{written}'.");
        node["id"] = id;
        node["name"] ??= id;
        if (node.ContainsKey("map"))
            ExpandMap(id, node);

        var kinds = options.NodeKinds.Where(kind => kind.Keys.Any(node.ContainsKey)).ToList();
        if (kinds.Count > 1)
            throw new JsonException($"Node '{id}' mixes the keys of more than one node kind.");
        if (kinds.Count == 1)
        {
            if (new[] { "handler", "handlerName", "with", "config", "graph" }.Any(node.ContainsKey))
                throw new JsonException(
                    $"Node '{id}' is a '{kinds[0].HandlerName}' node; it takes no handler, config, or graph of its own.");
            var config = new JsonObject();
            foreach (var key in kinds[0].Keys)
            {
                if (node.TryGetPropertyValue(key, out var value))
                {
                    node.Remove(key);
                    config[key] = value;
                }
            }
            node["type"] ??= "Handler";
            node["handlerName"] = kinds[0].HandlerName;
            node["config"] = config;
            Fill(node, NodeDefaults(id));
            return node;
        }

        Refuse(node, "handlerName", "handler");
        Refuse(node, "config", "with");
        Refuse(node, "subGraph", "graph");
        Rename(node, "handler", "handlerName");
        Rename(node, "with", "config");
        // The processor graphs of a map are graphs, so they take the same form.
        foreach (var key in new[] { "mapProcessorGraph", "mapDefaultGraph" })
        {
            if (node[key] is JsonObject processor)
                node[key] = Expand(processor, options);
        }
        if (node["mapProcessorGraphs"] is JsonObject routed)
            node["mapProcessorGraphs"] = new JsonObject(
                routed.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)Expand(pair.Value!.AsObject(), options))));
        if (node["graph"] is JsonObject inner)
        {
            node.Remove("graph");
            node["subGraph"] = Expand(inner, options);
            node["type"] ??= "SubGraph";
        }
        if (node["handlerName"] is not null)
            node["type"] ??= "Handler";
        if (node["type"] is null)
            throw new JsonException($"Node '{id}' does not say what it runs.");
        Fill(node, NodeDefaults(id));
        return node;
    }

    // map: { over, each, maxParallel, onError } is a map node over a list, running `each` for every item. `each` is one
    // node, or a whole graph.
    private static void ExpandMap(string id, JsonObject node)
    {
        if (Take1(node, "map") is not JsonObject map)
            throw new JsonException($"Node '{id}': 'map' says what it runs over and what it runs.");
        if (new[] { "handler", "handlerName", "with", "config", "graph", "type" }.Any(node.ContainsKey))
            throw new JsonException($"Node '{id}' is a map; what it runs goes under 'each'.");
        foreach (var (key, _) in map)
        {
            if (key is not ("over" or "each" or "maxParallel" or "onError"))
                throw new JsonException($"Node '{id}': '{key}' is not a setting of a map.");
        }

        if (map["each"] is not JsonObject each)
            throw new JsonException($"Node '{id}': 'map' needs 'each', the node or graph run for every item.");
        var processor = each.ContainsKey("nodes")
            ? (JsonObject)each.DeepClone()
            : new JsonObject
            {
                ["start"] = "item",
                ["nodes"] = new JsonObject { ["item"] = each.DeepClone() }
            };
        processor["graphId"] ??= id;
        processor["name"] ??= id;
        node["type"] = "Map";
        node["mapProcessorGraph"] = processor;
        if (map["over"] is { } over)
            node["mapOver"] = over.DeepClone();
        if (map["maxParallel"] is { } maximum)
            node["maxParallelMapTasks"] = maximum.DeepClone();
        if (map["onError"] is { } onError)
            node["mapErrorMode"] = onError.DeepClone();
    }

    private static JsonNode? Take1(JsonObject node, string key)
    {
        var value = node[key];
        node.Remove(key);
        return value;
    }

    private static JsonObject NodeDefaults(string id)
    {
        var defaults = Json(new NodeConfig { Id = id, Name = id, Type = NodeKindConfig.Handler });
        defaults.Remove("type");
        return defaults;
    }

    private static IEnumerable<JsonObject> ExpandEdge(JsonObject source, Dictionary<string, int> switches)
    {
        var edge = (JsonObject)source.DeepClone();
        var from = Text(edge, "from") ?? throw new JsonException("An edge says where it leads from.");
        Refuse(edge, "condition", "when");
        Refuse(edge, "maxTraversals", "limit");
        Rename(edge, "when", "condition");
        Rename(edge, "limit", "maxTraversals");
        if (!edge.ContainsKey("cases"))
        {
            if (edge.ContainsKey("default"))
                throw new JsonException($"The edge from '{from}' has a default but no cases.");
            yield return edge;
            yield break;
        }

        if (edge.ContainsKey("to") || edge.ContainsKey("condition"))
            throw new JsonException($"The edge from '{from}' has cases, so its 'to' and 'when' belong inside them.");
        var cases = edge["cases"] as JsonArray;
        if (cases is not { Count: > 0 })
            throw new JsonException($"The edge from '{from}' needs at least one case.");
        switches.TryGetValue(from, out var number);
        switches[from] = number + 1;
        var choices = cases
            .Select(item => item as JsonObject ?? throw new JsonException($"A case from '{from}' must be an object."))
            .Select(choice => (To: choice["to"], When: choice["when"]))
            .ToList();
        if (choices.Any(choice => choice.To is null || choice.When is null))
            throw new JsonException($"Every case from '{from}' has 'when' and 'to'.");
        if (edge["default"] is { } fallback)
            choices.Add((fallback, new JsonObject { ["type"] = "Default" }));

        for (var index = 0; index < choices.Count; index++)
        {
            var expanded = (JsonObject)edge.DeepClone();
            expanded.Remove("cases");
            expanded.Remove("default");
            expanded["to"] = choices[index].To!.DeepClone();
            expanded["condition"] = choices[index].When!.DeepClone();
            expanded["caseGroup"] = $"switch{number}";
            expanded["priority"] = index;
            yield return expanded;
        }
    }

    private static void Rename(JsonObject target, string from, string to)
    {
        if (!target.TryGetPropertyValue(from, out var value))
            return;
        target.Remove(from);
        target[to] = value;
    }

    private static void Refuse(JsonObject target, string member, string spelling)
    {
        if (target.ContainsKey(member))
            throw new JsonException($"A graph says '{spelling}', not '{member}'.");
    }

    private static List<string>? Take(JsonObject graph, string key)
    {
        if (!graph.TryGetPropertyValue(key, out var value))
            return null;
        graph.Remove(key);
        return value switch
        {
            JsonValue single when single.TryGetValue<string>(out var id) => [id],
            JsonArray many => many.Select(item => item?.GetValue<string>()
                ?? throw new JsonException($"'{key}' lists node ids.")).ToList(),
            _ => throw new JsonException($"'{key}' is a node id or a list of them.")
        };
    }

    private static string? Text(JsonObject source, string key) =>
        source[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // ── Writing ──────────────────────────────────────────────────────────────

    private static JsonObject Shorten(JsonObject graph, GraphDocumentOptions options)
    {
        var entry = Text(graph, "entryNodeId") ?? "START";
        var exit = Text(graph, "exitNodeId") ?? "END";
        var nodes = graph["nodes"] as JsonObject ?? [];
        var edges = (graph["edges"] as JsonArray ?? []).Select(edge => edge!.AsObject()).ToList();
        var output = (graph["outputNodes"] as JsonArray)?.Select(item => item!.GetValue<string>()).ToList();
        graph.Remove("outputNodes");

        var document = new JsonObject();
        var entryEdges = edges.Where(edge => Text(edge, "from") == entry).ToList();
        // `start` stands for the entry edges and implies the exits, so use it only when reading would draw the same.
        var ends = nodes.Select(pair => pair.Key)
            .Where(id => !edges.Any(edge => Text(edge, "from") == id && Text(edge, "to") != exit))
            .Concat(output ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var useStart = entryEdges.Count > 0 && entryEdges.All(IsPlain) &&
            ends.All(id => !nodes.ContainsKey(id) ||
                           edges.Any(edge => Text(edge, "from") == id && Text(edge, "to") == exit));
        if (useStart)
        {
            document["start"] = OneOrMany(entryEdges.Select(edge => Text(edge, "to")!).ToList());
            // Only a node's single, plain exit is implied; reading draws no second one.
            var implied = ends
                .Select(id => edges.Where(edge => Text(edge, "from") == id && Text(edge, "to") == exit).ToList())
                .Where(exits => exits.Count == 1 && IsPlain(exits[0]))
                .Select(exits => exits[0])
                .ToHashSet();
            edges = edges.Where(edge => Text(edge, "from") != entry && !implied.Contains(edge)).ToList();
        }
        if (output is { Count: > 0 })
            document["output"] = OneOrMany(output);

        var defaults = Json(new GraphConfig { GraphId = "", Name = "" });
        var name = Text(graph, "name");
        foreach (var (key, value) in graph.ToList())
        {
            if (key is "nodes" or "edges" || (key == "graphId" && Text(graph, "graphId") == name) ||
                (key != "name" && defaults.ContainsKey(key) && JsonNode.DeepEquals(defaults[key], value)))
                continue;
            document[key] = value?.DeepClone();
        }

        var shortNodes = new JsonObject();
        foreach (var (id, value) in nodes)
            shortNodes[id] = ShortenNode(id, value!.AsObject(), options);
        document["nodes"] = shortNodes;
        var shortEdges = ShortenEdges(edges);
        if (shortEdges.Count > 0)
            document["edges"] = shortEdges;
        return document;
    }

    private static JsonObject ShortenNode(string id, JsonObject source, GraphDocumentOptions options)
    {
        var defaults = Json(new NodeConfig { Id = id, Name = id, Type = NodeKindConfig.Handler });
        var node = new JsonObject();
        var handler = Text(source, "handlerName");
        var isHandler = Text(source, "type") == "Handler" && handler is not null;
        var kind = isHandler ? options.NodeKinds.FirstOrDefault(candidate => candidate.HandlerName == handler) : null;
        var kindConfig = kind is not null && source["config"] is JsonObject written &&
            written.Count > 0 && written.All(pair => kind.Keys.Contains(pair.Key))
                ? written
                : null;
        if (kindConfig is not null)
        {
            foreach (var (key, value) in kindConfig)
                node[key] = value?.DeepClone();
        }

        foreach (var (key, value) in source)
        {
            switch (key)
            {
                case "id" or "name" when Text(source, key) == id:
                    continue;
                case "type" when isHandler || source["subGraph"] is not null && Text(source, "type") == "SubGraph":
                    continue;
                case "handlerName" or "config" when kindConfig is not null:
                    continue;
                case "handlerName":
                    node["handler"] = value?.DeepClone();
                    continue;
                case "config":
                    node["with"] = value?.DeepClone();
                    continue;
                case "subGraph" when value is JsonObject inner:
                    node["graph"] = Shorten((JsonObject)inner.DeepClone(), options);
                    continue;
                case "mapProcessorGraph" or "mapDefaultGraph" when value is JsonObject processor:
                    node[key] = Shorten((JsonObject)processor.DeepClone(), options);
                    continue;
                case "mapProcessorGraphs" when value is JsonObject routed:
                    node[key] = new JsonObject(routed.Select(pair => KeyValuePair.Create(
                        pair.Key, (JsonNode?)Shorten((JsonObject)pair.Value!.DeepClone(), options))));
                    continue;
            }
            if (!defaults.ContainsKey(key) || !JsonNode.DeepEquals(defaults[key], value))
                node[key] = value?.DeepClone();
        }
        return node;
    }

    private static JsonArray ShortenEdges(List<JsonObject> edges)
    {
        var result = new JsonArray();
        var switches = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < edges.Count; index++)
        {
            var from = Text(edges[index], "from")!;
            switches.TryGetValue(from, out var number);
            if (TrySwitch(edges, index, from, $"switch{number}") is { } found)
            {
                switches[from] = number + 1;
                result.Add((JsonNode)found.Edge);
                index += found.Count - 1;
                continue;
            }
            result.Add((JsonNode)ShortenEdge(edges[index]));
        }
        return result;
    }

    private static JsonObject ShortenEdge(JsonObject source)
    {
        var defaults = Json(new EdgeConfig { From = "", To = "" });
        var edge = new JsonObject();
        foreach (var (key, value) in source)
        {
            if (key is not ("from" or "to") && defaults.ContainsKey(key) && JsonNode.DeepEquals(defaults[key], value))
                continue;
            switch (key)
            {
                case "condition" when value is JsonObject condition:
                    edge["when"] = ShortenCondition(condition);
                    break;
                case "maxTraversals":
                    edge["limit"] = value?.DeepClone();
                    break;
                default:
                    edge[key] = value?.DeepClone();
                    break;
            }
        }
        return edge;
    }

    private static JsonObject ShortenCondition(JsonObject source)
    {
        var condition = new JsonObject();
        foreach (var (key, value) in source)
        {
            condition[key] = value switch
            {
                _ when key == "ignoreCase" && value?.GetValue<bool>() == false => null,
                JsonArray array when key is "all" or "any" =>
                    new JsonArray([.. array.Select(item => (JsonNode?)ShortenCondition(item!.AsObject()))]),
                JsonObject inner when key == "not" => ShortenCondition(inner),
                _ => value?.DeepClone()
            };
            if (condition[key] is null)
                condition.Remove(key);
        }
        return condition;
    }

    // Ordered cases written as one edge, when the group is exactly what reading such an edge produces.
    private static (JsonObject Edge, int Count)? TrySwitch(List<JsonObject> edges, int start, string from, string group)
    {
        var members = edges.Skip(start)
            .TakeWhile(edge => Text(edge, "from") == from && Text(edge, "caseGroup") == group)
            .ToList();
        if (members.Count == 0 || edges.Count(edge => Text(edge, "from") == from && Text(edge, "caseGroup") == group) != members.Count)
            return null;

        var defaults = Json(new EdgeConfig { From = "", To = "" });
        var limit = members[0]["maxTraversals"];
        var cases = new JsonArray();
        JsonNode? fallback = null;
        for (var index = 0; index < members.Count; index++)
        {
            var edge = members[index];
            if (edge["priority"]?.GetValue<int>() != index || !JsonNode.DeepEquals(edge["maxTraversals"], limit) ||
                edge["condition"] is not JsonObject condition ||
                edge.Any(pair => pair.Key is not ("from" or "to" or "condition" or "caseGroup" or "priority" or "maxTraversals") &&
                                 !(defaults.ContainsKey(pair.Key) && JsonNode.DeepEquals(defaults[pair.Key], pair.Value))))
                return null;
            if (Text(condition, "type") == "Default")
            {
                if (index != members.Count - 1)
                    return null;
                fallback = edge["to"]!.DeepClone();
                continue;
            }
            cases.Add((JsonNode)new JsonObject { ["when"] = ShortenCondition(condition), ["to"] = edge["to"]!.DeepClone() });
        }
        if (cases.Count == 0)
            return null;

        var result = new JsonObject { ["from"] = from, ["cases"] = cases };
        if (fallback is not null)
            result["default"] = fallback;
        if (limit is not null)
            result["limit"] = limit.DeepClone();
        return (result, members.Count);
    }

    // An edge that says only where it leads.
    private static bool IsPlain(JsonObject edge)
    {
        var defaults = Json(new EdgeConfig { From = "", To = "" });
        return edge.All(pair => pair.Key is "from" or "to" ||
            defaults.ContainsKey(pair.Key) && JsonNode.DeepEquals(defaults[pair.Key], pair.Value));
    }

    private static JsonObject Json<T>(T value) => JsonSerializer.SerializeToNode(value, (JsonTypeInfo<T>)GraphConfigShapeContext.Default.GetTypeInfo(typeof(T))!)!.AsObject();

    private static JsonNode OneOrMany(List<string> ids) =>
        ids.Count == 1
            ? JsonValue.Create(ids[0])!
            : new JsonArray([.. ids.Select(id => (JsonNode?)JsonValue.Create(id))]);
}
