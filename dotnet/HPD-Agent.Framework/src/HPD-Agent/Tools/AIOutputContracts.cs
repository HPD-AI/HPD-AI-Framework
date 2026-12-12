using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The declared JSON shape of a function's result: the function's <see cref="AIFunctionDeclaration.ReturnJsonSchema"/>,
/// read as a contract that result paths are checked against and published values are validated against.
/// </summary>
/// <remarks>
/// Source-generated tools declare one for every result type the generator can describe, following
/// the serializer that writes the result. A function without one declares no shape: callers can use
/// its result only as a whole value.
/// <code>
/// if (AIOutputContract.TryGet(function, out var output))
/// {
///     var check = output.CheckPath("items[0].url");   // or "items.0.url"
///     if (!check.IsValid) return check.Message;       // "'items[0].urls' is not in ..."
///     var errors = output.Validate(publishedValue);   // empty when the value matches
/// }
/// </code>
/// </remarks>
public sealed class AIOutputContract
{
    private const int MaximumReferenceDepth = 64;
    private static readonly ConditionalWeakTable<AIFunctionDeclaration, AIOutputContract?> Contracts = new();
    private readonly JsonElement _root;

    private AIOutputContract(JsonElement schema)
    {
        _root = schema;
    }

    /// <summary>Gets the detached output schema.</summary>
    public JsonElement JsonSchema => _root;

    /// <summary>Creates an output contract from a JSON Schema document.</summary>
    /// <param name="schema">An object or boolean JSON Schema.</param>
    /// <returns>The output contract.</returns>
    public static AIOutputContract Create(JsonElement schema)
    {
        if (schema.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("An output schema must be a JSON object or boolean.", nameof(schema));
        return new(schema.Clone());
    }

    /// <summary>Gets the output contract a function declares, if it declares one.</summary>
    /// <param name="function">The function.</param>
    /// <param name="contract">The function's output contract.</param>
    /// <returns><see langword="true"/> when the function declares an output shape.</returns>
    public static bool TryGet(AIFunctionDeclaration function, [NotNullWhen(true)] out AIOutputContract? contract)
    {
        ArgumentNullException.ThrowIfNull(function);
        contract = Contracts.GetValue(function, static declaration =>
            declaration.ReturnJsonSchema is { } schema ? Create(schema) : null);
        return contract is not null;
    }

    /// <summary>
    /// Resolves the output schema of a generated function. The generator describes results as HPD's
    /// default tool-result serializer writes them; with custom serializer options the schema is
    /// created from the same <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo"/> the
    /// result is serialized with, so the two cannot disagree.
    /// </summary>
    /// <param name="generatedSchema">The compile-time output schema.</param>
    /// <param name="resultType">The declared result type.</param>
    /// <param name="serializerOptions">The tool's custom serializer options, or <see langword="null"/> for the default.</param>
    /// <returns>The output schema, or <see langword="null"/> when the options carry no metadata for the result type.</returns>
    public static JsonElement? ResolveGeneratedSchema(
        string generatedSchema,
        Type resultType,
        JsonSerializerOptions? serializerOptions)
    {
        ArgumentException.ThrowIfNullOrEmpty(generatedSchema);
        ArgumentNullException.ThrowIfNull(resultType);
        // String results are published as text without the serializer.
        if (serializerOptions is null || resultType == typeof(string))
        {
            using var document = JsonDocument.Parse(generatedSchema);
            return document.RootElement.Clone();
        }

        // Without metadata the result cannot be serialized either, so there is no shape to declare.
        if (!serializerOptions.TryGetTypeInfo(resultType, out var typeInfo))
            return null;
        return AIJsonUtilities.CreateJsonSchema(typeInfo.Type, serializerOptions: serializerOptions);
    }

    /// <summary>
    /// Checks that a path names a value inside this output shape.
    /// </summary>
    /// <param name="path">
    /// A path relative to the result: field names separated by dots, with list indexes as
    /// <c>[0]</c> or as a numeric segment (<c>items[0].url</c>, <c>items.0.url</c>). Empty means the whole value.
    /// </param>
    /// <returns>The check result, with the candidate schemas at the path when it is valid.</returns>
    public AIOutputPathResult CheckPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!TryParsePath(path, out var segments, out var parseError))
            return AIOutputPathResult.Invalid("invalid_path", parseError!);

        var current = Expand(_root);
        var walked = new StringBuilder();
        foreach (var segment in segments)
        {
            if (current.Any(IsUnconstrained))
                return AIOutputPathResult.Valid([]);

            var next = new List<JsonElement>();
            var fields = new SortedSet<string>(StringComparer.Ordinal);
            var sawArray = false;
            var sawObject = false;
            foreach (var schema in current)
            {
                if (segment.Index is { } && AllowsType(schema, "array"))
                {
                    sawArray = true;
                    if (schema.TryGetProperty("items", out var items))
                        next.AddRange(Expand(items));
                    else
                        return AIOutputPathResult.Valid([]);
                }
                else if (segment.Name is { } name && AllowsType(schema, "object"))
                {
                    sawObject = true;
                    if (schema.TryGetProperty("properties", out var properties) &&
                        properties.ValueKind == JsonValueKind.Object &&
                        properties.TryGetProperty(name, out var property))
                    {
                        next.AddRange(Expand(property));
                        continue;
                    }

                    if (schema.TryGetProperty("properties", out properties) && properties.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var declared in properties.EnumerateObject())
                            fields.Add(declared.Name);
                    }

                    if (!schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind == JsonValueKind.True)
                        return AIOutputPathResult.Valid([]);
                    if (additional.ValueKind == JsonValueKind.Object)
                        next.AddRange(Expand(additional));
                }
            }

            var here = walked.Length == 0 ? "the result" : "'" + walked + "'";
            AppendSegment(walked, segment);
            if (next.Count == 0)
            {
                string message;
                if (segment.Name is { } missing && sawObject)
                {
                    message = $"'{path}' is not in this tool's output: {here} has no field '{missing}'.";
                    if (fields.Count != 0)
                        message += " Its fields are " + string.Join(", ", fields.Select(static field => "'" + field + "'")) + ".";
                }
                else if (segment.Name is not null && current.Any(schema => AllowsType(schema, "array")))
                {
                    message = $"'{path}' is not in this tool's output: {here} is a list; select an item with an index such as [0].";
                }
                else if (segment.Index is not null && !sawArray)
                {
                    message = $"'{path}' is not in this tool's output: {here} is not a list.";
                }
                else
                {
                    message = $"'{path}' is not in this tool's output: {here} has no fields.";
                }
                return AIOutputPathResult.Invalid("invalid_path", message);
            }

            current = next;
        }

        return AIOutputPathResult.Valid(current);
    }

    /// <summary>Validates a published value against this output shape.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The validation errors; empty when the value matches.</returns>
    public IReadOnlyList<ValidationError> Validate(JsonElement value)
    {
        var errors = new List<ValidationError>();
        ValidateNode(_root, value, string.Empty, errors, depth: 0);
        return errors;
    }

    private void ValidateNode(JsonElement schema, JsonElement value, string path, List<ValidationError> errors, int depth)
    {
        if (depth > MaximumReferenceDepth)
        {
            errors.Add(Error(path, "max_depth_exceeded", "The value is nested too deeply to validate."));
            return;
        }

        if (schema.ValueKind == JsonValueKind.True)
            return;
        if (schema.ValueKind == JsonValueKind.False)
        {
            errors.Add(Error(path, "value_not_allowed", "No value is allowed here."));
            return;
        }
        if (schema.ValueKind != JsonValueKind.Object)
            return;

        if (schema.TryGetProperty("$ref", out var reference))
        {
            ValidateNode(Resolve(reference.GetString()!), value, path, errors, depth + 1);
            if (errors.Count != 0)
                return;
        }

        if (schema.TryGetProperty("anyOf", out var anyOf) && !MatchesBranches(anyOf, value, path, errors, depth, exactlyOne: false))
            return;
        if (schema.TryGetProperty("oneOf", out var oneOf) && !MatchesBranches(oneOf, value, path, errors, depth, exactlyOne: true))
            return;
        if (schema.TryGetProperty("allOf", out var allOf))
        {
            foreach (var branch in allOf.EnumerateArray())
                ValidateNode(branch, value, path, errors, depth + 1);
            if (errors.Count != 0)
                return;
        }

        if (schema.TryGetProperty("type", out _) && !TypeMatches(schema, value))
        {
            errors.Add(Error(path, "invalid_json_kind", $"Expected {DescribeTypes(schema)}, found {DescribeKind(value)}."));
            return;
        }

        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, value))
        {
            errors.Add(Error(path, "invalid_const_value", "Value does not match the required constant."));
            return;
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array &&
            !allowed.EnumerateArray().Any(candidate => JsonElement.DeepEquals(candidate, value)))
        {
            errors.Add(Error(path, "invalid_enum_value", "Value is not one of the allowed values."));
            return;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            schema.TryGetProperty("properties", out var properties);
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in required.EnumerateArray().Select(static item => item.GetString()!))
                {
                    if (!value.TryGetProperty(name, out _))
                        errors.Add(Error(Append(path, name), "missing_required_property", $"Required property '{name}' is missing."));
                }
            }

            schema.TryGetProperty("additionalProperties", out var additional);
            foreach (var property in value.EnumerateObject())
            {
                var propertyPath = Append(path, property.Name);
                if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(property.Name, out var propertySchema))
                    ValidateNode(propertySchema, property.Value, propertyPath, errors, depth + 1);
                else if (additional.ValueKind == JsonValueKind.False)
                    errors.Add(Error(propertyPath, "unknown_property", $"Property '{property.Name}' is not part of this output."));
                else if (additional.ValueKind == JsonValueKind.Object)
                    ValidateNode(additional, property.Value, propertyPath, errors, depth + 1);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
                ValidateNode(items, item, $"{path}[{index++}]", errors, depth + 1);
        }
    }

    private bool MatchesBranches(JsonElement branches, JsonElement value, string path, List<ValidationError> errors, int depth, bool exactlyOne)
    {
        var matches = 0;
        List<ValidationError>? firstErrors = null;
        foreach (var branch in branches.EnumerateArray())
        {
            var branchErrors = new List<ValidationError>();
            ValidateNode(branch, value, path, branchErrors, depth + 1);
            if (branchErrors.Count == 0)
                matches++;
            else
                firstErrors ??= branchErrors;
        }

        if (matches == 0)
        {
            errors.AddRange(firstErrors ?? [Error(path, "no_union_branch_matches", "The value does not match any allowed shape.")]);
            return false;
        }
        if (exactlyOne && matches > 1)
        {
            errors.Add(Error(path, "ambiguous_union_branch", "The value matches more than one allowed shape."));
            return false;
        }
        return true;
    }

    private List<JsonElement> Expand(JsonElement schema) => Expand(schema, 0);

    private List<JsonElement> Expand(JsonElement schema, int depth)
    {
        if (depth > MaximumReferenceDepth)
            throw new InvalidOperationException("The output schema references itself without reaching a shape.");
        if (schema.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("$ref", out var reference))
                return Expand(Resolve(reference.GetString()!), depth + 1);
            foreach (var keyword in new[] { "anyOf", "oneOf" })
            {
                if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array)
                {
                    return branches.EnumerateArray()
                        .SelectMany(branch => Expand(branch, depth + 1))
                        .Where(static branch => !IsNullOnly(branch))
                        .ToList();
                }
            }
        }
        return [schema];
    }

    private JsonElement Resolve(string reference)
    {
        if (!reference.StartsWith('#'))
            throw new InvalidOperationException($"Output schema reference '{reference}' is not document-local.");
        var target = _root;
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

    private static bool IsUnconstrained(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.True ||
        schema.ValueKind == JsonValueKind.Object &&
        !schema.TryGetProperty("type", out _) &&
        !schema.TryGetProperty("properties", out _) &&
        !schema.TryGetProperty("items", out _) &&
        !schema.TryGetProperty("$ref", out _) &&
        !schema.TryGetProperty("anyOf", out _) &&
        !schema.TryGetProperty("oneOf", out _) &&
        !schema.TryGetProperty("enum", out _) &&
        !schema.TryGetProperty("const", out _);

    private static bool IsNullOnly(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object &&
        schema.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String &&
        type.GetString() == "null";

    private static bool AllowsType(JsonElement schema, string type)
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

    private static bool TypeMatches(JsonElement schema, JsonElement value)
    {
        var declared = schema.GetProperty("type");
        var types = declared.ValueKind == JsonValueKind.Array
            ? declared.EnumerateArray().Select(static item => item.GetString()).ToArray()
            : [declared.GetString()];
        return types.Any(type => type switch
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
        });
    }

    private static string DescribeTypes(JsonElement schema)
    {
        var declared = schema.GetProperty("type");
        var types = declared.ValueKind == JsonValueKind.Array
            ? declared.EnumerateArray().Select(static item => item.GetString()!).ToArray()
            : [declared.GetString()!];
        return string.Join(" or ", types);
    }

    private static string DescribeKind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        _ => "nothing"
    };

    private static ValidationError Error(string path, string code, string message) =>
        new() { Property = path, ErrorCode = code, ErrorMessage = message };

    private static string Append(string path, string name) => path.Length == 0 ? name : path + "." + name;

    private readonly record struct PathSegment(string? Name, int? Index);

    private static void AppendSegment(StringBuilder builder, PathSegment segment)
    {
        if (segment.Index is { } index)
            builder.Append('[').Append(index.ToString(CultureInfo.InvariantCulture)).Append(']');
        else
        {
            if (builder.Length != 0)
                builder.Append('.');
            builder.Append(segment.Name);
        }
    }

    private static bool TryParsePath(string path, out List<PathSegment> segments, out string? error)
    {
        segments = [];
        error = null;
        if (path.Length == 0)
            return true;
        foreach (var part in path.Split('.'))
        {
            var name = part;
            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            if (bracket >= 0)
                name = part.Substring(0, bracket);
            if (name.Length == 0 && bracket != 0)
            {
                error = $"'{path}' is not a valid path: it has an empty segment.";
                return false;
            }

            if (name.Length != 0)
            {
                segments.Add(int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)
                    ? new PathSegment(name, numeric)
                    : new PathSegment(name, null));
            }

            var rest = bracket >= 0 ? part.Substring(bracket) : string.Empty;
            while (rest.Length != 0)
            {
                var close = rest.IndexOf(']', StringComparison.Ordinal);
                if (rest[0] != '[' || close < 2 ||
                    !int.TryParse(rest.AsSpan(1, close - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                {
                    error = $"'{path}' is not a valid path: list indexes are written as [0].";
                    return false;
                }
                segments.Add(new PathSegment(null, index));
                rest = rest.Substring(close + 1);
            }
        }

        return true;
    }
}

/// <summary>The result of checking a path against an <see cref="AIOutputContract"/>.</summary>
public sealed record AIOutputPathResult
{
    private AIOutputPathResult(bool isValid, string? errorCode, string? message, IReadOnlyList<JsonElement> schemas)
    {
        IsValid = isValid;
        ErrorCode = errorCode;
        Message = message;
        Schemas = schemas;
    }

    /// <summary>Gets whether the path names a value inside the output shape.</summary>
    public bool IsValid { get; }

    /// <summary>Gets the stable error code when the path is invalid.</summary>
    public string? ErrorCode { get; }

    /// <summary>Gets a message for the model explaining why the path is invalid.</summary>
    public string? Message { get; }

    /// <summary>
    /// Gets the candidate schemas of the value at the path; empty when the shape below the path is
    /// unconstrained, so any further path is accepted.
    /// </summary>
    public IReadOnlyList<JsonElement> Schemas { get; }

    internal static AIOutputPathResult Valid(IReadOnlyList<JsonElement> schemas) => new(true, null, null, schemas);

    internal static AIOutputPathResult Invalid(string code, string message) => new(false, code, message, []);
}

/// <summary>
/// Renders a function's <see cref="AIFunctionDeclaration.ReturnJsonSchema"/> as compact, one-line
/// type text for a tool description, e.g. <c>{ items?: { id: string, updated: datetime }[], total: integer }</c>.
/// </summary>
/// <remarks>
/// <para>
/// The text is a small notation, not JSON Schema, and carries no descriptions or titles. Each form
/// corresponds to exactly one ToolGraph path form, and no other forms are written:
/// </para>
/// <list type="bullet">
/// <item><c>{ a: T }</c>: an object with properties, in schema order. A name that is not a simple identifier is JSON-quoted.</item>
/// <item><c>b?: U</c>: a property not listed in <c>required</c>. Without <c>required</c> every property is optional.</item>
/// <item><c>U | null</c>: a value that may be null (<c>type: [.., "null"]</c>, a <c>{"type":"null"}</c> branch of
/// <c>anyOf</c>/<c>oneOf</c>, a <c>null</c> enum value, or <c>nullable: true</c>). Optional and nullable are independent.</item>
/// <item><c>T[]</c>: an array; a union element is parenthesised, <c>(a | b)[]</c>. Tuple <c>prefixItems</c> render as an
/// array of the union of their items.</item>
/// <item><c>{ [key]: T }</c>: an object whose free keys hold <c>T</c> (<c>additionalProperties</c> with a schema); beside
/// properties it is the last member.</item>
/// <item><c>"a" | "b"</c>: an enumeration; <c>const</c> renders like a one-value enumeration. Values are JSON literals.</item>
/// <item>Scalars <c>string</c>, <c>integer</c>, <c>number</c>, <c>boolean</c>, <c>null</c>; a string <c>format</c> replaces
/// <c>string</c> with its name, with <c>date-time</c> written <c>datetime</c>.</item>
/// <item><c>unknown</c>: no schema, <c>{}</c>, <c>true</c>, <c>false</c>, an array without <c>items</c> (<c>unknown[]</c>), an
/// object with neither properties nor a free-key schema, and anything not otherwise representable.</item>
/// <item><c>a | b</c>: <c>anyOf</c>, <c>oneOf</c> and type arrays; duplicate members are written once. <c>allOf</c> of
/// objects is merged into one object; any other <c>allOf</c> renders its single member or <c>unknown</c>.</item>
/// <item><c>Name</c>: a <c>$ref</c> to a shape defined under <c>$defs</c> (or <c>definitions</c>). Each referenced
/// definition is spelled out once after the main shape, in first-reference order, separated by <c>; </c>:
/// <c>Issue[]; Issue = { id: string, parent?: Issue | null }</c>. Recursive definitions therefore terminate. A root that
/// repeats one of its own definitions (as generated recursive results do) renders as that name. Other
/// document-local references are rendered inline.</item>
/// <item><c>…</c> (U+2026): an object or array nested deeper than the depth limit (each definition starts at
/// depth 0), or the end of text cut at the character cap; cut text is never longer than the cap.</item>
/// </list>
/// <para>Rendering only walks the <see cref="JsonElement"/>, so it is deterministic and trimming/AOT safe.</para>
/// </remarks>
internal static class ResultShapeText
{
    /// <summary>The default number of nested object and array levels rendered before <c>…</c>.</summary>
    internal const int DefaultMaxDepth = 6;

    /// <summary>The default maximum length of the rendered text.</summary>
    internal const int DefaultMaxChars = 600;

    internal const string Unknown = "unknown";
    internal const string Ellipsis = "…";

    private static readonly JsonWriterOptions LiteralWriterOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Renders a result schema as compact type text.</summary>
    /// <param name="schema">The result's JSON Schema; none renders <c>unknown</c>.</param>
    /// <param name="maxDepth">How many levels of nested objects and arrays are rendered; deeper ones render <c>…</c>.</param>
    /// <param name="maxChars">The maximum length of the text.</param>
    /// <returns>The type text.</returns>
    internal static string Render(JsonElement? schema, int maxDepth = DefaultMaxDepth, int maxChars = DefaultMaxChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDepth);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        if (schema is not { } root || root.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return Cap(Unknown, maxChars);

        var renderer = new Renderer(root, maxDepth);
        var text = new StringBuilder(renderer.RenderRoot());
        for (var index = 0; index < renderer.Definitions.Count; index++)
        {
            var (name, body) = renderer.Definitions[index];
            text.Append("; ").Append(name).Append(" = ").Append(renderer.Render(body, 0).Text);
        }
        return Cap(text.ToString(), maxChars);
    }

    /// <summary>Renders the description line for a result schema: <c>Returns: </c> and its type text.</summary>
    /// <param name="schema">The result's JSON Schema; none renders <c>Returns: unknown</c>.</param>
    /// <returns>The line.</returns>
    internal static string DescriptionLine(JsonElement? schema) => "Returns: " + Render(schema);

    private static string Cap(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;
        var cut = maxChars - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text.Substring(0, cut) + Ellipsis;
    }

    /// <summary>A rendered value: its non-null union members, and whether it also admits null.</summary>
    private readonly record struct Piece(string[] Members, bool Nullable = false)
    {
        private int Count => Members.Length + (Nullable ? 1 : 0);
        public string Text => Members.Length == 0
            ? (Nullable ? "null" : Unknown)
            : string.Join(" | ", Members) + (Nullable ? " | null" : string.Empty);
        public string Grouped => Count > 1 ? "(" + Text + ")" : Text;
        public static Piece Of(string member) => new([member]);
    }

    private sealed class Renderer(JsonElement root, int maxDepth)
    {
        private static readonly Piece NullOnly = new([], Nullable: true);
        private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
        private readonly HashSet<string> _usedNames = new(StringComparer.Ordinal);

        public List<(string Name, JsonElement Body)> Definitions { get; } = [];

        public string RenderRoot()
        {
            // A generated recursive result repeats its definition at the root: name it instead.
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var container in new[] { "$defs", "definitions" })
                {
                    if (!root.TryGetProperty(container, out var definitions) || definitions.ValueKind != JsonValueKind.Object)
                        continue;
                    foreach (var definition in definitions.EnumerateObject())
                    {
                        if (SameShape(root, definition.Value))
                            return Name("#/" + container + "/" + Escape(definition.Name), definition.Name, definition.Value);
                    }
                }
            }
            return Render(root, 0).Text;
        }

        public Piece Render(JsonElement schema, int depth)
        {
            var piece = RenderCore(schema, depth);
            return schema.ValueKind == JsonValueKind.Object &&
                schema.TryGetProperty("nullable", out var nullable) && nullable.ValueKind == JsonValueKind.True
                ? Union([piece], nullable: true)
                : piece;
        }

        private Piece RenderCore(JsonElement schema, int depth)
        {
            if (schema.ValueKind != JsonValueKind.Object)
                return Piece.Of(Unknown);

            if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
                return RenderReference(reference.GetString()!, depth);

            if (schema.TryGetProperty("const", out var constant))
                return constant.ValueKind == JsonValueKind.Null ? NullOnly : Piece.Of(Literal(constant));

            if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                var literals = new List<Piece>();
                var nullable = false;
                foreach (var value in values.EnumerateArray())
                {
                    if (value.ValueKind == JsonValueKind.Null)
                        nullable = true;
                    else
                        literals.Add(Piece.Of(Literal(value)));
                }
                return Union(literals, nullable);
            }

            // Branches that only add constraints (such as "required" or "minLength") do not change the shape.
            var ownFields = HasFields(schema);
            foreach (var keyword in new[] { "anyOf", "oneOf" })
            {
                if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array &&
                    !branches.EnumerateArray().All(ConstraintOnly))
                    return Union(branches.EnumerateArray().Select(branch => Render(branch, depth)).ToList(), nullable: false);
            }

            if (schema.TryGetProperty("allOf", out var all) && all.ValueKind == JsonValueKind.Array &&
                (ownFields || !all.EnumerateArray().All(ConstraintOnly)))
                return RenderAllOf(ownFields ? schema : null, all, depth);

            if (schema.TryGetProperty("type", out var type))
            {
                if (type.ValueKind == JsonValueKind.String)
                    return RenderTyped(schema, type.GetString()!, depth);
                if (type.ValueKind == JsonValueKind.Array)
                {
                    var pieces = type.EnumerateArray()
                        .Where(static item => item.ValueKind == JsonValueKind.String)
                        .Select(item => RenderTyped(schema, item.GetString()!, depth))
                        .ToList();
                    return Union(pieces, nullable: false);
                }
            }

            if (schema.TryGetProperty("properties", out _) || schema.TryGetProperty("additionalProperties", out _))
                return RenderTyped(schema, "object", depth);
            if (schema.TryGetProperty("items", out _) || schema.TryGetProperty("prefixItems", out _))
                return RenderTyped(schema, "array", depth);
            if (schema.TryGetProperty("format", out _))
                return RenderTyped(schema, "string", depth);
            return Piece.Of(Unknown);
        }

        private Piece RenderTyped(JsonElement schema, string type, int depth)
        {
            switch (type)
            {
                case "string":
                    if (schema.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String &&
                        format.GetString() is { Length: > 0 } name)
                        return Piece.Of(name == "date-time" ? "datetime" : name);
                    return Piece.Of("string");
                case "integer" or "number" or "boolean":
                    return Piece.Of(type);
                case "null":
                    return NullOnly;
                case "array":
                    return depth >= maxDepth ? Piece.Of(Ellipsis) : RenderArray(schema, depth + 1);
                case "object":
                    return depth >= maxDepth ? Piece.Of(Ellipsis) : RenderObject([schema], depth + 1);
                default:
                    return Piece.Of(Unknown);
            }
        }

        private Piece RenderArray(JsonElement schema, int depth)
        {
            Piece element;
            if (schema.TryGetProperty("prefixItems", out var prefix) && prefix.ValueKind == JsonValueKind.Array)
                element = Union(prefix.EnumerateArray().Select(item => Render(item, depth)).ToList(), nullable: false);
            else if (!schema.TryGetProperty("items", out var items))
                element = Piece.Of(Unknown);
            else if (items.ValueKind == JsonValueKind.Array)
                element = Union(items.EnumerateArray().Select(item => Render(item, depth)).ToList(), nullable: false);
            else
                element = Render(items, depth);
            return Piece.Of(element.Grouped + "[]");
        }

        private Piece RenderObject(IReadOnlyList<JsonElement> parts, int depth)
        {
            var members = new List<string>();
            var required = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in parts)
            {
                if (part.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array)
                {
                    foreach (var name in names.EnumerateArray())
                    {
                        if (name.ValueKind == JsonValueKind.String)
                            required.Add(name.GetString()!);
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? freeKeys = null;
            foreach (var part in parts)
            {
                if (part.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in properties.EnumerateObject())
                    {
                        if (!seen.Add(property.Name))
                            continue;
                        var optional = required.Contains(property.Name) ? string.Empty : "?";
                        members.Add(PropertyName(property.Name) + optional + ": " + Render(property.Value, depth).Text);
                    }
                }
                if (freeKeys is null && part.TryGetProperty("additionalProperties", out var additional) &&
                    additional.ValueKind == JsonValueKind.Object)
                    freeKeys = "[key]: " + Render(additional, depth).Text;
            }

            if (freeKeys is not null)
                members.Add(freeKeys);
            return members.Count == 0 ? Piece.Of(Unknown) : Piece.Of("{ " + string.Join(", ", members) + " }");
        }

        private Piece RenderAllOf(JsonElement? self, JsonElement all, int depth)
        {
            var branches = all.EnumerateArray().Where(static branch => !ConstraintOnly(branch)).ToList();
            var constraints = all.EnumerateArray().Where(ConstraintOnly).ToList();
            if (self is null && branches.Count == 1)
                return Render(branches[0], depth);
            // Merge the schema's own fields and its object branches (directly or through a reference) into one
            // object; branches that only add constraints are skipped.
            var parts = new List<JsonElement>();
            if (self is { } own)
                parts.Add(own);
            foreach (var branch in branches)
            {
                var target = branch;
                if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty("$ref", out var reference) &&
                    reference.ValueKind == JsonValueKind.String && !TryResolve(reference.GetString()!, out target))
                    return Piece.Of(Unknown);
                if (!HasFields(target))
                    return Piece.Of(Unknown);
                parts.Add(target);
            }
            if (parts.Count == 0)
                return Piece.Of(Unknown);
            // A constraint-only branch can still make fields required.
            parts.AddRange(constraints);
            return depth >= maxDepth ? Piece.Of(Ellipsis) : RenderObject(parts, depth + 1);
        }

        private Piece RenderReference(string reference, int depth)
        {
            if (TryDefinition(reference, out var name, out var body))
                return Piece.Of(Name(reference, name, body));
            if (depth >= maxDepth)
                return Piece.Of(Ellipsis);
            return TryResolve(reference, out var target) ? Render(target, depth + 1) : Piece.Of(Unknown);
        }

        private string Name(string reference, string name, JsonElement body)
        {
            if (_names.TryGetValue(reference, out var existing))
                return existing;
            var unique = name;
            for (var suffix = 2; !_usedNames.Add(unique); suffix++)
                unique = name + suffix.ToString(CultureInfo.InvariantCulture);
            _names.Add(reference, unique);
            Definitions.Add((unique, body));
            return unique;
        }

        private bool TryDefinition(string reference, out string name, out JsonElement body)
        {
            name = string.Empty;
            body = default;
            foreach (var container in new[] { "$defs", "definitions" })
            {
                var prefix = "#/" + container + "/";
                if (!reference.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                var encoded = reference.Substring(prefix.Length);
                if (encoded.Length == 0 || encoded.Contains('/', StringComparison.Ordinal))
                    return false;
                name = Unescape(encoded);
                return root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty(container, out var definitions) &&
                    definitions.ValueKind == JsonValueKind.Object &&
                    definitions.TryGetProperty(name, out body);
            }
            return false;
        }

        private bool TryResolve(string reference, out JsonElement target)
        {
            target = root;
            if (!reference.StartsWith('#'))
                return false;
            if (reference.Length == 1)
                return true;
            if (reference[1] != '/')
                return false;
            foreach (var encoded in reference.Substring(2).Split('/'))
            {
                var segment = Unescape(encoded);
                if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty(segment, out var child))
                    target = child;
                else if (target.ValueKind == JsonValueKind.Array &&
                    int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                    index < target.GetArrayLength())
                    target = target[index];
                else
                    return false;
            }
            return true;
        }

        /// <summary>Joins members into one union, writing each member once and any null as a final <c>| null</c>.</summary>
        private static Piece Union(List<Piece> pieces, bool nullable)
        {
            var members = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var piece in pieces)
            {
                nullable |= piece.Nullable;
                // A nested union contributes its members, so they stay flat and unique.
                foreach (var member in piece.Members)
                {
                    if (seen.Add(member))
                        members.Add(member);
                }
            }

            if (members.Count == 0 && !nullable)
                return Piece.Of(Unknown);
            return new([.. members], nullable);
        }

        private static bool HasFields(JsonElement schema) =>
            schema.ValueKind == JsonValueKind.Object &&
            (schema.TryGetProperty("properties", out _) || schema.TryGetProperty("additionalProperties", out _));

        /// <summary>Whether a branch only constrains values (such as <c>required</c>) and declares no shape of its own.</summary>
        private static bool ConstraintOnly(JsonElement branch) =>
            branch.ValueKind == JsonValueKind.Object &&
            !branch.EnumerateObject().Any(static keyword => keyword.Name is
                "type" or "properties" or "additionalProperties" or "items" or "prefixItems" or "$ref" or "enum" or
                "const" or "anyOf" or "oneOf" or "allOf" or "format" or "nullable");

        private static bool SameShape(JsonElement root, JsonElement definition)
        {
            if (definition.ValueKind != JsonValueKind.Object)
                return false;
            var rootMembers = Shape(root).ToList();
            var definitionMembers = Shape(definition).ToList();
            return rootMembers.Count == definitionMembers.Count &&
                rootMembers.Zip(definitionMembers).All(static pair =>
                    pair.First.Name == pair.Second.Name && JsonElement.DeepEquals(pair.First.Value, pair.Second.Value));

            static IEnumerable<JsonProperty> Shape(JsonElement schema) =>
                schema.EnumerateObject().Where(static property => property.Name is not
                    ("$defs" or "definitions" or "$schema" or "$id" or "title" or "description"));
        }

        private static string PropertyName(string name)
        {
            var simple = name.Length != 0 && (char.IsAsciiLetter(name[0]) || name[0] is '_' or '$');
            for (var index = 1; simple && index < name.Length; index++)
                simple = char.IsAsciiLetterOrDigit(name[index]) || name[index] is '_' or '$';
            return simple ? name : Literal(name);
        }

        private static string Literal(string value)
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, LiteralWriterOptions))
                writer.WriteStringValue(value);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        private static string Literal(JsonElement value)
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, LiteralWriterOptions))
                value.WriteTo(writer);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        private static string Escape(string segment) =>
            segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

        private static string Unescape(string segment) =>
            segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
    }
}
