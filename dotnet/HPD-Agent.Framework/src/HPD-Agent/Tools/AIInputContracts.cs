using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HPD.Agent;

/// <summary>Marks a partial CLR type for reusable, source-generated AI input-contract generation.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class AIInputContractAttribute : Attribute;

/// <summary>Describes one reusable AI input contract.</summary>
public interface IAIInputContract
{
    /// <summary>Gets the CLR value type, or <see langword="null"/> for a data-driven contract.</summary>
    Type? BoundType { get; }

    /// <summary>Gets the immutable canonical JSON Schema.</summary>
    JsonElement JsonSchema { get; }

    /// <summary>Gets the stable SHA-256 fingerprint of the canonical schema.</summary>
    string CanonicalSchemaFingerprint { get; }

    /// <summary>Validates, binds, and canonicalizes one model argument object.</summary>
    AIFunctionBindingResult Bind(JsonElement arguments);
}

/// <summary>Describes one reusable AI input contract producing <typeparamref name="T"/>.</summary>
/// <typeparam name="T">The generated CLR input type.</typeparam>
public interface IAIInputContract<T> : IAIInputContract;

/// <summary>Creates reusable generated AI input contracts without reflection.</summary>
public static class AIInputContract
{
    /// <summary>Combines a generated direct CLR binder with HPD canonical-schema validation and writing.</summary>
    /// <typeparam name="T">The generated CLR input type.</typeparam>
    /// <param name="schema">The generated HPD canonical schema.</param>
    /// <param name="binder">The generated reflection-free binder.</param>
    /// <returns>A reusable typed input contract.</returns>
    public static IAIInputContract<T> Create<T>(
        JsonElement schema,
        Func<JsonElement, T> binder) =>
        new GeneratedContract<T>(
            CanonicalJsonInputContract.Create(schema),
            binder ?? throw new ArgumentNullException(nameof(binder)));

    /// <summary>Writes a generated contract's canonical schema to a UTF-8 JSON writer.</summary>
    /// <param name="contract">The explicit generated input contract.</param>
    /// <param name="writer">The destination JSON writer.</param>
    public static void WriteSchema(IAIInputContract contract, Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(writer);
        contract.JsonSchema.WriteTo(writer);
    }

    /// <summary>Writes a generated contract's canonical schema as UTF-8 JSON.</summary>
    /// <param name="contract">The explicit generated input contract.</param>
    /// <param name="destination">The writable destination stream.</param>
    /// <param name="cancellationToken">Cancels asynchronous flushing.</param>
    public static async ValueTask WriteSchemaAsync(
        IAIInputContract contract,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        using var writer = new Utf8JsonWriter(destination);
        WriteSchema(contract, writer);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Atomically exports a generated contract to a deterministic canonical-schema sidecar.</summary>
    /// <param name="contract">The explicit generated input contract.</param>
    /// <param name="outputPath">The destination schema path.</param>
    /// <param name="cancellationToken">Cancels schema writing.</param>
    public static async ValueTask ExportSchemaAsync(
        IAIInputContract contract,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var fullOutputPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException("The output path has no parent directory.", nameof(outputPath));
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            "." + Path.GetFileName(fullOutputPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await WriteSchemaAsync(contract, stream, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporaryPath, fullOutputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private sealed class GeneratedContract<T>(
        CanonicalJsonInputContract canonical,
        Func<JsonElement, T> binder) : IAIInputContract<T>
    {
        public Type? BoundType => typeof(T);
        public JsonElement JsonSchema => canonical.JsonSchema;
        public string CanonicalSchemaFingerprint => canonical.CanonicalSchemaFingerprint;

        public AIFunctionBindingResult Bind(JsonElement arguments)
        {
            var normalized = canonical.Bind(arguments);
            if (normalized.Errors.Count != 0) return normalized;
            try
            {
                return AIFunctionBindingResult.Success(binder(normalized.EffectiveJson), normalized.EffectiveJson);
            }
            catch (HPDToolArgumentException exception)
            {
                return AIFunctionBindingResult.Failure(exception.ToValidationError());
            }
        }
    }
}

internal sealed class CanonicalJsonInputContract : IAIInputContract
{
    private const int MaximumSchemaBytes = 262_144;
    private const int MaximumDepth = 32;
    private const int MaximumNodes = 2_048;
    private const int MaximumProperties = 512;
    private readonly JsonElement _schema;
    private readonly ContractNode _root;

    private CanonicalJsonInputContract(JsonElement schema, ContractNode root)
    {
        _schema = schema;
        _root = root;
        CanonicalSchemaFingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(schema.GetRawText()))).ToLowerInvariant();
    }

    public Type? BoundType => null;
    public JsonElement JsonSchema => _schema;
    public string CanonicalSchemaFingerprint { get; }

    public static CanonicalJsonInputContract Create(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("A script input schema is required.");
        var normalized = Normalize(schema);
        var nodeCount = 0;
        var definitions = SchemaDefinitions.Read(normalized);
        var root = ContractNode.Compile(normalized, "$", isRoot: true, depth: 0, ref nodeCount, definitions);
        definitions.CompileAll(ref nodeCount);
        return new(normalized, root);
    }

    /// <summary>The root <c>$defs</c> of a schema, compiled once and resolved by local references.</summary>
    private sealed class SchemaDefinitions
    {
        private readonly Dictionary<string, JsonElement> _schemas;
        private readonly Dictionary<string, ContractNode> _compiled = new(StringComparer.Ordinal);

        private SchemaDefinitions(Dictionary<string, JsonElement> schemas) => _schemas = schemas;

        public static SchemaDefinitions Read(JsonElement root)
        {
            var schemas = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("$defs", out var defs))
            {
                if (defs.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Schema '$.$defs' must be an object.");
                foreach (var definition in defs.EnumerateObject())
                    schemas.Add(definition.Name, definition.Value);
            }
            return new(schemas);
        }

        public string Require(string reference, string path)
        {
            const string prefix = "#/$defs/";
            if (!reference.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException($"Schema '{path}' may reference only root definitions ('#/$defs/<name>').");
            var name = reference.Substring(prefix.Length).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (!_schemas.ContainsKey(name))
                throw new InvalidDataException($"Schema '{path}' references undeclared definition '{name}'.");
            return name;
        }

        public ContractNode Get(string name) => _compiled[name];

        public void CompileAll(ref int nodeCount)
        {
            foreach (var (name, schema) in _schemas)
                _compiled[name] = ContractNode.Compile(schema, "$.$defs." + name, isRoot: false, depth: 1, ref nodeCount, this);
        }
    }

    private static JsonElement Normalize(JsonElement schema)
    {
        if (Encoding.UTF8.GetByteCount(schema.GetRawText()) > MaximumSchemaBytes)
            throw new InvalidDataException($"Script input schemas cannot exceed {MaximumSchemaBytes} UTF-8 bytes.");
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteNormalized(schema, writer);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteNormalized(JsonElement value, Utf8JsonWriter writer)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var properties = value.EnumerateObject().ToArray();
                if (properties.Select(static property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                    throw new InvalidDataException("Script input schemas cannot contain duplicate object properties.");
                foreach (var property in properties.OrderBy(static property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteNormalized(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    WriteNormalized(item, writer);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    public AIFunctionBindingResult Bind(JsonElement arguments)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
                _root.WriteEffective(arguments, writer, string.Empty);
            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            var effective = document.RootElement.Clone();
            return AIFunctionBindingResult.Success(effective, effective);
        }
        catch (HPDToolArgumentException exception)
        {
            return AIFunctionBindingResult.Failure(exception.ToValidationError());
        }
    }

    private abstract class ContractNode
    {
        protected ContractNode(JsonElement? defaultValue) => DefaultValue = defaultValue?.Clone();
        public JsonElement? DefaultValue { get; }
        public abstract void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path);

        public static ContractNode Compile(
            JsonElement schema,
            string path,
            bool isRoot,
            int depth,
            ref int nodeCount,
            SchemaDefinitions definitions)
        {
            if (depth > MaximumDepth)
                throw new InvalidDataException($"Schema '{path}' exceeds the maximum depth of {MaximumDepth}.");
            if (++nodeCount > MaximumNodes)
                throw new InvalidDataException($"A script input schema cannot contain more than {MaximumNodes} contract nodes.");
            if (schema.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Script input schema '{path}' must be an object.");
            JsonElement? defaultValue = schema.TryGetProperty("default", out var defaultJson) ? defaultJson : null;
            if (schema.TryGetProperty("$ref", out var reference))
            {
                ValidateKeywords(schema, path, "$ref");
                if (reference.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException($"Schema '{path}.$ref' must be a string.");
                return new ReferenceNode(definitions.Require(reference.GetString()!, path), definitions);
            }

            if (schema.TryGetProperty("anyOf", out var anyOf))
            {
                ValidateKeywords(schema, path, "anyOf", "description", "default");
                if (anyOf.ValueKind != JsonValueKind.Array || anyOf.GetArrayLength() == 0)
                    throw new InvalidDataException($"Schema '{path}.anyOf' must contain at least one branch.");
                var anyAllowsNull = false;
                var anyBranches = new List<ContractNode>();
                var anyIndex = 0;
                foreach (var branch in anyOf.EnumerateArray())
                {
                    if (IsNullOnlySchema(branch))
                        anyAllowsNull = true;
                    else
                        anyBranches.Add(Compile(branch, $"{path}.anyOf[{anyIndex}]", isRoot, depth + 1, ref nodeCount, definitions));
                    anyIndex++;
                }
                if (anyBranches.Count == 0)
                    throw new InvalidDataException($"Schema '{path}.anyOf' must contain a non-null branch.");
                return ValidateDefault(new AnyOfNode(anyBranches.ToArray(), anyAllowsNull, defaultValue), path);
            }

            if (!schema.TryGetProperty("oneOf", out _) && !schema.TryGetProperty("type", out _))
            {
                // A schema without a type is an opaque JSON value: any JSON is accepted as is.
                ValidateKeywords(schema, path, "description", "default");
                return new AnyValueNode(defaultValue);
            }

            if (schema.TryGetProperty("oneOf", out var oneOf))
            {
                if (isRoot)
                    ValidateKeywords(schema, path, "oneOf", "description", "default", "$defs");
                else
                    ValidateKeywords(schema, path, "oneOf", "description", "default");
                if (oneOf.ValueKind != JsonValueKind.Array || oneOf.GetArrayLength() == 0)
                    throw new InvalidDataException($"Schema '{path}.oneOf' must contain at least one branch.");
                var branches = new List<ContractNode>();
                var branchIndex = 0;
                foreach (var branch in oneOf.EnumerateArray())
                    branches.Add(Compile(branch, $"{path}.oneOf[{branchIndex++}]", isRoot, depth + 1, ref nodeCount, definitions));
                var branchContracts = branches.ToArray();
                return ValidateDefault(
                    (ContractNode?)TryCreateDiscriminatedUnion(branchContracts, path, defaultValue)
                        ?? (ContractNode?)TryCreateKeyedUnion(branchContracts, defaultValue)
                        ?? new UnionNode(branchContracts, defaultValue),
                    path);
            }

            var types = ReadTypes(schema, path);
            var allowsNull = types.Remove("null");
            if (types.Count != 1)
                throw new InvalidDataException($"Schema '{path}' must declare exactly one non-null type.");
            var type = types.Single();
            if (isRoot && type != "object")
                throw new InvalidDataException("A script input schema root must be an object.");
            var contract = type switch
            {
                "object" when schema.TryGetProperty("propertyNames", out _) =>
                    CompileOpenKeyObject(schema, path, defaultValue, allowsNull, isRoot, depth, ref nodeCount, definitions),
                "object" => CompileObject(schema, path, defaultValue, allowsNull, isRoot, depth, ref nodeCount, definitions),
                "array" => CompileArray(schema, path, defaultValue, allowsNull, depth, ref nodeCount, definitions),
                "string" => CompileString(schema, path, defaultValue, allowsNull),
                "boolean" => CompileBoolean(schema, path, defaultValue, allowsNull),
                "integer" => CompileNumber(schema, path, integer: true, defaultValue, allowsNull),
                "number" => CompileNumber(schema, path, integer: false, defaultValue, allowsNull),
                _ => throw new InvalidDataException($"Schema '{path}' uses unsupported type '{type}'.")
            };
            return ValidateDefault(contract, path);
        }

        private static ContractNode CompileArray(
            JsonElement schema,
            string path,
            JsonElement? defaultValue,
            bool allowsNull,
            int depth,
            ref int nodeCount,
            SchemaDefinitions definitions)
        {
            ValidateKeywords(schema, path, "type", "items", "description", "default", "minItems", "maxItems");
            if (!schema.TryGetProperty("items", out var items))
                throw new InvalidDataException($"Schema '{path}' requires 'items'.");
            var minimum = ReadNonNegativeInteger(schema, "minItems", path);
            var maximum = ReadNonNegativeInteger(schema, "maxItems", path);
            if (minimum is { } min && maximum is { } max && min > max)
                throw new InvalidDataException($"Schema '{path}' has minItems greater than maxItems.");
            return new ArrayNode(
                Compile(items, path + ".items", false, depth + 1, ref nodeCount, definitions),
                defaultValue,
                allowsNull,
                minimum,
                maximum);
        }

        private static ContractNode ValidateDefault(ContractNode contract, string path)
        {
            if (contract.DefaultValue is not { } defaultValue)
                return contract;
            try
            {
                var buffer = new ArrayBufferWriter<byte>();
                using var writer = new Utf8JsonWriter(buffer);
                contract.WriteEffective(defaultValue, writer, path);
            }
            catch (HPDToolArgumentException exception)
            {
                throw new InvalidDataException($"Schema '{path}' has an invalid default value: {exception.Message}", exception);
            }
            return contract;
        }

        private static ContractNode CompileObject(
            JsonElement schema,
            string path,
            JsonElement? defaultValue,
            bool allowsNull,
            bool isRoot,
            int depth,
            ref int nodeCount,
            SchemaDefinitions definitions)
        {
            if (isRoot)
                ValidateKeywords(schema, path, "type", "properties", "required", "additionalProperties", "description", "default", "$defs");
            else
                ValidateKeywords(schema, path, "type", "properties", "required", "additionalProperties", "description", "default");
            if (!schema.TryGetProperty("additionalProperties", out var additional))
                throw new InvalidDataException($"Object schema '{path}' must declare 'additionalProperties'.");
            ContractNode? additionalContract = null;
            if (additional.ValueKind == JsonValueKind.Object && !isRoot)
                additionalContract = Compile(additional, path + ".additionalProperties", false, depth + 1, ref nodeCount, definitions);
            else if (additional.ValueKind != JsonValueKind.False)
                throw new InvalidDataException($"Object schema '{path}' must be closed{(isRoot ? "" : " or declare a typed additionalProperties contract")}.");
            var requiredOrder = schema.TryGetProperty("required", out var requiredJson)
                ? requiredJson.EnumerateArray().Select(item => item.GetString()!).ToArray()
                : Array.Empty<string>();
            var required = requiredOrder.ToHashSet(StringComparer.Ordinal);
            var properties = new List<PropertyNode>();
            if (schema.TryGetProperty("properties", out var propertySchemas))
            {
                if (propertySchemas.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"Schema '{path}.properties' must be an object.");
                if (propertySchemas.EnumerateObject().Count() > MaximumProperties)
                    throw new InvalidDataException($"Schema '{path}' cannot declare more than {MaximumProperties} properties.");
                foreach (var property in propertySchemas.EnumerateObject())
                    properties.Add(new(property.Name, Compile(property.Value, path + "." + property.Name, false, depth + 1, ref nodeCount, definitions), required.Contains(property.Name)));
            }
            if (required.Except(properties.Select(property => property.Name), StringComparer.Ordinal).Any())
                throw new InvalidDataException($"Schema '{path}' requires an undeclared property.");
            return new ObjectNode(properties.ToArray(), additionalContract, defaultValue, allowsNull, requiredOrder);
        }

        /// <summary>
        /// Compiles an object with exactly one key: <c>minProperties</c> and <c>maxProperties</c> of 1, a
        /// <c>propertyNames</c> that either lists the allowed keys (<c>enum</c>) or the reserved keys
        /// (<c>not</c> of an <c>enum</c>), and an <c>additionalProperties</c> schema for the value.
        /// </summary>
        private static ContractNode CompileOpenKeyObject(
            JsonElement schema,
            string path,
            JsonElement? defaultValue,
            bool allowsNull,
            bool isRoot,
            int depth,
            ref int nodeCount,
            SchemaDefinitions definitions)
        {
            ValidateKeywords(schema, path, "type", "minProperties", "maxProperties", "propertyNames", "additionalProperties", "description", "default");
            if (isRoot)
                throw new InvalidDataException("A script input schema root must be a closed object.");
            if (ReadNonNegativeInteger(schema, "minProperties", path) != 1 || ReadNonNegativeInteger(schema, "maxProperties", path) != 1)
                throw new InvalidDataException($"Schema '{path}' with propertyNames must declare minProperties and maxProperties of 1.");
            if (schema.TryGetProperty("properties", out _) || schema.TryGetProperty("required", out _))
                throw new InvalidDataException($"Schema '{path}' with propertyNames cannot declare properties.");

            var names = schema.GetProperty("propertyNames");
            if (names.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Schema '{path}.propertyNames' must be an object.");
            string[]? allowed = null;
            string[]? reserved = null;
            if (names.TryGetProperty("enum", out _))
            {
                ValidateKeywords(names, path + ".propertyNames", "enum");
                allowed = ReadStrings(names, "enum", path + ".propertyNames")!.ToArray();
            }
            else if (names.TryGetProperty("not", out var not) && not.ValueKind == JsonValueKind.Object && not.TryGetProperty("enum", out _))
            {
                ValidateKeywords(names, path + ".propertyNames", "not");
                ValidateKeywords(not, path + ".propertyNames.not", "enum");
                reserved = ReadStrings(not, "enum", path + ".propertyNames.not")!.ToArray();
            }
            else
            {
                throw new InvalidDataException($"Schema '{path}.propertyNames' must be an enum of allowed keys or a not of an enum of reserved keys.");
            }

            if (!schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Schema '{path}' with propertyNames must declare a typed additionalProperties contract.");
            var value = Compile(additional, path + ".additionalProperties", false, depth + 1, ref nodeCount, definitions);
            return new OpenKeyObjectNode(allowed, reserved, value, defaultValue, allowsNull);
        }

        private static bool IsNullOnlySchema(JsonElement schema) =>
            schema.ValueKind == JsonValueKind.Object &&
            schema.TryGetProperty("type", out var type) &&
            type.ValueKind == JsonValueKind.String &&
            type.GetString() == "null" &&
            schema.EnumerateObject().All(static property => property.Name is "type" or "description");

        /// <summary>
        /// Recognizes a key-discriminated union: closed object branches that each require a key no
        /// other branch declares. The first such key in a branch's <c>required</c> list selects it.
        /// Selecting by key accepts exactly what <c>oneOf</c> accepts, with errors that name the keys.
        /// </summary>
        private static KeyedUnionNode? TryCreateKeyedUnion(ContractNode[] branches, JsonElement? defaultValue)
        {
            var closed = new List<ObjectNode>();
            OpenKeyObjectNode? openKey = null;
            foreach (var branch in branches)
            {
                if (branch is ObjectNode { IsClosed: true } objectNode)
                    closed.Add(objectNode);
                else if (branch is OpenKeyObjectNode { Reserved: not null } open && openKey is null)
                    openKey = open;
                else
                    return null;
            }

            var objects = closed.ToArray();
            if (objects.Length == 0)
                return null;
            var keys = new string[objects.Length];
            var cases = new Dictionary<string, ContractNode>(StringComparer.Ordinal);
            for (var index = 0; index < objects.Length; index++)
            {
                var key = objects[index].RequiredOrder.FirstOrDefault(name => objects
                    .Where((_, other) => other != index)
                    .All(other => other.Properties.All(property => property.Name != name)));
                if (key is null || !cases.TryAdd(key, objects[index]))
                    return null;
                keys[index] = key;
            }

            // An open-key case is selected by exclusion, so it must exclude exactly the other cases' keys.
            if (openKey is not null && !openKey.Reserved!.ToHashSet(StringComparer.Ordinal).SetEquals(keys))
                return null;
            var companions = objects
                .SelectMany(static objectNode => objectNode.Properties.Select(static property => property.Name))
                .Where(name => !keys.Contains(name, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            return new KeyedUnionNode(keys, cases, openKey, companions, defaultValue);
        }

        private static ContractNode CompileString(JsonElement schema, string path, JsonElement? defaultValue, bool allowsNull)
        {
            ValidateKeywords(schema, path, "type", "enum", "const", "description", "default", "minLength", "maxLength", "format");
            if (schema.TryGetProperty("format", out var format) &&
                format.GetString() is not ("date-time" or "date" or "time" or "duration" or "uuid" or "uri"))
                throw new InvalidDataException($"Schema '{path}.format' is not an HPD-supported annotation.");
            var constant = ReadConst(schema);
            if (constant is { ValueKind: not JsonValueKind.String })
                throw new InvalidDataException($"Schema '{path}.const' supports string literals only.");
            var minimum = ReadNonNegativeInteger(schema, "minLength", path);
            var maximum = ReadNonNegativeInteger(schema, "maxLength", path);
            if (minimum is { } min && maximum is { } max && min > max)
                throw new InvalidDataException($"Schema '{path}' has minLength greater than maxLength.");
            return new ScalarNode(
                JsonValueKind.String,
                ReadStrings(schema, "enum", path),
                constant,
                defaultValue,
                allowsNull,
                minimum,
                maximum);
        }

        private static ContractNode CompileBoolean(JsonElement schema, string path, JsonElement? defaultValue, bool allowsNull)
        {
            ValidateKeywords(schema, path, "type", "description", "default");
            return new ScalarNode(JsonValueKind.True, null, null, defaultValue, allowsNull, null, null);
        }

        private static ContractNode CompileNumber(
            JsonElement schema,
            string path,
            bool integer,
            JsonElement? defaultValue,
            bool allowsNull)
        {
            ValidateKeywords(schema, path, "type", "description", "default", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum");
            var minimum = ReadDecimal(schema, "minimum", path);
            var maximum = ReadDecimal(schema, "maximum", path);
            var exclusiveMinimum = ReadDecimal(schema, "exclusiveMinimum", path);
            var exclusiveMaximum = ReadDecimal(schema, "exclusiveMaximum", path);
            if (minimum is { } min && maximum is { } max && min > max)
                throw new InvalidDataException($"Schema '{path}' has minimum greater than maximum.");
            return new NumberNode(
                integer,
                defaultValue,
                allowsNull,
                minimum,
                maximum,
                exclusiveMinimum,
                exclusiveMaximum);
        }

        private static HashSet<string> ReadTypes(JsonElement schema, string path)
        {
            if (!schema.TryGetProperty("type", out var type))
                throw new InvalidDataException($"Schema '{path}' requires 'type'.");
            return type.ValueKind switch
            {
                JsonValueKind.String => new(StringComparer.Ordinal) { type.GetString()! },
                JsonValueKind.Array => type.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal),
                _ => throw new InvalidDataException($"Schema '{path}.type' must be a string or string array.")
            };
        }

        private static HashSet<string>? ReadStrings(JsonElement schema, string name, string path)
        {
            if (!schema.TryGetProperty(name, out var values)) return null;
            if (values.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Schema '{path}.{name}' must be an array.");
            return values.EnumerateArray().Select(value =>
                value.ValueKind == JsonValueKind.String ? value.GetString()! :
                throw new InvalidDataException($"Schema '{path}.{name}' supports string values only."))
                .ToHashSet(StringComparer.Ordinal);
        }

        private static JsonElement? ReadConst(JsonElement schema) =>
            schema.TryGetProperty("const", out var value) ? value : null;

        private static int? ReadNonNegativeInteger(JsonElement schema, string name, string path)
        {
            if (!schema.TryGetProperty(name, out var value)) return null;
            if (!value.TryGetInt32(out var result) || result < 0)
                throw new InvalidDataException($"Schema '{path}.{name}' must be a non-negative 32-bit integer.");
            return result;
        }

        private static decimal? ReadDecimal(JsonElement schema, string name, string path)
        {
            if (!schema.TryGetProperty(name, out var value)) return null;
            if (!value.TryGetDecimal(out var result))
                throw new InvalidDataException($"Schema '{path}.{name}' must be a finite decimal number.");
            return result;
        }

        private static void ValidateKeywords(JsonElement schema, string path, params string[] allowed)
        {
            var names = allowed.ToHashSet(StringComparer.Ordinal);
            foreach (var property in schema.EnumerateObject())
                if (!names.Contains(property.Name))
                    throw new InvalidDataException($"Schema '{path}' uses unsupported keyword '{property.Name}'.");
        }

        protected static void WriteRaw(JsonElement value, Utf8JsonWriter writer) => value.WriteTo(writer);
        protected static void NullOrThrow(JsonElement value, string path, bool allowsNull, Utf8JsonWriter writer)
        {
            if (value.ValueKind != JsonValueKind.Null) return;
            if (!allowsNull)
                throw HPDGeneratedToolArgumentBinder.Error(path, "null_not_allowed", "Null is not allowed.", value);
            writer.WriteNullValue();
        }

        private static DiscriminatedUnionNode? TryCreateDiscriminatedUnion(
            ContractNode[] branches,
            string path,
            JsonElement? defaultValue)
        {
            var objects = new ObjectNode[branches.Length];
            for (var index = 0; index < branches.Length; index++)
            {
                if (branches[index] is not ObjectNode objectNode)
                    return null;
                objects[index] = objectNode;
            }

            var candidateNames = objects[0].Properties
                .Where(static property =>
                    property.Required &&
                    property.Contract is ScalarNode scalar &&
                    scalar.Kind == JsonValueKind.String &&
                    scalar.Constant is { ValueKind: JsonValueKind.String })
                .Select(static property => property.Name)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var objectNode in objects.Skip(1))
            {
                candidateNames.IntersectWith(objectNode.Properties
                    .Where(static property =>
                        property.Required &&
                        property.Contract is ScalarNode scalar &&
                        scalar.Kind == JsonValueKind.String &&
                        scalar.Constant is { ValueKind: JsonValueKind.String })
                    .Select(static property => property.Name));
            }

            if (candidateNames.Count != 1)
                return null;

            var discriminatorName = candidateNames.Single();
            var cases = new Dictionary<string, ContractNode>(StringComparer.Ordinal);
            var allowedValues = new string[branches.Length];
            for (var index = 0; index < objects.Length; index++)
            {
                var property = objects[index].Properties.Single(candidate => candidate.Name == discriminatorName);
                var constant = ((ScalarNode)property.Contract).Constant!.Value.GetString()!;
                if (string.IsNullOrWhiteSpace(constant))
                    throw new InvalidDataException(
                        $"Schema '{path}' has an empty discriminator value for '{discriminatorName}'.");
                if (!cases.TryAdd(constant, branches[index]))
                    throw new InvalidDataException(
                        $"Schema '{path}' has duplicate discriminator value '{constant}' for '{discriminatorName}'.");
                allowedValues[index] = constant;
            }

            return new DiscriminatedUnionNode(
                discriminatorName,
                cases,
                allowedValues,
                defaultValue);
        }
    }

    private sealed class ObjectNode(
        PropertyNode[] properties,
        ContractNode? additionalContract,
        JsonElement? defaultValue,
        bool allowsNull,
        string[] requiredOrder) : ContractNode(defaultValue)
    {
        public IReadOnlyList<PropertyNode> Properties { get; } = properties;
        public IReadOnlyList<string> RequiredOrder { get; } = requiredOrder;
        public bool IsClosed => additionalContract is null;

        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (value.ValueKind == JsonValueKind.Null) { NullOrThrow(value, path, allowsNull, writer); return; }
            HPDGeneratedToolArgumentBinder.RequireObject(value, path);
            if (additionalContract is null)
                HPDGeneratedToolArgumentBinder.ValidateProperties(value, path, properties.Select(property => property.Name).ToArray());
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                    if (!seen.Add(property.Name))
                        throw HPDGeneratedToolArgumentBinder.Error(
                            HPDGeneratedToolArgumentBinder.Append(path, property.Name),
                            "duplicate_property",
                            $"Property '{property.Name}' occurs more than once.");
            }
            writer.WriteStartObject();
            foreach (var property in properties)
            {
                var found = HPDGeneratedToolArgumentBinder.TryGetOptionalProperty(value, property.Name, path, out var supplied);
                if (!found && property.Required)
                    throw HPDGeneratedToolArgumentBinder.Error(HPDGeneratedToolArgumentBinder.Append(path, property.Name), "missing_required_property", $"Required property '{property.Name}' is missing.");
                if (!found && property.Contract.DefaultValue is null) continue;
                writer.WritePropertyName(property.Name);
                property.Contract.WriteEffective(found ? supplied : property.Contract.DefaultValue!.Value, writer, HPDGeneratedToolArgumentBinder.Append(path, property.Name));
            }
            if (additionalContract is not null)
            {
                var declared = properties.Select(static property => property.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject().Where(property => !declared.Contains(property.Name)).OrderBy(static property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    additionalContract.WriteEffective(property.Value, writer, HPDGeneratedToolArgumentBinder.Append(path, property.Name));
                }
            }
            writer.WriteEndObject();
        }
    }

    private sealed record PropertyNode(string Name, ContractNode Contract, bool Required);

    private sealed class ArrayNode(
        ContractNode item,
        JsonElement? defaultValue,
        bool allowsNull,
        int? minimumItems,
        int? maximumItems) : ContractNode(defaultValue)
    {
        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (value.ValueKind == JsonValueKind.Null) { NullOrThrow(value, path, allowsNull, writer); return; }
            HPDGeneratedToolArgumentBinder.RequireArray(value, path);
            var length = value.GetArrayLength();
            if (minimumItems is { } minimum && length < minimum)
                throw HPDGeneratedToolArgumentBinder.Error(path, "array_too_short", $"Expected at least {minimum} items.", value);
            if (maximumItems is { } maximum && length > maximum)
                throw HPDGeneratedToolArgumentBinder.Error(path, "array_too_long", $"Expected at most {maximum} items.", value);
            writer.WriteStartArray();
            var index = 0;
            foreach (var element in value.EnumerateArray())
                item.WriteEffective(element, writer, HPDGeneratedToolArgumentBinder.AppendIndex(path, index++));
            writer.WriteEndArray();
        }
    }

    private sealed class ScalarNode(
        JsonValueKind scalarKind,
        HashSet<string>? allowed,
        JsonElement? constant,
        JsonElement? defaultValue,
        bool allowsNull,
        int? minimumLength,
        int? maximumLength) : ContractNode(defaultValue)
    {
        public JsonValueKind Kind { get; } = scalarKind;
        public JsonElement? Constant { get; } = constant?.Clone();

        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (value.ValueKind == JsonValueKind.Null) { NullOrThrow(value, path, allowsNull, writer); return; }
            var validKind = Kind == JsonValueKind.True
                ? value.ValueKind is JsonValueKind.True or JsonValueKind.False
                : value.ValueKind == Kind;
            if (!validKind)
                throw HPDGeneratedToolArgumentBinder.Error(
                    path,
                    "invalid_json_kind",
                    $"Expected {Kind.ToString().ToLowerInvariant()}.",
                    value);
            if (Kind == JsonValueKind.String)
            {
                var length = value.GetString()!.Length;
                if (minimumLength is { } minimum && length < minimum)
                    throw HPDGeneratedToolArgumentBinder.Error(path, "string_too_short", $"Expected at least {minimum} characters.", value);
                if (maximumLength is { } maximum && length > maximum)
                    throw HPDGeneratedToolArgumentBinder.Error(path, "string_too_long", $"Expected at most {maximum} characters.", value);
            }
            if (allowed is not null && !allowed.Contains(value.GetString()!))
                throw HPDGeneratedToolArgumentBinder.Error(path, "invalid_enum_value", "Unsupported enum value.", value);
            if (constant is { } expected && value.GetRawText() != expected.GetRawText())
                throw HPDGeneratedToolArgumentBinder.Error(path, "invalid_const_value", "Value does not match the required constant.", value);
            WriteRaw(value, writer);
        }
    }

    private sealed class NumberNode(
        bool integer,
        JsonElement? defaultValue,
        bool allowsNull,
        decimal? minimum,
        decimal? maximum,
        decimal? exclusiveMinimum,
        decimal? exclusiveMaximum) : ContractNode(defaultValue)
    {
        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (value.ValueKind == JsonValueKind.Null) { NullOrThrow(value, path, allowsNull, writer); return; }
            if (value.ValueKind != JsonValueKind.Number || integer && !value.TryGetInt64(out _))
                throw HPDGeneratedToolArgumentBinder.Error(path, "invalid_json_kind", integer ? "Expected an integer." : "Expected a number.", value);
            if (!value.TryGetDecimal(out var number))
                throw HPDGeneratedToolArgumentBinder.Error(path, "number_out_of_range", "Number is outside the supported decimal range.", value);
            if (minimum is { } min && number < min || maximum is { } max && number > max ||
                exclusiveMinimum is { } exclusiveMin && number <= exclusiveMin ||
                exclusiveMaximum is { } exclusiveMax && number >= exclusiveMax)
                throw HPDGeneratedToolArgumentBinder.Error(path, "number_out_of_range", "Number is outside the declared range.", value);
            WriteRaw(value, writer);
        }
    }

    private sealed class DiscriminatedUnionNode(
        string discriminatorName,
        IReadOnlyDictionary<string, ContractNode> cases,
        string[] allowedValues,
        JsonElement? defaultValue) : ContractNode(defaultValue)
    {
        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (value.ValueKind == JsonValueKind.Null)
                throw HPDGeneratedToolArgumentBinder.Error(path, "null_not_allowed", "Null is not allowed.", value);
            HPDGeneratedToolArgumentBinder.RequireObject(value, path);

            var discriminatorPath = HPDGeneratedToolArgumentBinder.Append(path, discriminatorName);
            var discriminatorValue = HPDGeneratedToolArgumentBinder.GetRequiredProperty(
                value,
                discriminatorName,
                path);
            if (discriminatorValue.ValueKind == JsonValueKind.Null)
                throw HPDGeneratedToolArgumentBinder.Error(
                    discriminatorPath,
                    "null_not_allowed",
                    "Null is not allowed.",
                    discriminatorValue);
            if (discriminatorValue.ValueKind != JsonValueKind.String)
                throw HPDGeneratedToolArgumentBinder.Error(
                    discriminatorPath,
                    "invalid_json_kind",
                    "Expected a string.",
                    discriminatorValue);

            var discriminator = discriminatorValue.GetString()!;
            if (string.IsNullOrWhiteSpace(discriminator))
                throw HPDGeneratedToolArgumentBinder.Error(
                    discriminatorPath,
                    "invalid_string_value",
                    "Expected a non-empty string.",
                    discriminatorValue);
            if (!cases.TryGetValue(discriminator, out var selected))
            {
                throw HPDGeneratedToolArgumentBinder.Error(
                    discriminatorPath,
                    "unknown_union_discriminator",
                    $"Unsupported discriminator value '{discriminator}'.",
                    discriminatorValue,
                    allowedValues);
            }

            selected.WriteEffective(value, writer, path);
        }
    }

    private sealed class KeyedUnionNode(
        string[] keys,
        IReadOnlyDictionary<string, ContractNode> cases,
        OpenKeyObjectNode? openKey,
        string[] companions,
        JsonElement? defaultValue) : ContractNode(defaultValue)
    {
        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (value.ValueKind == JsonValueKind.Null)
                throw HPDGeneratedToolArgumentBinder.Error(path, "null_not_allowed", "Null is not allowed.", value);
            if (openKey is null)
            {
                cases[HPDGeneratedToolArgumentBinder.SelectUnionKey(value, path, keys)].WriteEffective(value, writer, path);
                return;
            }

            var key = HPDGeneratedToolArgumentBinder.SelectOpenUnionKey(value, path, keys, companions);
            (key is null ? openKey : cases[key]).WriteEffective(value, writer, path);
        }
    }

    /// <summary>
    /// An object with exactly one key. Either the key is one of <paramref name="allowed"/> (an operator object),
    /// or it is none of <paramref name="reserved"/> (the open-key case of a keyed union).
    /// </summary>
    private sealed class OpenKeyObjectNode(
        string[]? allowed,
        string[]? reserved,
        ContractNode value,
        JsonElement? defaultValue,
        bool allowsNull) : ContractNode(defaultValue)
    {
        public string[]? Reserved { get; } = reserved;

        public override void WriteEffective(JsonElement element, Utf8JsonWriter writer, string path)
        {
            if (element.ValueKind == JsonValueKind.Null) { NullOrThrow(element, path, allowsNull, writer); return; }
            HPDGeneratedToolArgumentBinder.RequireObject(element, path);
            var count = 0;
            JsonProperty entry = default;
            foreach (var property in element.EnumerateObject())
            {
                count++;
                entry = property;
            }

            if (count != 1)
                throw allowed is null
                    ? HPDGeneratedToolArgumentBinder.Error(path, "open_key_requires_one_key", $"Expected an object with exactly one key; this one has {count}.", element)
                    : HPDGeneratedToolArgumentBinder.Error(path, "open_key_value_invalid", $"Expected a literal or an object with exactly one operator key; this object has {count} keys.", element, allowed);
            var entryPath = HPDGeneratedToolArgumentBinder.Append(path, entry.Name);
            if (allowed is not null && Array.IndexOf(allowed, entry.Name) < 0)
                throw HPDGeneratedToolArgumentBinder.Error(entryPath, "open_key_unknown_operator", $"Unsupported operator '{entry.Name}'.", element, allowed);
            if (reserved is not null && Array.IndexOf(reserved, entry.Name) >= 0)
                throw HPDGeneratedToolArgumentBinder.Error(entryPath, "open_key_reserved_key", $"The key '{entry.Name}' is reserved.", element, reserved);
            writer.WriteStartObject();
            writer.WritePropertyName(entry.Name);
            value.WriteEffective(entry.Value, writer, entryPath);
            writer.WriteEndObject();
        }
    }

    private sealed class AnyOfNode(ContractNode[] branches, bool allowsNull, JsonElement? defaultValue) : ContractNode(defaultValue)
    {
        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (value.ValueKind == JsonValueKind.Null && allowsNull)
            {
                writer.WriteNullValue();
                return;
            }

            if (branches.Length == 1)
            {
                branches[0].WriteEffective(value, writer, path);
                return;
            }

            // A branch that failed on more than the JSON kind matched the value's shape best, so its error is the useful one.
            HPDToolArgumentException? first = null;
            HPDToolArgumentException? shaped = null;
            foreach (var branch in branches)
            {
                try
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    using (var candidateWriter = new Utf8JsonWriter(buffer))
                        branch.WriteEffective(value, candidateWriter, path);
                    writer.WriteRawValue(buffer.WrittenSpan);
                    return;
                }
                catch (HPDToolArgumentException exception)
                {
                    first ??= exception;
                    if (exception.ErrorCode != "invalid_json_kind")
                        shaped ??= exception;
                }
            }
            throw shaped ?? first!;
        }
    }

    private sealed class AnyValueNode(JsonElement? defaultValue) : ContractNode(defaultValue)
    {
        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path) => WriteRaw(value, writer);
    }

    private sealed class ReferenceNode(string name, SchemaDefinitions definitions) : ContractNode(null)
    {
        // Bounds recursion through references independently of the JSON reader's own depth limit.
        private const int MaximumReferenceDepth = 64;

        [ThreadStatic]
        private static int t_depth;

        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            if (t_depth >= MaximumReferenceDepth)
                throw HPDGeneratedToolArgumentBinder.Error(path, "max_depth_exceeded", $"This value is nested too deeply: at most {MaximumReferenceDepth} levels are allowed here.");
            t_depth++;
            try
            {
                definitions.Get(name).WriteEffective(value, writer, path);
            }
            finally
            {
                t_depth--;
            }
        }
    }

    private sealed class UnionNode(ContractNode[] branches, JsonElement? defaultValue) : ContractNode(defaultValue)
    {
        public override void WriteEffective(JsonElement value, Utf8JsonWriter writer, string path)
        {
            byte[]? selected = null;
            var matches = 0;
            foreach (var branch in branches)
            {
                try
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    using (var candidateWriter = new Utf8JsonWriter(buffer))
                        branch.WriteEffective(value, candidateWriter, path);
                    selected = buffer.WrittenSpan.ToArray();
                    matches++;
                }
                catch (HPDToolArgumentException) { }
            }
            if (selected is null)
                throw HPDGeneratedToolArgumentBinder.Error(path, "no_union_branch_matches", "Input does not match any union branch.", value);
            if (matches != 1)
                throw HPDGeneratedToolArgumentBinder.Error(path, "ambiguous_union_branch", "Input matches more than one union branch.", value);
            writer.WriteRawValue(selected);
        }
    }
}
