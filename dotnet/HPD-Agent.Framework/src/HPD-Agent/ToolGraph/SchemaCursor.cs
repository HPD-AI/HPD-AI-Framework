using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// A position inside a JSON Schema document: the concrete candidate schemas a value there may have, with
/// <c>$ref</c>, <c>anyOf</c>, <c>oneOf</c> and <c>allOf</c> expanded and the document root kept, so a reference
/// found anywhere below can still be resolved against the root <c>$defs</c>.
/// </summary>
/// <remarks>
/// Unions are walked as the set of their branches (a path is valid when it is valid in at least one). A branch that is only
/// <c>null</c> is not a candidate; it makes the cursor <see cref="AllowsNull"/>. A position is <see cref="IsUnknown"/>
/// when some branch is unconstrained (no schema, <c>true</c>, <c>{}</c>, an object that allows any property, an array without
/// <c>items</c>); nothing can be said about what is below it. <c>allOf</c> is read as the set of its members, which is
/// permissive. Only walks the <see cref="JsonElement"/>, so it is trimming and AOT safe.
/// </remarks>
internal sealed class SchemaCursor
{
    private const int MaximumReferenceDepth = 64;
    private readonly JsonElement _root;
    private readonly List<JsonElement> _schemas;

    private SchemaCursor(JsonElement root, List<JsonElement> schemas, bool allowsNull, bool isUnknown)
    {
        _root = root;
        _schemas = schemas;
        AllowsNull = allowsNull;
        IsUnknown = isUnknown;
    }

    /// <summary>The cursor of a value with no declared shape.</summary>
    public static SchemaCursor Unknown { get; } = new(default, [], false, true);

    /// <summary>The candidate schemas at this position; empty when <see cref="IsUnknown"/> and nothing narrower is known.</summary>
    public IReadOnlyList<JsonElement> Schemas => _schemas;

    /// <summary>Whether some candidate is unconstrained, so no path below it can be checked.</summary>
    public bool IsUnknown { get; }

    /// <summary>Whether <see langword="null"/> is a value here.</summary>
    public bool AllowsNull { get; }

    /// <summary>Whether a candidate is an object.</summary>
    public bool IsObject => _schemas.Any(static schema => AllowsType(schema, "object"));

    /// <summary>Whether a candidate is an array.</summary>
    public bool IsArray => _schemas.Any(static schema => AllowsType(schema, "array"));

    /// <summary>The declared property names of the object candidates, sorted.</summary>
    public IReadOnlyList<string> PropertyNames
    {
        get
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var schema in _schemas)
            {
                if (AllowsType(schema, "object") && schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in properties.EnumerateObject())
                        names.Add(property.Name);
                }
            }
            return names.ToList();
        }
    }

    /// <summary>Starts at the root of a schema document.</summary>
    public static SchemaCursor Create(JsonElement root)
    {
        var builder = new Builder(root);
        builder.Add(root, 0, false);
        return builder.Build();
    }

    /// <summary>The cursor at an object property or a map value; <see langword="null"/> when no candidate has it.</summary>
    public SchemaCursor? Property(string name) => Step(new ToolGraphPathSegment(name, null, true));

    /// <summary>The cursor at one list item.</summary>
    public SchemaCursor? Item(int index) => Step(new ToolGraphPathSegment(null, index, false));

    /// <summary>The cursor at the items of a list, for iteration.</summary>
    public SchemaCursor? Items() => Item(0);

    /// <summary>The cursor at the value schema of a map (<c>additionalProperties</c>); <see langword="null"/> when no candidate is an open map.</summary>
    public SchemaCursor? AdditionalProperties()
    {
        var builder = new Builder(_root);
        var found = false;
        foreach (var schema in _schemas)
        {
            if (AllowsType(schema, "object") && schema.TryGetProperty("additionalProperties", out var additional) &&
                additional.ValueKind is JsonValueKind.Object or JsonValueKind.True)
            {
                found = true;
                builder.Add(additional, 0, false);
            }
        }
        return found ? builder.Build() : null;
    }

    /// <summary>Moves one path segment; <see langword="null"/> when no candidate has it.</summary>
    public SchemaCursor? Step(ToolGraphPathSegment segment)
    {
        var builder = new Builder(_root);
        var found = false;
        foreach (var schema in _schemas)
        {
            if (segment.Index is not null && AllowsType(schema, "array"))
            {
                found = true;
                if (schema.TryGetProperty("items", out var items))
                    builder.Add(items, 0, false);
                else
                    builder.Open();
            }
            else if (segment.Name is { } name && AllowsType(schema, "object"))
            {
                if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object &&
                    properties.TryGetProperty(name, out var property))
                {
                    found = true;
                    builder.Add(property, 0, false);
                }
                else if (!schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind == JsonValueKind.True)
                {
                    found = true;
                    builder.Open();
                }
                else if (additional.ValueKind == JsonValueKind.Object)
                {
                    found = true;
                    builder.Add(additional, 0, false);
                }
            }
        }
        return found ? builder.Build() : null;
    }

    /// <summary>
    /// The expression types a value here may have (HPD Graph's operand types): a string is text, <c>integer</c> and <c>number</c> are
    /// numbers, and so on; <see langword="null"/> is added when <see cref="AllowsNull"/>. An unknown position is
    /// <see cref="ExpressionTypes.Any"/>. A <c>format: date-time</c> string is still text.
    /// </summary>
    public ExpressionTypes Types
    {
        get
        {
            if (IsUnknown)
                return ExpressionTypes.Any;
            var types = AllowsNull ? ExpressionTypes.Null : ExpressionTypes.None;
            foreach (var schema in _schemas)
                types |= TypesOf(schema);
            return types == ExpressionTypes.None ? ExpressionTypes.Any : types;
        }
    }

    private static ExpressionTypes TypesOf(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return ExpressionTypes.Any;
        var types = ExpressionTypes.None;
        if (schema.TryGetProperty("type", out var declared))
        {
            if (declared.ValueKind == JsonValueKind.String)
                types |= OfType(declared.GetString());
            else if (declared.ValueKind == JsonValueKind.Array)
                foreach (var name in declared.EnumerateArray())
                    types |= OfType(name.GetString());
        }
        else if (schema.TryGetProperty("properties", out _))
            types |= ExpressionTypes.Object;
        else if (schema.TryGetProperty("items", out _))
            types |= ExpressionTypes.List;
        if (types == ExpressionTypes.None)
        {
            if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
                foreach (var value in values.EnumerateArray())
                    types |= OfKind(value.ValueKind);
            else if (schema.TryGetProperty("const", out var constant))
                types |= OfKind(constant.ValueKind);
        }
        if (schema.TryGetProperty("nullable", out var nullable) && nullable.ValueKind == JsonValueKind.True)
            types |= ExpressionTypes.Null;
        return types == ExpressionTypes.None ? ExpressionTypes.Any : types;
    }

    private static ExpressionTypes OfType(string? name) => name switch
    {
        "string" => ExpressionTypes.Text,
        "integer" or "number" => ExpressionTypes.Number,
        "boolean" => ExpressionTypes.Boolean,
        "array" => ExpressionTypes.List,
        "object" => ExpressionTypes.Object,
        "null" => ExpressionTypes.Null,
        _ => ExpressionTypes.None
    };

    private static ExpressionTypes OfKind(JsonValueKind kind) => kind switch
    {
        JsonValueKind.String => ExpressionTypes.Text,
        JsonValueKind.Number => ExpressionTypes.Number,
        JsonValueKind.True or JsonValueKind.False => ExpressionTypes.Boolean,
        JsonValueKind.Array => ExpressionTypes.List,
        JsonValueKind.Object => ExpressionTypes.Object,
        JsonValueKind.Null => ExpressionTypes.Null,
        _ => ExpressionTypes.None
    };

    /// <summary>
    /// This position as a self-contained schema: <c>$ref</c>s are inlined (a shape deeper than a dozen levels, or that refers to
    /// itself, becomes an unknown <c>{}</c> there), so it can be embedded in a derived schema with another root.
    /// </summary>
    public JsonNode ToSchema()
    {
        if (IsUnknown)
            return new JsonObject();
        var branches = new List<JsonNode>(_schemas.Select(schema => Inline(_root, schema, 0)));
        if (AllowsNull && !_schemas.Any(SchemaAllowsNull))
            branches.Add(new JsonObject { ["type"] = "null" });
        return branches.Count switch
        {
            0 => new JsonObject(),
            1 => branches[0],
            _ => new JsonObject { ["anyOf"] = new JsonArray([.. branches]) }
        };
    }

    private static JsonNode Inline(JsonElement root, JsonElement schema, int depth)
    {
        if (depth > 12)
            return new JsonObject();
        if (schema.ValueKind != JsonValueKind.Object)
            return schema.ValueKind == JsonValueKind.True ? new JsonObject() : JsonNode.Parse(schema.GetRawText())!;
        if (schema.TryGetProperty("$ref", out var reference))
            return Inline(root, Resolve(root, reference.GetString()!), depth + 1);
        var result = new JsonObject();
        foreach (var property in schema.EnumerateObject())
        {
            switch (property.Name)
            {
                case "$defs" or "definitions":
                    break;
                case "properties" when property.Value.ValueKind == JsonValueKind.Object:
                    var properties = new JsonObject();
                    foreach (var child in property.Value.EnumerateObject())
                        properties[child.Name] = Inline(root, child.Value, depth + 1);
                    result["properties"] = properties;
                    break;
                case "items" or "additionalProperties" when property.Value.ValueKind == JsonValueKind.Object:
                    result[property.Name] = Inline(root, property.Value, depth + 1);
                    break;
                case "anyOf" or "oneOf" or "allOf" when property.Value.ValueKind == JsonValueKind.Array:
                    result[property.Name] = new JsonArray([.. property.Value.EnumerateArray().Select(branch => Inline(root, branch, depth + 1))]);
                    break;
                default:
                    result[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                    break;
            }
        }
        return result;
    }

    /// <summary>A cursor over one candidate of this one (it keeps <see cref="AllowsNull"/> so messages describe the whole position).</summary>
    internal SchemaCursor Narrow(JsonElement candidate) => new(_root, [candidate], AllowsNull, false);

    /// <summary>Resolves a document-local <c>$ref</c> against a schema root.</summary>
    internal static JsonElement Resolve(JsonElement root, string reference)
    {
        if (!reference.StartsWith('#'))
            throw new InvalidOperationException($"Output schema reference '{reference}' is not document-local.");
        var target = root;
        if (reference.Length > 1)
        {
            foreach (var encoded in reference.Substring(2).Split('/'))
            {
                var segment = encoded.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                target = target.ValueKind switch
                {
                    JsonValueKind.Object when target.TryGetProperty(segment, out var child) => child,
                    JsonValueKind.Array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                        index < target.GetArrayLength() => target[index],
                    _ => throw new InvalidOperationException($"Output schema reference '{reference}' cannot be resolved.")
                };
            }
        }
        return target;
    }

    internal static bool AllowsType(JsonElement schema, string type)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return false;
        if (!schema.TryGetProperty("type", out var declared))
            return type == "object" ? schema.TryGetProperty("properties", out _) : type == "array" && schema.TryGetProperty("items", out _);
        return declared.ValueKind switch
        {
            JsonValueKind.String => declared.GetString() == type,
            JsonValueKind.Array => declared.EnumerateArray().Any(item => item.GetString() == type),
            _ => false
        };
    }

    private sealed class Builder(JsonElement root)
    {
        private readonly List<JsonElement> _schemas = [];
        private bool _allowsNull;
        private bool _unknown;

        public void Open() => _unknown = true;

        public SchemaCursor Build() => new(root, _schemas, _allowsNull, _unknown);

        public void Add(JsonElement schema, int depth, bool inUnion)
        {
            if (depth > MaximumReferenceDepth)
                throw new InvalidOperationException("The output schema references itself without reaching a shape.");
            if (schema.ValueKind == JsonValueKind.Object)
            {
                if (schema.TryGetProperty("$ref", out var reference))
                {
                    Add(Resolve(root, reference.GetString()!), depth + 1, inUnion);
                    return;
                }
                var expanded = false;
                foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
                {
                    if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array)
                    {
                        expanded = true;
                        foreach (var branch in branches.EnumerateArray())
                            Add(branch, depth + 1, keyword != "allOf");
                    }
                }
                if (expanded && !schema.TryGetProperty("properties", out _) && !schema.TryGetProperty("type", out _))
                    return;
            }

            if (IsUnconstrained(schema))
            {
                _unknown = true;
                return;
            }
            if (inUnion && IsNullOnly(schema))
            {
                _allowsNull = true;
                return;
            }
            if (SchemaAllowsNull(schema))
                _allowsNull = true;
            _schemas.Add(schema);
        }
    }

    private static bool SchemaAllowsNull(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return false;
        if (schema.TryGetProperty("nullable", out var nullable) && nullable.ValueKind == JsonValueKind.True)
            return true;
        if (schema.TryGetProperty("type", out var type) &&
            (type.ValueKind == JsonValueKind.String && type.GetString() == "null" ||
             type.ValueKind == JsonValueKind.Array && type.EnumerateArray().Any(static item => item.GetString() == "null")))
            return true;
        return schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array &&
            values.EnumerateArray().Any(static value => value.ValueKind == JsonValueKind.Null);
    }

    private static bool IsUnconstrained(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.True ||
        schema.ValueKind == JsonValueKind.Object &&
        !schema.TryGetProperty("type", out _) &&
        !schema.TryGetProperty("properties", out _) &&
        !schema.TryGetProperty("items", out _) &&
        !schema.TryGetProperty("$ref", out _) &&
        !schema.TryGetProperty("anyOf", out _) &&
        !schema.TryGetProperty("oneOf", out _) &&
        !schema.TryGetProperty("allOf", out _) &&
        !schema.TryGetProperty("enum", out _) &&
        !schema.TryGetProperty("const", out _);

    private static bool IsNullOnly(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object &&
        schema.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String &&
        type.GetString() == "null";
}
