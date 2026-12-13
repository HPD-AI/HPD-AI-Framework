using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Composes the plan schema the model sees (048 sections 4.3 and 10.1): the generated base schema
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
/// <item>An operator case is <c>{"name": [operands]}</c>: an array bounded by the operator's arity, whose items are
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
/// <item>An option declared with values (<c>matches.options</c>) is a string, not an enum: the values are a comma separated
/// list the reader splits.</item>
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

    /// <summary>
    /// Replaces every placeholder of <paramref name="baseSchema"/> and adds the definitions they refer to. A schema with no
    /// placeholder is returned as it is.
    /// </summary>
    /// <param name="baseSchema">The generated plan schema.</param>
    /// <param name="functions">The host functions to append as operators, with plain operands only; null for none.</param>
    /// <param name="includeDescriptions">Whether operators and options carry their descriptions; off by default (the names, arities
    /// and options say what an operator does, and the descriptions are most of the schema's size).</param>
    /// <param name="operators">The built-in operators to offer; the default leaves out the math extras. Host functions are always offered.</param>
    public static JsonElement Compose(
        JsonElement baseSchema, IReadOnlyCollection<IGraphFunction>? functions = null, bool includeDescriptions = false,
        ToolGraphOperatorSet operators = default)
    {
        if (JsonNode.Parse(baseSchema.GetRawText()) is not JsonObject root)
            throw new ArgumentException("The plan schema is an object.", nameof(baseSchema));

        var used = new HashSet<string>(StringComparer.Ordinal);
        Replace(root, used);
        if (used.Count == 0)
            return baseSchema;

        var definitions = root["$defs"] as JsonObject ?? [];
        root.Remove("$defs");
        foreach (var (name, body) in Definitions(functions, used.Contains(WhenKind), includeDescriptions, operators))
            definitions[name] = body;
        root["$defs"] = definitions;
        return ToElement(root);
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

        var anyOf = new JsonArray
        {
            new JsonObject { ["type"] = "string" },
            new JsonObject { ["type"] = "number" },
            new JsonObject { ["type"] = "boolean" },
            new JsonObject { ["type"] = "null" },
            new JsonObject { ["type"] = "array", ["items"] = Ref(ExpressionDefinition) },
        };
        foreach (var (name, _) in cases)
            anyOf.Add(Ref(name));
        anyOf.Add(Ref(LiteralDefinition));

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
        if (descriptor.MinArity > 0)
            arguments["minItems"] = descriptor.MinArity;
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
                if (TypeName(option.Type) is { } type)
                    schema["type"] = type;
                if (includeDescriptions)
                {
                    schema["description"] = option.Values.Count == 0
                        ? option.Description
                        : option.Description + " One or more of: " + string.Join(", ", option.Values) + ".";
                }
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
    private static void Replace(JsonNode? node, HashSet<string> used)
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
                        var description = placeholder["description"] is JsonValue d && d.TryGetValue<string>(out var words) ? words : null;
                        JsonObject replacement = description is null
                            ? Ref(definition)
                            : new JsonObject { ["anyOf"] = new JsonArray(Ref(definition)), ["description"] = description };
                        obj[key] = replacement;
                    }
                    else
                        Replace(child, used);
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                    Replace(child, used);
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
