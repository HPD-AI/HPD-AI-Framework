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
