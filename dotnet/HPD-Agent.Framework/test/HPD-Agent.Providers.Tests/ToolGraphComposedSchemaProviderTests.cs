using Amazon.BedrockRuntime;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;
using Xunit.Abstractions;

namespace HPD.Agent.Providers.Tests.ToolGraphSchemas;

/// <summary>
/// The real plan schema, composed with every HPD Graph operator (048 6.4b), through each provider's request path.
/// Each test asserts what the adapter does to the schema; whether the provider's service accepts the result is
/// untested live.
/// </summary>
public sealed partial class ToolGraphSchemaProviderTests(ITestOutputHelper output)
{
    /// <summary>The composed plan tool: the generated plan schema with the operator vocabulary.</summary>
    internal static AIFunction ComposedPlan { get; } = new SchemaFunction(
        "execute_tool_graph", "Runs a plan of tool calls.", ToolGraphSchema.Compose(ToolGraphPlan.AIContract.JsonSchema, mode: ToolGraphSchemaMode.Full));

    private sealed class SchemaFunction(string name, string description, JsonElement schema) : AIFunction
    {
        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema { get; } = schema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static JsonElement Composed => ComposedPlan.JsonSchema;

    [Fact]
    public void ComposedSchema_HasTheShapesTheProvidersAreAskedToCarry()
    {
        var definitions = Composed.GetProperty("$defs");

        // 114 operators (the default set), the expression, literal, when and upstream definitions, the options objects and the plan's own.
        Assert.True(definitions.EnumerateObject().Count() > 120);
        Assert.Equal(JsonValueKind.Array, definitions.GetProperty("expression").GetProperty("anyOf").ValueKind);
        Assert.True(definitions.GetProperty("expression").GetProperty("anyOf").GetArrayLength() > 114);
        Assert.Contains("minItems", Composed.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("maxItems", Composed.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("\"enum\"", Composed.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(PassThroughProviders))]
    public async Task PassThroughProviders_SendTheComposedSchemaUnchanged(string provider)
    {
        var parameters = await CaptureParameters(provider, ComposedPlan);

        // The strict OpenAI paths (the OpenAI client library) make every property of the ROOT object required; nothing nested changes.
        var differences = Differences(JsonNode.Parse(Composed.GetRawText()), JsonNode.Parse(parameters.GetRawText()));
        var rootRequired = provider is "openai-chat-strict" or "openai-responses-strict";
        Assert.True(rootRequired ? differences is ["$.required: [\"steps\"] -> [\"maxConcurrency\",\"steps\",\"timeout\"]"] : differences.Count == 0,
            $"{provider} changed the schema: " + string.Join("; ", differences));
        output.WriteLine($"{provider}: request shape: the composed schema ({Composed.GetRawText().Length} characters, {Composed.GetProperty("$defs").EnumerateObject().Count()} $defs) is sent "
            + (rootRequired ? "with the root's maxConcurrency and timeout added to required (no other change)" : "byte for byte") + "; live acceptance: untested live");
    }

    [Fact]
    public async Task OpenAIStrict_FlagsTheToolStrictAndOnlyRequiresTheRootProperties()
    {
        using var tool = JsonDocument.Parse(await OpenAIChat(strict: true, ComposedPlan));

        Assert.True(tool.RootElement.GetProperty("function").GetProperty("strict").GetBoolean());
        // Only the root's required list changes (see PassThroughProviders_SendTheComposedSchemaUnchanged).
        var sent = tool.RootElement.GetProperty("function").GetProperty("parameters");
        Assert.Equal(["maxConcurrency", "steps", "timeout"], sent.GetProperty("required").EnumerateArray().Select(static name => name.GetString()));
        Assert.True(JsonElement.DeepEquals(Composed.GetProperty("$defs"), sent.GetProperty("$defs")));
        // What a strict-mode service would see: objects whose properties are not all required.
        var optional = new List<string>();
        OptionalProperties(Composed, "$", optional);
        output.WriteLine("openai strict: request shape: strict=true, root required extended, nothing nested changed; strict-mode requirement 'every property required' "
            + $"is not met by {optional.Count} objects: {string.Join(", ", optional.Take(6))}...; live acceptance: untested live");
        Assert.DoesNotContain(optional, static path => path.Contains(".op.", StringComparison.Ordinal));
        Assert.All(optional, static path => Assert.True(
            path.Contains("options.", StringComparison.Ordinal) || path.Contains("Step", StringComparison.Ordinal) ||
            path.Contains("Repeat", StringComparison.Ordinal) || path.Contains("Branch", StringComparison.Ordinal) ||
            path == "$", path));
    }

    [Fact]
    public async Task Bedrock_WithoutCompatibility_DropsTheDefinitionsTheOperatorsDependOn()
    {
        using var sdk = new CaptureBedrockRequest();
        using var client = sdk.AsIChatClient("fixture");
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(Messages(), Options(tool: ComposedPlan)));

        var sent = Wire(sdk.Request!);
        var dangling = References(sent).Where(reference => Resolve(sent, reference) is null).Distinct().Count();
        output.WriteLine($"bedrock (no wrapper): request shape: root $defs dropped, {dangling} distinct $ref targets dangle; live acceptance: untested live");
        Assert.Null(sent["$defs"]);
        Assert.True(dangling > 0);
    }

    [Fact]
    public async Task Bedrock_WithTheCompatibilityWrapper_CarriesEveryDefinitionAndTheirKeywords()
    {
        using var sdk = new CaptureBedrockRequest();
        using var client = new ToolSchemaCompatibilityChatClient(sdk.AsIChatClient("fixture"), HPD.Agent.Providers.Bedrock.BedrockProvider.ToolSchemas);
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(Messages(), Options(tool: ComposedPlan)));

        var sent = Wire(sdk.Request!);
        // The wrapper hosts the definitions under the first object or array root property: in the real plan the generated
        // schema lists properties alphabetically (maxConcurrency, steps, timeout), so that is steps, not the integer maxConcurrency.
        Assert.Equal(["maxConcurrency", "steps", "timeout"], sent["properties"]!.AsObject().Select(static property => property.Key));
        Assert.Null(sent["properties"]!["maxConcurrency"]!["$defs"]);
        var host = sent["properties"]!.AsObject().Single(static property => property.Value!["$defs"] is not null);
        Assert.Equal("steps", host.Key);
        Assert.Contains("array", host.Value!["type"]!.ToJsonString(), StringComparison.Ordinal);
        var definitions = host.Value!["$defs"]!.AsObject();
        var original = JsonNode.Parse(Composed.GetRawText())!["$defs"]!.AsObject();
        Assert.Equal(original.Count, definitions.Count);
        var references = References(sent).Distinct().ToArray();
        Assert.All(references, reference => Assert.NotNull(Resolve(sent, reference)));
        Assert.All(references, static reference => Assert.StartsWith("#/properties/steps/$defs/", reference, StringComparison.Ordinal));
        // Recursion, anyOf of references, bounded arrays, enums and closed objects all survive the SDK's document conversion.
        var relocated = JsonNode.Parse(definitions.ToJsonString().Replace("#/properties/steps/$defs/", "#/$defs/", StringComparison.Ordinal))!;
        Assert.True(JsonNode.DeepEquals(original, relocated),
            "the relocated definitions differ from the composed ones: " + string.Join("; ", Differences(original, relocated)));
        Assert.Equal("array", definitions["op.equals"]!["properties"]!["equals"]!["type"]!.GetValue<string>());
        Assert.Null(definitions["op.equals"]!["properties"]!["equals"]!["minItems"]);
        Assert.Equal(3, definitions["op.equals"]!["properties"]!["equals"]!["maxItems"]!.GetValue<int>());
        output.WriteLine($"bedrock (wrapper): request shape: {definitions.Count} $defs relocated under properties.steps (the first array/object root property; was maxConcurrency, an integer) and "
            + $"{references.Length} reference targets resolve; definitions identical to the composed ones; live acceptance: untested live");
    }

    /// <summary>The JSON paths where two schemas differ, to the first few differences.</summary>
    internal static IReadOnlyList<string> Differences(JsonNode? expected, JsonNode? actual, string path = "$", int limit = 12)
    {
        var found = new List<string>();
        void Walk(JsonNode? left, JsonNode? right, string at)
        {
            if (found.Count >= limit)
                return;
            switch (left, right)
            {
                case (JsonObject a, JsonObject b):
                    foreach (var key in a.Select(static p => p.Key).Union(b.Select(static p => p.Key)))
                    {
                        if (!a.ContainsKey(key)) found.Add($"{at}.{key}: added {Short(b[key])}");
                        else if (!b.ContainsKey(key)) found.Add($"{at}.{key}: removed {Short(a[key])}");
                        else Walk(a[key], b[key], at + "." + key);
                    }
                    break;
                case (JsonArray a, JsonArray b) when a.Count == b.Count:
                    for (var index = 0; index < a.Count; index++)
                        Walk(a[index], b[index], $"{at}[{index}]");
                    break;
                default:
                    if (!JsonNode.DeepEquals(left, right))
                        found.Add($"{at}: {Short(left)} -> {Short(right)}");
                    break;
            }
        }
        Walk(expected, actual, path);
        return found;
    }

    private static string Short(JsonNode? node)
    {
        var text = node?.ToJsonString() ?? "null";
        return text.Length > 80 ? text[..80] + "..." : text;
    }

    // Objects (by path) with a property that is not in required: strict mode wants every property required.
    private static void OptionalProperties(JsonElement node, string path, List<string> found)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            {
                var required = node.TryGetProperty("required", out var list) ? list.EnumerateArray().Select(static name => name.GetString()).ToHashSet() : [];
                if (properties.EnumerateObject().Any(property => !required.Contains(property.Name)))
                    found.Add(path);
            }
            foreach (var property in node.EnumerateObject())
                OptionalProperties(property.Value, path + "." + property.Name, found);
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in node.EnumerateArray())
                OptionalProperties(item, $"{path}[{index++}]", found);
        }
    }
}
