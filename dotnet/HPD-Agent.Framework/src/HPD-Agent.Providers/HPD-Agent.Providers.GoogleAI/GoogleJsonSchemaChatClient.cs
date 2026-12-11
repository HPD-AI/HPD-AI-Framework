using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// Sends HPD's own JSON schemas to Gemini through <c>parametersJsonSchema</c> and <c>responseJsonSchema</c>.
/// </summary>
/// <remarks>
/// <para>
/// The SDK's chat adapter converts every tool schema into its typed OpenAPI subset (<c>parameters</c>), which has
/// no <c>oneOf</c>, <c>$ref</c>, <c>$defs</c> or unconstrained values, and it offers no way to set
/// <c>parametersJsonSchema</c>. This client replaces each tool's schema with a placeholder whose one property
/// carries a fresh identifier in its description, which survives the SDK's conversion. The real schema is
/// registered under that identifier for the duration of the call, and
/// <see cref="GoogleJsonSchemaRegistry.RewriteRequestBody"/> swaps the placeholder for it in the HTTP body.
/// Identifiers are random per call and per tool, so concurrent calls and tools with the same name in different
/// agents never meet, and registrations are removed when the call (or stream) ends, so nothing accumulates.
/// </para>
/// <para>
/// Gemini fills unconstrained schema members (<c>{}</c>) with plain strings. They are therefore sent as strings
/// holding JSON text, and decoded back into JSON at the same paths in the returned function calls before HPD's
/// binder sees them. A string that is not valid JSON is passed on unchanged, so the binder reports it to the model.
/// </para>
/// <para>
/// The placeholders are declarations rather than <see cref="AIFunction"/> instances, so the SDK's own automatic
/// function calling never runs HPD tools; HPD's function-invocation loop does.
/// </para>
/// </remarks>
internal sealed class GoogleJsonSchemaChatClient(IChatClient innerClient, GoogleJsonSchemaRegistry registry)
    : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var scope = new RequestScope(registry, options);
        var response = await InnerClient.GetResponseAsync(messages, scope.Options, cancellationToken).ConfigureAwait(false);
        foreach (var message in response.Messages)
            scope.DecodeArguments(message.Contents);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var scope = new RequestScope(registry, options);
        await foreach (var update in InnerClient.GetStreamingResponseAsync(messages, scope.Options, cancellationToken).ConfigureAwait(false))
        {
            scope.DecodeArguments(update.Contents);
            yield return update;
        }
    }

    /// <summary>The schemas registered for one call, and the tools whose arguments carry encoded JSON values.</summary>
    private sealed class RequestScope : IDisposable
    {
        private readonly GoogleJsonSchemaRegistry _registry;
        private readonly List<string> _identifiers = [];
        private readonly Dictionary<string, JsonObject> _encodedTools = new(StringComparer.Ordinal);

        public RequestScope(GoogleJsonSchemaRegistry registry, ChatOptions? options)
        {
            _registry = registry;
            Options = options;
            if (options is null)
                return;

            var tools = options.Tools;
            AITool[]? replaced = null;
            for (var index = 0; tools is not null && index < tools.Count; index++)
            {
                if (tools[index] is not AIFunctionDeclaration declaration ||
                    JsonNode.Parse(declaration.JsonSchema.GetRawText()) is not JsonObject schema)
                    continue;

                var sent = (JsonObject)schema.DeepClone();
                if (GoogleOpenValues.Encode(sent, sent))
                    _encodedTools[declaration.Name] = schema;
                GoogleReferenceLoops.RelaxRequiredReferences(sent);
                replaced ??= tools.ToArray();
                replaced[index] = new PlaceholderDeclaration(declaration, Register(sent));
            }

            ChatResponseFormat? responseFormat = null;
            if (options.ResponseFormat is ChatResponseFormatJson { Schema: { ValueKind: JsonValueKind.Object } responseSchema } json &&
                JsonNode.Parse(responseSchema.GetRawText()) is JsonObject response)
            {
                GoogleReferenceLoops.RelaxRequiredReferences(response);
                responseFormat = ChatResponseFormat.ForJsonSchema(Register(response), json.SchemaName, json.SchemaDescription);
            }

            if (replaced is null && responseFormat is null)
                return;
            Options = options.Clone();
            if (replaced is not null)
                Options.Tools = replaced;
            if (responseFormat is not null)
                Options.ResponseFormat = responseFormat;
        }

        public ChatOptions? Options { get; }

        public void DecodeArguments(IList<AIContent> contents)
        {
            if (_encodedTools.Count == 0)
                return;
            foreach (var call in contents.OfType<FunctionCallContent>())
            {
                if (call.Arguments is { Count: > 0 } arguments && _encodedTools.TryGetValue(call.Name, out var schema))
                    call.Arguments = GoogleOpenValues.DecodeArguments(arguments, schema);
            }
        }

        public void Dispose()
        {
            foreach (var identifier in _identifiers)
                _registry.Release(identifier);
        }

        private JsonElement Register(JsonObject schema)
        {
            var identifier = _registry.Register(schema);
            _identifiers.Add(identifier);
            return GoogleJsonSchemaRegistry.Placeholder(identifier);
        }
    }

    private sealed class PlaceholderDeclaration(AIFunctionDeclaration inner, JsonElement placeholder) : AIFunctionDeclaration
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override JsonElement JsonSchema => placeholder;
        public override JsonElement? ReturnJsonSchema => inner.ReturnJsonSchema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties => inner.AdditionalProperties;
    }
}

/// <summary>Holds the schemas of in-flight calls and puts them into Gemini request bodies.</summary>
internal sealed class GoogleJsonSchemaRegistry
{
    /// <summary>The placeholder property whose description carries a registration identifier.</summary>
    internal const string MarkerProperty = "hpd_schema_id";

    private const string IdentifierPrefix = "hpd-schema-";
    private readonly ConcurrentDictionary<string, JsonObject> _schemas = new(StringComparer.Ordinal);

    /// <summary>The number of schemas currently registered.</summary>
    internal int Count => _schemas.Count;

    internal string Register(JsonObject schema)
    {
        var identifier = IdentifierPrefix + Guid.NewGuid().ToString("N");
        _schemas[identifier] = schema;
        return identifier;
    }

    internal void Release(string identifier) => _schemas.TryRemove(identifier, out _);

    internal static JsonElement Placeholder(string identifier)
    {
        var placeholder = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                [MarkerProperty] = new JsonObject { ["type"] = "string", ["description"] = identifier }
            }
        };
        using var document = JsonDocument.Parse(placeholder.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Replaces each placeholder <c>parameters</c> with <c>parametersJsonSchema</c>, and a placeholder
    /// <c>generationConfig.responseSchema</c> with <c>responseJsonSchema</c>. Returns whether anything changed.
    /// </summary>
    /// <exception cref="InvalidOperationException">A placeholder names a schema that is not registered.</exception>
    internal bool RewriteRequestBody(JsonObject body)
    {
        var changed = false;
        if (body["tools"] is JsonArray tools)
        {
            foreach (var declarations in tools.OfType<JsonObject>().Select(static tool => tool["functionDeclarations"]).OfType<JsonArray>())
            {
                foreach (var declaration in declarations.OfType<JsonObject>())
                    changed |= Swap(declaration, "parameters", "parametersJsonSchema");
            }
        }

        if (body["generationConfig"] is JsonObject generation)
            changed |= Swap(generation, "responseSchema", "responseJsonSchema");
        return changed;
    }

    private bool Swap(JsonObject owner, string placeholderName, string schemaName)
    {
        if (owner[placeholderName] is not JsonObject placeholder ||
            placeholder["properties"]?[MarkerProperty]?["description"] is not JsonValue marker ||
            !marker.TryGetValue<string>(out var identifier) ||
            !identifier.StartsWith(IdentifierPrefix, StringComparison.Ordinal))
            return false;

        if (!_schemas.TryGetValue(identifier, out var schema))
            throw new InvalidOperationException(
                $"The JSON schema for the Gemini request field '{schemaName}' is no longer registered; the request was not sent with a placeholder schema.");

        owner.Remove(placeholderName);
        owner[schemaName] = schema.DeepClone();
        return true;
    }
}

/// <summary>
/// Gemini rejects a schema whose recursion runs only through required, non-array members ("ref loops are only
/// supported if they include optional or nullable property values"), even when a union gives the recursion a way
/// out. A member whose schema refers to a recursive definition is therefore sent as optional. The schema Gemini
/// sees is looser than the tool's own; HPD's binder still checks the full schema, so a call that leaves such a member
/// out gets the binder's normal error.
/// </summary>
internal static class GoogleReferenceLoops
{
    private const string DefinitionPrefix = "#/$defs/";

    /// <summary>Removes from <c>required</c> every member whose schema refers to a recursive definition.</summary>
    internal static void RelaxRequiredReferences(JsonObject root)
    {
        if (root["$defs"] is not JsonObject definitions)
            return;

        var edges = definitions.ToDictionary(
            static definition => definition.Key,
            static definition => References(definition.Value).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var recursive = edges.Keys.Where(name => Reaches(edges, name, name)).ToHashSet(StringComparer.Ordinal);
        if (recursive.Count == 0)
            return;

        Relax(root, recursive);
        foreach (var definition in definitions.Select(static definition => definition.Value).ToArray())
            Relax(definition, recursive);
    }

    private static void Relax(JsonNode? schema, HashSet<string> recursive)
    {
        if (schema is not JsonObject node)
            return;

        if (node["properties"] is JsonObject properties)
        {
            if (node["required"] is JsonArray required)
            {
                for (var index = required.Count - 1; index >= 0; index--)
                {
                    if (required[index]?.GetValue<string>() is { } name && DirectReferences(properties[name]).Any(recursive.Contains))
                        required.RemoveAt(index);
                }
            }

            foreach (var property in properties.Select(static property => property.Value).ToArray())
                Relax(property, recursive);
        }

        Relax(node["items"], recursive);
        Relax(node["additionalProperties"], recursive);
        foreach (var keyword in (string[])["anyOf", "oneOf", "allOf"])
        {
            if (node[keyword] is JsonArray branches)
            {
                foreach (var branch in branches.ToArray())
                    Relax(branch, recursive);
            }
        }
    }

    /// <summary>The definitions a member's schema refers to without passing through an array or a nested object.</summary>
    private static IEnumerable<string> DirectReferences(JsonNode? schema)
    {
        if (schema is not JsonObject node)
            yield break;
        if (Target(node) is { } target)
            yield return target;
        foreach (var keyword in (string[])["anyOf", "oneOf", "allOf"])
        {
            if (node[keyword] is not JsonArray branches)
                continue;
            foreach (var reference in branches.SelectMany(DirectReferences))
                yield return reference;
        }
    }

    private static IEnumerable<string> References(JsonNode? node) => node switch
    {
        JsonObject schema => (Target(schema) is { } target ? [target] : Enumerable.Empty<string>())
            .Concat(schema.Select(static keyword => keyword.Value).SelectMany(References)),
        JsonArray array => array.SelectMany(References),
        _ => []
    };

    private static string? Target(JsonObject schema) =>
        schema["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var target) &&
        target.StartsWith(DefinitionPrefix, StringComparison.Ordinal)
            ? target[DefinitionPrefix.Length..]
            : null;

    private static bool Reaches(Dictionary<string, HashSet<string>> edges, string from, string to)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(edges.GetValueOrDefault(from) ?? []);
        while (pending.TryPop(out var current))
        {
            if (current == to)
                return true;
            if (seen.Add(current) && edges.TryGetValue(current, out var next))
            {
                foreach (var target in next)
                    pending.Push(target);
            }
        }

        return false;
    }
}

/// <summary>Sends unconstrained schema members to Gemini as JSON text, and decodes them in function calls.</summary>
internal static class GoogleOpenValues
{
    internal const string Instruction = "Write this value as JSON text.";
    private const string DefinitionPrefix = "#/$defs/";
    private const int MaxDepth = 128;

    /// <summary>Rewrites every unconstrained member of <paramref name="schema"/> in place; returns whether any was found.</summary>
    internal static bool Encode(JsonObject root, JsonNode? schema)
    {
        if (schema is not JsonObject node)
            return false;

        var found = false;
        if (node["properties"] is JsonObject properties)
        {
            foreach (var name in properties.Select(static property => property.Key).ToArray())
                found |= EncodeChild(root, properties, name);
        }

        found |= EncodeChild(root, node, "items");
        if (node["additionalProperties"] is JsonObject)
            found |= EncodeChild(root, node, "additionalProperties");
        foreach (var keyword in (string[])["anyOf", "oneOf", "allOf"])
        {
            if (node[keyword] is not JsonArray branches)
                continue;
            for (var index = 0; index < branches.Count; index++)
            {
                if (IsOpen(branches[index]))
                {
                    branches[index] = Encoded(branches[index]);
                    found = true;
                }
                else
                {
                    found |= Encode(root, branches[index]);
                }
            }
        }

        if (ReferenceEquals(node, root) && node["$defs"] is JsonObject definitions)
        {
            foreach (var name in definitions.Select(static definition => definition.Key).ToArray())
                found |= EncodeChild(root, definitions, name);
        }

        return found;
    }

    /// <summary>
    /// Returns the arguments with each string in an unconstrained position replaced by the JSON it holds. Strings
    /// that are not valid JSON, and every other value, are left as they are.
    /// </summary>
    internal static IDictionary<string, object?> DecodeArguments(IDictionary<string, object?> arguments, JsonObject schema)
    {
        var properties = Resolve(schema, schema)?["properties"] as JsonObject;
        Dictionary<string, object?>? decoded = null;
        foreach (var (name, value) in arguments)
        {
            if (properties?[name] is not { } propertySchema || ToNode(value, out var node) is false)
                continue;

            var changed = false;
            var result = Decode(schema, node, propertySchema, 0, ref changed);
            if (!changed)
                continue;
            decoded ??= new Dictionary<string, object?>(arguments, StringComparer.Ordinal);
            decoded[name] = result;
        }

        return decoded ?? arguments;
    }

    private static bool EncodeChild(JsonObject root, JsonObject owner, string name)
    {
        if (!owner.ContainsKey(name))
            return false;
        if (!IsOpen(owner[name]))
            return Encode(root, owner[name]);
        owner[name] = Encoded(owner[name]);
        return true;
    }

    private static JsonObject Encoded(JsonNode? open)
    {
        var description = (open as JsonObject)?["description"] is JsonValue value && value.TryGetValue<string>(out var text) &&
                          !string.IsNullOrWhiteSpace(text)
            ? text.TrimEnd() + " " + Instruction
            : Instruction;
        return new JsonObject { ["type"] = "string", ["description"] = description };
    }

    private static bool IsOpen(JsonNode? schema) => schema switch
    {
        JsonValue value => value.GetValueKind() == JsonValueKind.True,
        JsonObject node => !node.Any(static keyword => keyword.Key is "type" or "$ref" or "anyOf" or "oneOf" or "allOf" or "enum"
            or "const" or "properties" or "items" or "additionalProperties" or "not"),
        _ => false
    };

    private static JsonNode? Decode(JsonObject root, JsonNode? value, JsonNode? schema, int depth, ref bool changed)
    {
        if (depth > MaxDepth || Resolve(root, schema) is not { } resolved)
            return value;

        if (IsOpen(resolved))
        {
            if (value is not JsonValue text || !text.TryGetValue<string>(out var json))
                return value;
            try
            {
                var parsed = JsonNode.Parse(json);
                changed = true;
                return parsed;
            }
            catch (JsonException)
            {
                return value;
            }
        }

        if (resolved is not JsonObject node)
            return value;

        foreach (var keyword in (string[])["anyOf", "oneOf"])
        {
            if (node[keyword] is not JsonArray branches)
                continue;
            foreach (var branch in branches)
            {
                if (Resolve(root, branch) is { } candidate && Matches(value, candidate))
                    return Decode(root, value, candidate, depth + 1, ref changed);
            }
            return value;
        }

        switch (value)
        {
            case JsonObject instance:
                var properties = node["properties"] as JsonObject;
                var additional = node["additionalProperties"] as JsonObject;
                foreach (var name in instance.Select(static property => property.Key).ToArray())
                {
                    var childSchema = properties?[name] ?? additional;
                    if (childSchema is null)
                        continue;
                    var child = instance[name];
                    var result = Decode(root, child, childSchema, depth + 1, ref changed);
                    if (!ReferenceEquals(result, child))
                        instance[name] = result;
                }
                break;
            case JsonArray array when node["items"] is { } items:
                for (var index = 0; index < array.Count; index++)
                {
                    var child = array[index];
                    var result = Decode(root, child, items, depth + 1, ref changed);
                    if (!ReferenceEquals(result, child))
                        array[index] = result;
                }
                break;
        }

        return value;
    }

    private static JsonNode? Resolve(JsonObject root, JsonNode? schema)
    {
        for (var hops = 0; hops < MaxDepth && schema is JsonObject node && node["$ref"] is JsonValue reference; hops++)
        {
            if (!reference.TryGetValue<string>(out var target) || !target.StartsWith(DefinitionPrefix, StringComparison.Ordinal))
                return null;
            schema = root["$defs"]?[target[DefinitionPrefix.Length..]];
        }

        return schema;
    }

    /// <summary>Whether <paramref name="value"/> can belong to <paramref name="branch"/>; used to pick a union branch.</summary>
    private static bool Matches(JsonNode? value, JsonNode branch)
    {
        if (IsOpen(branch))
            return true;
        if (branch is not JsonObject schema)
            return false;
        if (schema["anyOf"] is not null || schema["oneOf"] is not null)
            return true;

        var kind = value switch
        {
            null => "null",
            JsonObject => "object",
            JsonArray => "array",
            JsonValue scalar => scalar.GetValueKind() switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                _ => "null"
            },
            _ => "null"
        };

        if (schema["type"] is { } type &&
            !(type is JsonArray types ? types.Any(item => TypeAllows(item?.GetValue<string>(), kind)) : TypeAllows(type.GetValue<string>(), kind)))
            return false;

        if (value is not JsonObject instance)
            return kind != "object";

        if (schema["required"] is JsonArray required && required.Any(name => !instance.ContainsKey(name?.GetValue<string>() ?? string.Empty)))
            return false;
        if (schema["additionalProperties"] is JsonValue closed && closed.GetValueKind() == JsonValueKind.False &&
            instance.Any(property => (schema["properties"] as JsonObject)?.ContainsKey(property.Key) != true))
            return false;
        return true;
    }

    private static bool TypeAllows(string? type, string kind) =>
        type == kind || (type == "integer" && kind == "number");

    private static bool ToNode(object? value, out JsonNode? node)
    {
        switch (value)
        {
            case null:
                node = null;
                return true;
            case JsonNode json:
                node = json.DeepClone();
                return true;
            case JsonElement element:
                node = JsonNode.Parse(element.GetRawText());
                return true;
            case string text:
                node = JsonValue.Create(text);
                return true;
            default:
                node = null;
                return false;
        }
    }
}
