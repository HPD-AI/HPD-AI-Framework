using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers;

/// <summary>
/// Describes how a provider's request path mangles tool parameter schemas, and rewrites them into an equivalent
/// form that the path keeps.
/// </summary>
/// <remarks>
/// Generated tool schemas can use key-discriminated unions (<c>oneOf</c>), recursive contracts
/// (<c>$defs</c> and <c>$ref</c>) and opaque JSON values (<c>{}</c>). A provider SDK that rewrites tool schemas can
/// drop those shapes without an error. <see cref="Adapt"/> either rewrites the schema into a form that survives or
/// throws <see cref="NotSupportedException"/> naming the tool and the shape, so a request is never sent with a
/// silently weakened schema.
/// </remarks>
/// <example>
/// <code>
/// var compatibility = new ToolSchemaCompatibility("AWS Bedrock") { RelocateDefinitions = true };
/// IChatClient client = new ToolSchemaCompatibilityChatClient(sdkClient, compatibility);
/// </code>
/// </example>
public sealed record ToolSchemaCompatibility(string ProviderName)
{
    private const string DefinitionPrefix = "#/$defs/";

    /// <summary>
    /// Moves root <c>$defs</c> under a root property and rewrites references to point there, for SDKs
    /// that keep only <c>type</c>, <c>properties</c> and <c>required</c> at the schema root. The host is the first root
    /// property whose schema is an object or an array, which keeps whole subschemas and is not a scalar the model fills
    /// with a value; the property order is not changed. A schema whose root properties are all scalars hosts them under
    /// the first property. A root union cannot be carried by such a path and is rejected.
    /// </summary>
    public bool RelocateDefinitions { get; init; }

    /// <summary>
    /// Returns the schema to send for a tool, rewritten as declared, or the schema itself when nothing needed
    /// rewriting.
    /// </summary>
    /// <exception cref="NotSupportedException">The schema uses a shape this provider's path cannot carry.</exception>
    public JsonElement Adapt(string toolName, JsonElement schema)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (!RelocateDefinitions || schema.ValueKind != JsonValueKind.Object)
            return schema;

        var root = JsonNode.Parse(schema.GetRawText())!.AsObject();
        if (root.ContainsKey("oneOf") || root.ContainsKey("anyOf") || root.ContainsKey("allOf"))
            throw Unsupported(toolName, "its arguments are a union at the schema root");
        if (root["$defs"] is not JsonObject definitions)
            return schema;
        if (root["properties"] is not JsonObject properties || HostProperty(properties) is not { Value: JsonObject host } first)
            throw Unsupported(toolName, "its arguments declare definitions but no object property to carry them");

        var pointer = "#/properties/" + first.Key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal) + "/$defs/";
        root.Remove("$defs");
        RewriteReferences(root, pointer);
        RewriteReferences(definitions, pointer);
        host["$defs"] = definitions;

        using var document = JsonDocument.Parse(root.ToJsonString());
        return document.RootElement.Clone();
    }

    // The first property that is an object or an array, else the first property.
    private static KeyValuePair<string, JsonNode?>? HostProperty(JsonObject properties)
    {
        KeyValuePair<string, JsonNode?>? first = null;
        foreach (var property in properties)
        {
            if (property.Value is not JsonObject schema)
                continue;
            first ??= property;
            if (IsContainer(schema["type"]))
                return property;
        }
        return first;
    }

    private static bool IsContainer(JsonNode? type) => type switch
    {
        JsonValue value when value.TryGetValue<string>(out var name) => name is "object" or "array",
        JsonArray names => names.Any(static name => name is JsonValue value && value.TryGetValue<string>(out var text) && text is "object" or "array"),
        _ => false
    };

    private static void RewriteReferences(JsonNode? node, string pointer)
    {
        switch (node)
        {
            case JsonObject schema:
                if (schema["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var target) &&
                    target.StartsWith(DefinitionPrefix, StringComparison.Ordinal))
                {
                    schema["$ref"] = pointer + target[DefinitionPrefix.Length..];
                }
                foreach (var child in schema.Select(static child => child.Value).ToArray())
                    RewriteReferences(child, pointer);
                break;
            case JsonArray array:
                foreach (var child in array.ToArray())
                    RewriteReferences(child, pointer);
                break;
        }
    }

    private NotSupportedException Unsupported(string toolName, string problem) =>
        new($"{ProviderName} cannot send the tool '{toolName}': {problem}, " +
            $"and {ProviderName}'s tool schema conversion would drop that part of the schema. " +
            "Use another provider for this tool, or change the tool's parameter type.");
}

/// <summary>Sends tools with schemas rewritten by a <see cref="ToolSchemaCompatibility"/>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ToolSchemaCompatibilityChatClient(IChatClient innerClient, ToolSchemaCompatibility compatibility)
    : DelegatingChatClient(innerClient)
{
    private readonly ConditionalWeakTable<AITool, AITool> _adapted = new();

    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetResponseAsync(messages, Adapt(options), cancellationToken);

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        InnerClient.GetStreamingResponseAsync(messages, Adapt(options), cancellationToken);

    private ChatOptions? Adapt(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools)
            return options;

        AITool[]? adapted = null;
        for (var index = 0; index < tools.Count; index++)
        {
            var tool = tools[index];
            var replacement = tool is AIFunctionDeclaration declaration
                ? _adapted.GetValue(declaration, _ => AdaptDeclaration(declaration))
                : tool;
            if (ReferenceEquals(replacement, tool))
                continue;
            adapted ??= tools.ToArray();
            adapted[index] = replacement;
        }

        if (adapted is null)
            return options;
        var copy = options.Clone();
        copy.Tools = adapted;
        return copy;
    }

    private AITool AdaptDeclaration(AIFunctionDeclaration declaration)
    {
        var schema = compatibility.Adapt(declaration.Name, declaration.JsonSchema);
        if (JsonElement.DeepEquals(schema, declaration.JsonSchema))
            return declaration;
        return declaration is AIFunction function
            ? new AdaptedFunction(function, schema)
            : new AdaptedDeclaration(declaration, schema);
    }

    private sealed class AdaptedFunction(AIFunction inner, JsonElement schema) : DelegatingAIFunction(inner)
    {
        public override JsonElement JsonSchema => schema;
    }

    private sealed class AdaptedDeclaration(AIFunctionDeclaration inner, JsonElement schema) : AIFunctionDeclaration
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override JsonElement JsonSchema => schema;
        public override JsonElement? ReturnJsonSchema => inner.ReturnJsonSchema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties => inner.AdditionalProperties;
        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            base.GetService(serviceType, serviceKey) ?? inner.GetService(serviceType, serviceKey);
    }
}
