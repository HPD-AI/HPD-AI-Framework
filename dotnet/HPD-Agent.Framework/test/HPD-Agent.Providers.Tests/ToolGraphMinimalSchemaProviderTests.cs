using Amazon.BedrockRuntime;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests.ToolGraphSchemas;

/// <summary>
/// The MINIMAL plan schema (048 6.4c, the default: the plan as plain JSON, steps an array of open objects) through each
/// provider's request path. Each test asserts what the adapter does to the schema; whether the provider's service accepts
/// the result is untested live.
/// </summary>
public sealed partial class ToolGraphSchemaProviderTests
{
    /// <summary>The plan tool with the default (minimal) schema.</summary>
    internal static AIFunction MinimalPlan { get; } = new SchemaFunction(
        "execute_tool_graph", "Runs a plan of tool calls.", ToolGraphSchema.Compose(ToolGraphPlan.AIContract.JsonSchema));

    private static JsonElement Minimal => MinimalPlan.JsonSchema;

    [Theory]
    [MemberData(nameof(PassThroughProviders))]
    public async Task Minimal_PassThroughProviders_SendTheSchemaUnchanged_ExceptStrictRequiredOfTheRoot(string provider)
    {
        var parameters = await CaptureParameters(provider, MinimalPlan);

        var differences = Differences(JsonNode.Parse(Minimal.GetRawText()), JsonNode.Parse(parameters.GetRawText()));
        // Their SDK paths close the root object (additionalProperties:false; the minimal plan has no other closed object to
        // close); the strict OpenAI paths also make every root property required. steps.items stays {"type":"object"}.
        var closes = provider is "openai-chat" or "openai-chat-strict" or "openai-responses" or "openai-responses-strict" or "anthropic" or "ollama";
        var requires = provider is "openai-chat-strict" or "openai-responses-strict";
        var expected = new List<string>();
        if (requires)
            expected.Add("$.required: [\"steps\"] -> [\"steps\",\"maxConcurrency\",\"timeout\"]");
        if (closes)
            expected.Add("$.additionalProperties: added false");
        Assert.True(differences.SequenceEqual(expected), $"{provider} changed the schema: " + string.Join("; ", differences));
        Assert.Equal("""{"type":"object"}""", JsonNode.Parse(parameters.GetProperty("properties").GetProperty("steps").GetProperty("items").GetRawText())!.ToJsonString());
        output.WriteLine($"{provider}: request shape (minimal): "
            + (expected.Count == 0 ? "the schema is sent byte for byte" : "the schema is sent with " + string.Join(" and ", expected.Select(static e => e[..e.IndexOf(':', StringComparison.Ordinal)])) + " changed (" + string.Join("; ", expected) + ")")
            + "; steps.items stays {\"type\":\"object\"} (no properties, nothing added); live acceptance: untested live");
    }

    [Fact]
    public async Task Minimal_Bedrock_HasNoDefinitionsToRelocate_WithOrWithoutTheWrapper()
    {
        foreach (var wrapped in new[] { false, true })
        {
            using var sdk = new CaptureBedrockRequest();
            using var inner = sdk.AsIChatClient("fixture");
            using var client = wrapped
                ? new ToolSchemaCompatibilityChatClient(inner, HPD.Agent.Providers.Bedrock.BedrockProvider.ToolSchemas)
                : inner;
            await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(Messages(), Options(tool: MinimalPlan)));

            var sent = Wire(sdk.Request!);
            Assert.Empty(Differences(JsonNode.Parse(Minimal.GetRawText()), sent));
            Assert.Empty(References(sent));
            output.WriteLine($"bedrock ({(wrapped ? "wrapper" : "no wrapper")}, minimal): request shape: the schema is sent unchanged, no $defs and no $ref so nothing to relocate; live acceptance: untested live");
        }
    }

    [Fact]
    public async Task Minimal_OpenAIStrict_FlagsStrictAndRequiresTheRootProperties()
    {
        using var tool = JsonDocument.Parse(await OpenAIChat(strict: true, MinimalPlan));

        Assert.True(tool.RootElement.GetProperty("function").GetProperty("strict").GetBoolean());
        var sent = tool.RootElement.GetProperty("function").GetProperty("parameters");
        Assert.Equal(["steps", "maxConcurrency", "timeout"], sent.GetProperty("required").EnumerateArray().Select(static name => name.GetString()));
        Assert.False(sent.GetProperty("additionalProperties").GetBoolean());
        var items = sent.GetProperty("properties").GetProperty("steps").GetProperty("items");
        Assert.Equal("""{"type":"object"}""", JsonNode.Parse(items.GetRawText())!.ToJsonString());
        output.WriteLine("openai strict (minimal): request shape: strict=true; the OpenAI client adds maxConcurrency and timeout to the root required list, closes the root (additionalProperties:false) and leaves steps.items "
            + "as {\"type\":\"object\"} (no properties, no additionalProperties:false added). A strict-mode service wants a closed object with every property required, "
            + "which an open step object is not: expect the strict flag to need turning off for this tool; live acceptance: untested live");
    }
}
