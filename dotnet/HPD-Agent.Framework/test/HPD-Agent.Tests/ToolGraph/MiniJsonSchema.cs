using System.Text.Json;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// A validator for the keywords the composed plan schema uses (<c>$ref</c> into <c>$defs</c>, <c>anyOf</c>, <c>oneOf</c>,
/// <c>type</c>, <c>enum</c>, <c>properties</c>, <c>required</c>, <c>additionalProperties: false</c>, <c>items</c>,
/// <c>minItems</c>, <c>maxItems</c>), so tests can say whether the schema accepts a JSON value. Unknown keywords are ignored.
/// </summary>
internal static class MiniJsonSchema
{
    public static bool IsValid(JsonElement root, JsonElement schema, JsonElement value) => Check(root, schema, value, 0);

    public static bool IsValid(JsonElement root, string definition, string json)
    {
        using var document = JsonDocument.Parse(json);
        return Check(root, root.GetProperty("$defs").GetProperty(definition), document.RootElement, 0);
    }

    public static bool IsValid(JsonElement root, JsonElement schema, string json)
    {
        using var document = JsonDocument.Parse(json);
        return Check(root, schema, document.RootElement, 0);
    }

    private static bool Check(JsonElement root, JsonElement schema, JsonElement value, int depth)
    {
        if (depth > 200)
            throw new InvalidOperationException("The schema recursion is too deep.");
        if (schema.ValueKind == JsonValueKind.True || schema.ValueKind == JsonValueKind.Object && !schema.EnumerateObject().Any())
            return true;
        if (schema.TryGetProperty("$ref", out var reference))
        {
            var target = root;
            foreach (var segment in reference.GetString()!.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
                target = target.GetProperty(segment);
            return Check(root, target, value, depth + 1);
        }
        if (schema.TryGetProperty("anyOf", out var anyOf) && !anyOf.EnumerateArray().Any(branch => Check(root, branch, value, depth + 1)))
            return false;
        if (schema.TryGetProperty("oneOf", out var oneOf) && oneOf.EnumerateArray().Count(branch => Check(root, branch, value, depth + 1)) != 1)
            return false;
        if (schema.TryGetProperty("type", out var type) && !TypeMatches(type, value))
            return false;
        if (schema.TryGetProperty("enum", out var allowed) && !allowed.EnumerateArray().Any(item => JsonElement.DeepEquals(item, value)))
            return false;
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.EnumerateArray().Any(name => !value.TryGetProperty(name.GetString()!, out _)))
                return false;
            var properties = schema.TryGetProperty("properties", out var declared) ? declared : default;
            foreach (var property in value.EnumerateObject())
            {
                if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(property.Name, out var propertySchema))
                {
                    if (!Check(root, propertySchema, property.Value, depth + 1))
                        return false;
                }
                else if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False)
                    return false;
            }
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var count = value.GetArrayLength();
            if (schema.TryGetProperty("minItems", out var min) && count < min.GetInt32())
                return false;
            if (schema.TryGetProperty("maxItems", out var max) && count > max.GetInt32())
                return false;
            if (schema.TryGetProperty("items", out var items) && value.EnumerateArray().Any(item => !Check(root, items, item, depth + 1)))
                return false;
        }
        return true;
    }

    private static bool TypeMatches(JsonElement type, JsonElement value) =>
        type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Any(item => TypeMatches(item, value)) : type.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            var other => throw new InvalidOperationException($"Unsupported type '{other}'.")
        };
}
