using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Builds the shapes of data and value step results (048 4.7) as synthetic JSON schemas, so the same <see cref="SchemaCursor"/>
/// and path checker that read a tool's declared shape read a derived one. A shape that cannot be derived is
/// <see cref="SchemaCursor.Unknown"/>: its whole value only.
/// </summary>
internal static class ToolGraphShapes
{
    /// <summary>A cursor over a synthetic schema.</summary>
    public static SchemaCursor Of(JsonNode schema)
    {
        using var document = JsonDocument.Parse(schema.ToJsonString());
        return SchemaCursor.Create(document.RootElement.Clone());
    }

    /// <summary>A list of <paramref name="item"/>; the items are unknown for a null or unknown item shape.</summary>
    public static SchemaCursor ListOf(JsonNode? item) =>
        Of(item is null ? new JsonObject { ["type"] = "array" } : new JsonObject { ["type"] = "array", ["items"] = item });

    /// <summary>A scalar of a JSON type name: <c>integer</c>, <c>number</c>, <c>string</c> or <c>boolean</c>.</summary>
    public static SchemaCursor Scalar(string type) => Of(new JsonObject { ["type"] = type });

    /// <summary>An object with the given properties, closed.</summary>
    public static SchemaCursor ObjectOf(IEnumerable<KeyValuePair<string, JsonNode>> properties) => Of(ObjectSchema(properties));

    /// <summary>The schema of an object with the given properties.</summary>
    public static JsonObject ObjectSchema(IEnumerable<KeyValuePair<string, JsonNode>> properties)
    {
        var map = new JsonObject();
        foreach (var (name, schema) in properties)
            map[name] = schema;
        return new JsonObject { ["type"] = "object", ["properties"] = map, ["additionalProperties"] = false };
    }

    /// <summary>
    /// The coarse schema of a value known only by its expression types: <c>Number</c> as number, <c>Text</c> (and dates and durations,
    /// which are text in JSON) as string, <c>Boolean</c>, <c>List</c> and <c>Object</c> as such, and several as a union of types.
    /// <c>Any</c> (or nothing known) is the unknown <c>{}</c>.
    /// </summary>
    public static JsonNode FromTypes(ExpressionTypes types)
    {
        if (types == ExpressionTypes.None || (types & ExpressionTypes.Value) == ExpressionTypes.Value)
            return new JsonObject();
        var names = new List<string>();
        if (types.HasFlag(ExpressionTypes.Number))
            names.Add("number");
        if ((types & (ExpressionTypes.Text | ExpressionTypes.DateTime | ExpressionTypes.Date | ExpressionTypes.Duration)) != 0)
            names.Add("string");
        if (types.HasFlag(ExpressionTypes.Boolean))
            names.Add("boolean");
        if (types.HasFlag(ExpressionTypes.List))
            names.Add("array");
        if (types.HasFlag(ExpressionTypes.Object))
            names.Add("object");
        if (types.HasFlag(ExpressionTypes.Null))
            names.Add("null");
        return names.Count == 1
            ? new JsonObject { ["type"] = names[0] }
            : new JsonObject { ["type"] = new JsonArray([.. names.Select(static name => (JsonNode?)JsonValue.Create(name))]) };
    }

    /// <summary>
    /// The schema that describes every one of the values, for a list written in a plan: their types, the properties any of the
    /// objects has, and the items of the lists. No values: the unknown <c>{}</c>.
    /// </summary>
    public static JsonNode OfValues(IEnumerable<JsonElement> values)
    {
        var all = values.ToList();
        var types = all.Select(static value => value.ValueKind switch
        {
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.String => "string",
            JsonValueKind.Number => value.TryGetInt64(out _) ? "integer" : "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => "null"
        }).Distinct(StringComparer.Ordinal).ToList();
        if (types.Count == 0)
            return new JsonObject();
        var schema = new JsonObject { ["type"] = types.Count == 1 ? types[0] : new JsonArray([.. types.Select(static type => (JsonNode?)JsonValue.Create(type))]) };
        if (types.Contains("object"))
        {
            var properties = new JsonObject();
            foreach (var property in all.Where(static value => value.ValueKind == JsonValueKind.Object).SelectMany(static value => value.EnumerateObject()).GroupBy(static p => p.Name, StringComparer.Ordinal))
                properties[property.Key] = OfValues(property.Select(static p => p.Value));
            schema["properties"] = properties;
            schema["additionalProperties"] = false;
        }
        if (types.Contains("array"))
            schema["items"] = OfValues(all.Where(static value => value.ValueKind == JsonValueKind.Array).SelectMany(static value => value.EnumerateArray()));
        return schema;
    }

    /// <summary>Whether two cursors describe the same schemas, for concatenated lists whose item shapes must agree.</summary>
    public static bool Same(SchemaCursor left, SchemaCursor right) =>
        !left.IsUnknown && !right.IsUnknown && left.ToSchema().ToJsonString() == right.ToSchema().ToJsonString();
}
