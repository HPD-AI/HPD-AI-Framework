using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.ToolGraph;

/// <summary>Checks statically known values (argument literals, operand literals) against a schema position.</summary>
internal static class ToolGraphLiteralChecker
{
    private const int MaximumDepth = 64;

    /// <summary>
    /// Whether a literal can be used where the cursor's shape is expected. An unknown shape accepts anything.
    /// Checks types (integer, number, string, boolean, null against nullable), <c>enum</c> and <c>const</c>, required
    /// properties, closed objects, property types and array items.
    /// </summary>
    /// <param name="literal">The value.</param>
    /// <param name="expected">The expected shape.</param>
    /// <param name="issue">A <c>type_mismatch</c> issue with the expected type, when not assignable.</param>
    public static bool IsAssignable(JsonElement literal, SchemaCursor expected, out ToolGraphIssue? issue)
    {
        issue = Check(literal, expected, string.Empty, 0);
        return issue is null;
    }

    /// <summary>Describes the types a cursor accepts: <c>string</c>, <c>"a" | "b"</c>, <c>integer | null</c>.</summary>
    public static string Describe(SchemaCursor cursor)
    {
        var names = new List<string>();
        foreach (var schema in cursor.Schemas)
        {
            if (schema.ValueKind != JsonValueKind.Object)
            {
                names.Add("nothing");
                continue;
            }
            if (schema.TryGetProperty("const", out var constant))
                names.Add(constant.GetRawText());
            else if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
                names.AddRange(values.EnumerateArray().Where(static value => value.ValueKind != JsonValueKind.Null).Select(static value => value.GetRawText()));
            else if (schema.TryGetProperty("type", out var type))
                names.AddRange(type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(static item => item.GetString()!) : [type.GetString()!]);
            else
                names.Add(SchemaCursor.AllowsType(schema, "array") ? "array" : "object");
        }
        if (cursor.AllowsNull)
            names.Add("null");
        names.RemoveAll(static name => name == "null");
        var result = string.Join(" | ", names.Distinct(StringComparer.Ordinal));
        if (cursor.AllowsNull)
            result = result.Length == 0 ? "null" : result + " | null";
        return result.Length == 0 ? "nothing" : result;
    }

    private static ToolGraphIssue? Check(JsonElement literal, SchemaCursor expected, string path, int depth)
    {
        if (expected.IsUnknown || depth > MaximumDepth)
            return null;
        if (literal.ValueKind == JsonValueKind.Null)
            return expected.AllowsNull ? null : Mismatch(path, "null", expected);

        ToolGraphIssue? first = null;
        foreach (var candidate in expected.Schemas)
        {
            var issue = CheckSchema(literal, candidate, expected.Narrow(candidate), path, depth);
            if (issue is null)
                return null;
            first ??= issue;
        }

        if (first is null)
            return Mismatch(path, Kind(literal), expected);
        return expected.Schemas.Count == 1 ? first : Mismatch(path, Kind(literal), expected);
    }

    private static ToolGraphIssue? CheckSchema(JsonElement literal, JsonElement schema, SchemaCursor cursor, string path, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return Mismatch(path, Kind(literal), cursor);
        if (schema.TryGetProperty("type", out var type) && !TypeMatches(type, literal))
            return Mismatch(path, Kind(literal), cursor);

        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, literal))
            return Mismatch(path, Kind(literal), cursor, $"{Where(path)} must be {constant.GetRawText()}, not {literal.GetRawText()}.");
        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array &&
            !allowed.EnumerateArray().Any(candidate => JsonElement.DeepEquals(candidate, literal)))
        {
            var values = string.Join(", ", allowed.EnumerateArray().Where(static value => value.ValueKind != JsonValueKind.Null).Select(static value => value.GetRawText()));
            return new(ToolGraphIssue.TypeMismatch, $"{Where(path)} is {literal.GetRawText()}, which is not one of the allowed values: {values}.", values);
        }

        if (literal.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in required.EnumerateArray().Select(static item => item.GetString()!))
                {
                    if (!literal.TryGetProperty(name, out _))
                        return new(ToolGraphIssue.TypeMismatch, $"{Where(path)} is missing the required property '{name}'.", Describe(cursor));
                }
            }
            foreach (var property in literal.EnumerateObject())
            {
                var propertyPath = path.Length == 0 ? property.Name : path + "." + property.Name;
                var shape = cursor.Property(property.Name);
                if (shape is null)
                    return new(ToolGraphIssue.TypeMismatch, $"'{propertyPath}' is not a property of {Where(path)}.", Describe(cursor));
                var issue = Check(property.Value, shape, propertyPath, depth + 1);
                if (issue is not null)
                    return issue;
            }
        }
        else if (literal.ValueKind == JsonValueKind.Array && cursor.Items() is { } items)
        {
            var index = 0;
            foreach (var item in literal.EnumerateArray())
            {
                var issue = Check(item, items, $"{path}[{index++.ToString(CultureInfo.InvariantCulture)}]", depth + 1);
                if (issue is not null)
                    return issue;
            }
        }
        return null;
    }

    private static ToolGraphIssue Mismatch(string path, string kind, SchemaCursor expected, string? message = null)
    {
        var type = Describe(expected);
        return new(ToolGraphIssue.TypeMismatch, message ?? $"{Where(path)} is {kind}, but {type} is expected.", type);
    }

    private static string Where(string path) => path.Length == 0 ? "The value" : $"'{path}'";

    private static bool TypeMatches(JsonElement declared, JsonElement value)
    {
        if (declared.ValueKind == JsonValueKind.Array)
            return declared.EnumerateArray().Any(item => TypeMatches(item, value));
        return declared.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number &&
                (value.TryGetInt64(out _) || value.TryGetDecimal(out var number) && decimal.Truncate(number) == number),
            _ => false
        };
    }

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "a list",
        JsonValueKind.String => "text",
        JsonValueKind.Number => value.TryGetInt64(out _) ? "an integer" : "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        _ => "null"
    };
}
