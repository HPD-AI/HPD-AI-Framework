using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>How much of the plan the input schema describes.</summary>
internal enum ToolGraphSchemaMode
{
    /// <summary>The plan as plain JSON: <c>steps</c> an array of objects, <c>maxConcurrency</c>, <c>timeout</c>. The instructions diagram
    /// says what a plan is and the plan check validates it, so the schema is as small as it can be. The default.</summary>
    Minimal,

    /// <summary>The complete composed schema: step kinds and fields, every enabled operator and the host functions. More accuracy
    /// for more tokens.</summary>
    Full
}

/// <summary>
/// Composes the plan schema the model sees (048 sections 4.3 and 10.1). <see cref="ToolGraphSchemaMode.Minimal"/> is a fixed
/// plain-JSON plan. <see cref="ToolGraphSchemaMode.Full"/>: the generated base schema
/// (<c>ToolGraphPlan.AIContract.JsonSchema</c>), in which every condition and expression position is the placeholder
/// <c>{"x-hpd-schema":"expression"}</c> or <c>{"x-hpd-schema":"when"}</c>, with each placeholder replaced by a reference to a
/// definition built from HPD Graph's operator table (<see cref="ExpressionOperators.Descriptors"/>) and the host functions
/// registered when the agent is built. Built with <see cref="JsonNode"/> only: no reflection, AOT and trim safe. The caller
/// caches the result, which depends only on the base schema, the functions and the flag.
/// </summary>
/// <remarks>
/// Encoding, for providers that run strict schemas (closed objects, no <c>prefixItems</c>, no <c>x-</c> keyword next to a
/// <c>$ref</c>, bounded arrays, recursion through <c>$defs</c>):
/// <list type="bullet">
/// <item><c>expression</c> is an <c>anyOf</c> of a text, a number, a boolean, null, a list of expressions (a bare array is
/// a list, the same as <c>{"list":[...]}</c>), one case per operator, and <c>{"literal": any}</c>. Operator cases are
/// mutually exclusive by their one required key, so <c>anyOf</c> is used rather than <c>oneOf</c>.</item>
/// <item>An operator case is <c>{"name": [operands]}</c>: an array bounded above by the operator's arity (the minimum is left to
/// the checker: a ref loop of required fields is rejected by Gemini), whose items are
/// expressions. Operand types are not in the schema (that would need an expression definition per type); the checker reads
/// the expression with HPD Graph and checks them. The reader also accepts one argument written without the list and the
/// single-argument forms; the schema documents the list form only.</item>
/// <item>An operator that declares options takes the options object as its last array element: the items are an
/// <c>anyOf</c> of an expression and the closed options object, <c>maxItems</c> is one higher, and the position (last
/// only, every key a declared option) is left to the reader, which reads an options-looking object anywhere else as an
/// operator and fails with <c>unknown_operator</c>. JSON Schema without <c>prefixItems</c> cannot say "only the last".</item>
/// <item>A step or branch <c>when</c> (<c>when</c> definition) accepts an expression, <c>{"upstream": mode}</c> alone, or an
/// <c>all</c> whose members are expressions or upstream objects. The checker accepts the same <c>all</c> nested inside
/// that one and returns <c>invalid_plan</c> for <c>upstream</c> anywhere else. <c>otherwise</c> is a branch member, not an
/// expression.</item>
/// <item>An option declared with values is an enum; one that may combine several (<c>matches.options</c>, a comma list in
/// Graph) is a list of the values (Graph reads a list of text there as it reads the comma separated text).</item>
/// </list>
/// </remarks>
internal static class ToolGraphSchema
{
    /// <summary>The keyword of the placeholder the generator emits for <c>[AIJsonValue(SchemaKind = ...)]</c>.</summary>
    public const string PlaceholderKey = "x-hpd-schema";

    /// <summary>A position that holds an expression (a condition, a value, an operand).</summary>
    public const string ExpressionKind = "expression";

    /// <summary>A position that holds an expression or an upstream rule: a step or branch <c>when</c>.</summary>
    public const string WhenKind = "when";

    private const string ExpressionDefinition = "expression";
    private const string WhenDefinition = "when";
    private const string UpstreamDefinition = "upstream";
    private const string LiteralDefinition = "literal";
    private const string OperatorPrefix = "op.";
    private const string OptionsPrefix = "options.";

    /// <summary>The upstream rule names (048 section 4.3).</summary>
    private static readonly string[] UpstreamModes = ["oneSuccess", "allDone", "allDoneOneSuccess"];

    /// <summary>The schema of <see cref="ToolGraphSchemaMode.Minimal"/>: the plan as plain JSON, nothing the checker does not also check.</summary>
    private const string MinimalSchema =
        "{\"type\":\"object\",\"properties\":{\"steps\":{\"type\":\"array\",\"items\":{\"type\":\"object\"}},\"maxConcurrency\":{\"type\":\"integer\"},\"timeout\":{\"type\":\"string\"}},\"required\":[\"steps\"]}";

    /// <summary>
    /// The plan schema the model sees. <see cref="ToolGraphSchemaMode.Minimal"/> (the default) is the plan as plain JSON and
    /// ignores the other arguments; <see cref="ToolGraphSchemaMode.Full"/> replaces every placeholder of
    /// <paramref name="baseSchema"/> and adds the definitions they refer to. A schema with no placeholder is returned as it is
    /// (without descriptions unless asked for).
    /// </summary>
    /// <param name="baseSchema">The generated plan schema.</param>
    /// <param name="functions">The host functions to append as operators, with plain operands only; null for none. Full mode only.</param>
    /// <param name="includeDescriptions">Full mode only: whether the plan fields, operators and options carry their descriptions; off
    /// by default (the instructions diagram is the model-facing text, and descriptions are most of the schema's size).</param>
    /// <param name="operators">The built-in operators to offer; the default leaves out the math extras. Host functions are always offered.</param>
    /// <param name="mode">How much of the plan the schema describes.</param>
    public static JsonElement Compose(
        JsonElement baseSchema, IReadOnlyCollection<IGraphFunction>? functions = null, bool includeDescriptions = false,
        ToolGraphOperatorSet operators = default, ToolGraphSchemaMode mode = ToolGraphSchemaMode.Minimal)
    {
        if (mode == ToolGraphSchemaMode.Minimal)
        {
            using var minimal = JsonDocument.Parse(MinimalSchema);
            return minimal.RootElement.Clone();
        }
        if (JsonNode.Parse(baseSchema.GetRawText()) is not JsonObject root)
            throw new ArgumentException("The plan schema is an object.", nameof(baseSchema));

        var used = new HashSet<string>(StringComparer.Ordinal);
        Replace(root, used, includeDescriptions);
        if (used.Count != 0)
        {
            var definitions = root["$defs"] as JsonObject ?? [];
            root.Remove("$defs");
            foreach (var (name, body) in Definitions(functions, used.Contains(WhenKind), includeDescriptions, operators))
                definitions[name] = body;
            root["$defs"] = definitions;
        }
        if (!includeDescriptions)
            StripDescriptions(root);
        return ToElement(root);
    }

    // "description" is a keyword unless it sits in a "properties" map, where it would be a property name (a schema object).
    private static void StripDescriptions(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["description"] is JsonValue)
                    obj.Remove("description");
                foreach (var child in obj.Select(static pair => pair.Value).ToList())
                    StripDescriptions(child);
                break;
            case JsonArray array:
                foreach (var child in array)
                    StripDescriptions(child);
                break;
        }
    }

    /// <summary>
    /// The definitions of the expression vocabulary, by name: <c>expression</c>, one <c>op.{name}</c> per operator and host
    /// function, the shared <c>options.*</c> objects, and the upstream definitions when <paramref name="withWhen"/>.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, JsonNode>> Definitions(
        IReadOnlyCollection<IGraphFunction>? functions, bool withWhen, bool includeDescriptions, ToolGraphOperatorSet operators = default)
    {
        var descriptors = new List<OperatorDescriptor>(operators.Descriptors());
        foreach (var function in functions ?? [])
        {
            var descriptor = function.Descriptor ?? throw new ArgumentException("A function needs a descriptor.", nameof(functions));
            if (ExpressionOperators.Descriptor(descriptor.Name) is not null || ExpressionJson.IsReservedKey(descriptor.Name) ||
                descriptors.Any(existing => existing.Name == descriptor.Name))
                throw new ArgumentException($"The function '{descriptor.Name}' takes the name of an operator.", nameof(functions));
            descriptors.Add(descriptor);
        }

        var options = new OptionDefinitions(includeDescriptions);
        var cases = new List<KeyValuePair<string, JsonNode>>();
        foreach (var descriptor in descriptors)
            cases.Add(new(OperatorPrefix + descriptor.Name, OperatorCase(descriptor, options, includeDescriptions)));

        // JsonArray.Add<T> needs dynamic code; the array is built from nodes.
        var branches = new List<JsonNode?>
        {
            new JsonObject { ["type"] = "string" },
            new JsonObject { ["type"] = "number" },
            new JsonObject { ["type"] = "boolean" },
            new JsonObject { ["type"] = "null" },
            new JsonObject { ["type"] = "array", ["items"] = Ref(ExpressionDefinition) },
        };
        branches.AddRange(cases.Select(static definition => (JsonNode?)Ref(definition.Key)));
        branches.Add(Ref(LiteralDefinition));
        var anyOf = new JsonArray([.. branches]);

        var result = new List<KeyValuePair<string, JsonNode>> { new(ExpressionDefinition, new JsonObject { ["anyOf"] = anyOf }) };
        result.Add(new(LiteralDefinition, new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { [ExpressionJson.LiteralKey] = new JsonObject() },
            ["required"] = new JsonArray(ExpressionJson.LiteralKey),
            ["additionalProperties"] = false
        }));
        if (withWhen)
        {
            result.Add(new(WhenDefinition, new JsonObject
            {
                ["anyOf"] = new JsonArray(Ref(ExpressionDefinition), Ref(UpstreamDefinition), WhenAll())
            }));
            result.Add(new(UpstreamDefinition, new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    [UpstreamDefinition] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray([.. UpstreamModes.Select(static mode => (JsonNode?)mode)])
                    }
                },
                ["required"] = new JsonArray(UpstreamDefinition),
                ["additionalProperties"] = false
            }));
        }
        result.AddRange(cases);
        result.AddRange(options.Definitions);
        return result;
    }

    // all, whose members may also be upstream objects: an upstream rule beside conditions.
    private static JsonObject WhenAll() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            [ExpressionOperators.All] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["items"] = new JsonObject { ["anyOf"] = new JsonArray(Ref(ExpressionDefinition), Ref(UpstreamDefinition)) }
            }
        },
        ["required"] = new JsonArray(ExpressionOperators.All),
        ["additionalProperties"] = false
    };

    private static JsonObject OperatorCase(OperatorDescriptor descriptor, OptionDefinitions options, bool includeDescriptions)
    {
        JsonNode items = Ref(ExpressionDefinition);
        if (descriptor.HasOptions)
            items = new JsonObject { ["anyOf"] = new JsonArray(Ref(ExpressionDefinition), Ref(options.Define(descriptor))) };

        var arguments = new JsonObject { ["type"] = "array" };
        // No minItems, on purpose: an expression holds operator cases that hold expressions, and Gemini rejects a $ref loop of required
        // fields ("ref loops are only supported if they include optional or nullable property values, or a potentially-zero-length array
        // items"). The operator's key is required (it is what tells the cases apart), so the array is the loop's way out: it may be empty
        // here. The schema is looser than the checker only in the minimum count; the checker still returns `arity` for too few operands.
        if (descriptor.MaxArity is { } max)
            arguments["maxItems"] = max + (descriptor.HasOptions ? 1 : 0);
        arguments["items"] = items;

        var result = new JsonObject { ["type"] = "object" };
        if (includeDescriptions && descriptor.Description.Length != 0)
            result["description"] = descriptor.Description;
        result["properties"] = new JsonObject { [descriptor.Name] = arguments };
        result["required"] = new JsonArray(descriptor.Name);
        result["additionalProperties"] = false;
        return result;
    }

    /// <summary>The closed options objects, one per distinct set of options.</summary>
    private sealed class OptionDefinitions(bool includeDescriptions)
    {
        private readonly Dictionary<string, string> _byContent = new(StringComparer.Ordinal);
        private readonly List<KeyValuePair<string, JsonNode>> _definitions = [];

        public IReadOnlyList<KeyValuePair<string, JsonNode>> Definitions => _definitions;

        /// <summary>The name of the options definition of an operator, adding it when no operator has the same options.</summary>
        public string Define(OperatorDescriptor descriptor)
        {
            var properties = new JsonObject();
            foreach (var option in descriptor.Options)
            {
                var schema = new JsonObject();
                if (option.CommaList && option.Values.Count != 0)
                {
                    // Several values: a list of them (Graph reads it as the comma separated text).
                    schema["type"] = "array";
                    schema["items"] = new JsonObject { ["type"] = "string", ["enum"] = Strings(option.Values) };
                }
                else
                {
                    if (TypeName(option.Type) is { } type)
                        schema["type"] = type;
                    if (option.Values.Count != 0)
                        schema["enum"] = Strings(option.Values);
                }
                if (includeDescriptions)
                    schema["description"] = option.Description;
                properties[option.Name] = schema;
            }
            var body = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
            var content = body.ToJsonString();
            if (_byContent.TryGetValue(content, out var existing))
                return existing;

            var name = OptionsPrefix + string.Join("_", descriptor.Options.Select(static option => option.Name));
            for (var suffix = 2; _definitions.Any(definition => definition.Key == name); suffix++)
                name = OptionsPrefix + string.Join("_", descriptor.Options.Select(static option => option.Name)) + suffix;
            _byContent[content] = name;
            _definitions.Add(new(name, body));
            return name;
        }

        private static JsonArray Strings(IReadOnlyList<string> values) => new([.. values.Select(static value => (JsonNode?)JsonValue.Create(value))]);

        private static string? TypeName(ExpressionTypes type) => type switch
        {
            ExpressionTypes.Boolean => "boolean",
            ExpressionTypes.Text => "string",
            ExpressionTypes.Number => "number",
            _ => null
        };
    }

    private static JsonObject Ref(string definition) => new() { ["$ref"] = "#/$defs/" + definition };

    // Replaces each placeholder object with a reference (wrapped in anyOf when it carries a description, so no keyword
    // sits next to the $ref), and records the kinds found.
    private static void Replace(JsonNode? node, HashSet<string> used, bool keepDescription)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (child is JsonObject placeholder && placeholder.TryGetPropertyValue(PlaceholderKey, out var kind))
                    {
                        var name = kind is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
                        var definition = name switch
                        {
                            ExpressionKind => ExpressionDefinition,
                            WhenKind => WhenDefinition,
                            _ => throw new InvalidOperationException($"The plan schema has a placeholder of unknown kind '{name}'.")
                        };
                        used.Add(name!);
                        var description = keepDescription && placeholder["description"] is JsonValue d && d.TryGetValue<string>(out var words) ? words : null;
                        JsonObject replacement = description is null
                            ? Ref(definition)
                            : new JsonObject { ["anyOf"] = new JsonArray(Ref(definition)), ["description"] = description };
                        obj[key] = replacement;
                    }
                    else
                        Replace(child, used, keepDescription);
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                    Replace(child, used, keepDescription);
                break;
        }
    }

    private static JsonElement ToElement(JsonNode node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            node.WriteTo(writer);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
