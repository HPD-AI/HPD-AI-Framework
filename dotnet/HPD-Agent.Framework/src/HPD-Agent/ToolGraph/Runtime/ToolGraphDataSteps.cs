using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// A data step as HPD Graph's list operators (048 4.4): <c>filter</c>, <c>distinct</c>, <c>sort</c>, <c>skip</c>, <c>take</c>,
/// <c>pick</c>, <c>flatten</c>, then at most one aggregate, applied in that order, each reading the items the one before it left.
/// </summary>
internal static class ToolGraphDataSteps
{
    /// <summary>The expression of the step; the node config holds the step's own keys as written.</summary>
    public static JsonNode ToExpression(JsonElement config)
    {
        JsonNode current = config.GetProperty("from").ValueKind == JsonValueKind.Array
            ? Op("concat", [.. config.GetProperty("from").EnumerateArray().Select(static item => Node(item))])
            : Node(config.GetProperty("from"));

        if (config.TryGetProperty("filter", out var filter))
            current = Op("filter", current, Node(filter));
        if (config.TryGetProperty("distinct", out var distinct))
            current = distinct.ValueKind == JsonValueKind.True ? Op("distinct", current) : Op("distinct", current, Node(distinct));
        if (config.TryGetProperty("sort", out var sort))
            current = Op("sort", current, SortKeys(sort));
        if (config.TryGetProperty("skip", out var skip))
            current = Op("skip", current, Node(skip));
        if (config.TryGetProperty("take", out var take))
            current = Op("take", current, Node(take));
        if (config.TryGetProperty("pick", out var pick))
            current = Op("pick", current, Pick(pick));
        if (config.TryGetProperty("flatten", out var flatten))
            current = Op("flatten", flatten.ValueKind == JsonValueKind.True ? current : Op("pick", current, Node(flatten)));
        if (config.TryGetProperty("group", out var group))
            current = Op("group", current, Node(group));
        if (config.TryGetProperty("count", out _))
            current = Op("count", current);
        foreach (var aggregate in new[] { "sum", "avg", "min", "max" })
        {
            if (config.TryGetProperty(aggregate, out var field))
                current = Op(aggregate, current, Node(field));
        }
        return current;
    }

    private static JsonNode Node(JsonElement value) => JsonNode.Parse(value.GetRawText())!;

    private static JsonObject Op(string name, params JsonNode[] arguments) => new() { [name] = new JsonArray(arguments) };

    // "-updated" is descending; a list of keys; an expression over the item ({"desc": "updated"}) as it is.
    private static JsonNode SortKeys(JsonElement sort) => sort.ValueKind == JsonValueKind.Array
        ? new JsonArray([.. sort.EnumerateArray().Select(SortKey)])
        : SortKey(sort);

    private static JsonNode SortKey(JsonElement key) => key.ValueKind == JsonValueKind.String && key.GetString() is { Length: > 1 } text && text[0] == '-'
        ? Op("desc", JsonValue.Create(text[1..])!)
        : Node(key);

    // A list of paths and one path are Graph's pick as they are; an object renames or computes, which Graph reads as `object`.
    private static JsonNode Pick(JsonElement pick)
    {
        if (pick.ValueKind != JsonValueKind.Object)
            return Node(pick);
        var pairs = new List<JsonNode>();
        foreach (var property in pick.EnumerateObject())
        {
            pairs.Add(JsonValue.Create(property.Name)!);
            pairs.Add(Node(property.Value));
        }
        return Op("object", [.. pairs]);
    }
}
