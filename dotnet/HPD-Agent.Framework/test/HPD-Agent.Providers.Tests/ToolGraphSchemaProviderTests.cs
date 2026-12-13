#pragma warning disable OPENAI001
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Anthropic;
using Anthropic.Core;
using HPD.Agent.Providers;
using HPD.Agent.Providers.OpenAICompatible;
using HPD.Agent.Providers.OpenRouter;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace HPD.Agent.Providers.Tests.ToolGraphSchemas;

/// <summary>
/// Sends the tool schema of a step-list DSL (key-discriminated unions, recursive contracts and an
/// opaque JSON value and a closed operator-keyed condition union) through each provider's real request-building path and inspects what reaches the wire.
/// </summary>
public sealed partial class ToolGraphSchemaProviderTests
{
    private static readonly Lazy<AIFunction> PlanFunction = new(() =>
        Assert.Single(PlanHarnessRegistration.CreateToolHarness(new PlanHarness())));

    /// <summary>The generated step-list tool, shared with the Gemini tests.</summary>
    internal static AIFunction Plan => PlanFunction.Value;

    public static TheoryData<string> PassThroughProviders =>
    [
        "openai-chat", "openai-chat-strict", "openai-responses", "openai-responses-strict", "anthropic",
        "openai-compatible-strict", "openrouter", "ollama", "mistral", "cohere", "together"
    ];

    [Fact]
    public void GeneratedSchema_UsesKeyedUnionsDefinitionsAndOpenValues()
    {
        var schema = PlanFunction.Value.JsonSchema;
        var step = schema.GetProperty("$defs").GetProperty("Step");
        Assert.Equal(3, step.GetProperty("oneOf").GetArrayLength());
        Assert.Equal("#/$defs/Step", schema.GetProperty("properties").GetProperty("steps").GetProperty("items").GetProperty("$ref").GetString());
        Assert.Empty(step.GetProperty("oneOf")[0].GetProperty("properties").GetProperty("args").EnumerateObject());
    }

    [Fact]
    public void GeneratedSchema_PublishesTheConditionAsAClosedOneOfOfOperatorObjects()
    {
        var condition = PlanFunction.Value.JsonSchema.GetProperty("$defs").GetProperty("Condition").GetProperty("oneOf");

        Assert.Equal(["all", "not", "equals", "gt", "in", "exists"], condition.EnumerateArray().Select(static branch => branch.GetProperty("required")[0].GetString()));
        Assert.All(condition.EnumerateArray(), static branch =>
        {
            Assert.False(branch.GetProperty("additionalProperties").GetBoolean());
            Assert.False(branch.TryGetProperty("propertyNames", out _));
            Assert.False(branch.TryGetProperty("minProperties", out _));
        });
    }

    [Theory]
    [MemberData(nameof(PassThroughProviders))]
    public async Task PassThroughProviders_SendTheSchemaUnchanged(string provider)
    {
        var parameters = await CaptureParameters(provider);

        Assert.True(JsonElement.DeepEquals(PlanFunction.Value.JsonSchema, parameters),
            $"{provider} sent: {parameters.GetRawText()}");
    }

    [Fact]
    public async Task OpenAIStrictMode_SendsTheSchemaWithoutTheStrictTransform()
    {
        using var tool = JsonDocument.Parse(await OpenAIChat(strict: true));

        Assert.True(tool.RootElement.GetProperty("function").GetProperty("strict").GetBoolean());
        Assert.True(JsonElement.DeepEquals(PlanFunction.Value.JsonSchema, tool.RootElement.GetProperty("function").GetProperty("parameters")));
    }

    [Fact]
    public async Task Bedrock_WithoutCompatibility_DropsRootDefinitions()
    {
        using var sdk = new CaptureBedrockRequest();
        using var client = sdk.AsIChatClient("fixture");
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(Messages(), Options()));

        var sent = Wire(sdk.Request!);
        Assert.Null(sent["$defs"]);
        Assert.Equal("#/$defs/Step", sent["properties"]!["steps"]!["items"]!["$ref"]!.GetValue<string>());
    }

    [Fact]
    public async Task Bedrock_CarriesRelocatedDefinitionsWhoseReferencesResolve()
    {
        using var sdk = new CaptureBedrockRequest();
        using var client = new ToolSchemaCompatibilityChatClient(sdk.AsIChatClient("fixture"), HPD.Agent.Providers.Bedrock.BedrockProvider.ToolSchemas);
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(Messages(), Options()));

        var sent = Wire(sdk.Request!);
        var definitions = sent["properties"]!["steps"]!["$defs"]!.AsObject();
        Assert.Equal(["Step", "Condition"], definitions.Select(static definition => definition.Key));
        var references = References(sent).ToArray();
        Assert.Contains("#/properties/steps/$defs/Step", references);
        Assert.Contains("#/properties/steps/$defs/Condition", references);
        Assert.All(references, reference => Assert.NotNull(Resolve(sent, reference)));
        Assert.Equal(3, definitions["Step"]!["oneOf"]!.AsArray().Count);
        Assert.Empty(definitions["Step"]!["oneOf"]![0]!["properties"]!["args"]!.AsObject());
        // The closed condition union is relocated whole: six closed one-key objects, operator operands unconstrained.
        var original = JsonNode.Parse(PlanFunction.Value.JsonSchema.GetRawText())!["$defs"]!["Condition"]!;
        Assert.True(JsonNode.DeepEquals(original, RewriteRefs(definitions["Condition"]!)), definitions["Condition"]!.ToJsonString());
    }

    [Fact]
    public void Compatibility_LeavesSchemasWithoutThoseShapesUntouched()
    {
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"q":{"type":"string"}},"required":["q"]}""").RootElement;

        Assert.Equal(schema.GetRawText(), HPD.Agent.Providers.Bedrock.BedrockProvider.ToolSchemas.Adapt("probe", schema).GetRawText());
    }

    [Fact]
    public void Bedrock_RefusesARootUnion()
    {
        var exception = Assert.Throws<NotSupportedException>(() => HPD.Agent.Providers.Bedrock.BedrockProvider.ToolSchemas.Adapt(
            "probe", JsonDocument.Parse("""{"oneOf":[{"type":"object"},{"type":"object"}]}""").RootElement));

        Assert.StartsWith("AWS Bedrock cannot send the tool 'probe': its arguments are a union", exception.Message, StringComparison.Ordinal);
    }

    private static JsonNode Wire(ConverseRequest request) => ToNode(request.ToolConfig.Tools[0].ToolSpec.InputSchema.Json)!;

    private static IEnumerable<string> References(JsonNode? node) => node switch
    {
        JsonObject schema => schema.SelectMany(keyword => keyword.Key == "$ref" && keyword.Value is JsonValue value
            ? [value.GetValue<string>()]
            : References(keyword.Value)),
        JsonArray array => array.SelectMany(References),
        _ => []
    };

    private static JsonNode RewriteRefs(JsonNode node) =>
        JsonNode.Parse(node.ToJsonString().Replace("#/properties/steps/$defs/", "#/$defs/", StringComparison.Ordinal))!;

    private static JsonNode? Resolve(JsonNode root, string reference)
    {
        var node = root;
        foreach (var segment in reference.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
            node = node?[segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)];
        return node;
    }

    private static Task<JsonElement> CaptureParameters(string provider, AIFunction? tool = null) => provider switch
    {
        "openai-chat" => Parameters(OpenAIChat(false, tool), "function", "parameters"),
        "openai-chat-strict" => Parameters(OpenAIChat(true, tool), "function", "parameters"),
        "openai-responses" => Parameters(OpenAIResponses(false, tool), "parameters"),
        "openai-responses-strict" => Parameters(OpenAIResponses(true, tool), "parameters"),
        "anthropic" => Parameters(Anthropic(tool), "input_schema"),
        "openai-compatible-strict" => Parameters(OpenAICompatibleStrict(tool), "function", "parameters"),
        "openrouter" => Parameters(Task.FromResult(OpenRouter(tool)), "function", "parameters"),
        "ollama" => Parameters(Ollama(tool), "function", "parameters"),
        "mistral" => Parameters(Sdk(http => { var c = new global::Mistral.MistralClient(http, Fixture, null, false); c.AuthorizeUsingBearer("test"); return c; }, tool), "function", "parameters"),
        "cohere" => Parameters(Sdk(http => { var c = new global::Cohere.CohereClient(http, Fixture, null, false); c.AuthorizeUsingBearer("test"); return c; }, tool), "function", "parameters"),
        "together" => Parameters(Sdk(http => { var c = new global::Together.TogetherClient(http, Fixture, null, false); c.AuthorizeUsingBearer("test"); return c; }, tool), "function", "parameters"),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static readonly Uri Fixture = new("https://fixture.invalid/");

    private static async Task<JsonElement> Parameters(Task<string> tool, params string[] path)
    {
        var element = JsonDocument.Parse(await tool).RootElement;
        foreach (var name in path)
            element = element.GetProperty(name);
        return element.Clone();
    }

    private static ChatOptions Options(bool strict = false, AIFunction? tool = null)
    {
        var options = new ChatOptions { Tools = [tool ?? PlanFunction.Value], ModelId = "fixture" };
        if (strict)
            options.AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = true };
        return options;
    }

    private static ChatMessage[] Messages() => [new(ChatRole.User, "plan")];

    private static async Task<string> OpenAIChat(bool strict, AIFunction? tool = null)
    {
        using var capture = new CaptureRequest();
        using var http = new HttpClient(capture);
        var sdk = new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) });
        using var client = sdk.GetChatClient("fixture").AsIChatClient();
        return await FirstTool(client, capture, strict, tool);
    }

    private static async Task<string> OpenAIResponses(bool strict, AIFunction? tool = null)
    {
        using var capture = new CaptureRequest();
        using var http = new HttpClient(capture);
        var sdk = new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) });
        using var client = sdk.GetResponsesClient().AsIChatClient("fixture");
        return await FirstTool(client, capture, strict, tool);
    }

    private static async Task<string> Anthropic(AIFunction? tool = null)
    {
        using var capture = new CaptureRequest();
        using var http = new HttpClient(capture);
        using var sdk = new AnthropicClient(new ClientOptions { ApiKey = "test", HttpClient = http });
        using var client = sdk.AsIChatClient("fixture", 4096);
        return await FirstTool(client, capture, strict: false, tool);
    }

    private static async Task<string> OpenAICompatibleStrict(AIFunction? tool = null)
    {
        using var capture = new CaptureRequest();
        using var http = new HttpClient(capture) { BaseAddress = Fixture };
        using var client = new OpenAICompatibleChatClient(http, new OpenAICompatibleChatClientOptions
        {
            ProviderKey = "test",
            DisplayName = "Test",
            ProviderUri = Fixture,
            DefaultModelId = "fixture",
            RequestProfile = OpenAICompatibleRequestProfile.All
        });
        return await FirstTool(client, capture, strict: true, tool);
    }

    private static string OpenRouter(AIFunction? tool = null)
    {
        using var http = new HttpClient { BaseAddress = new Uri("https://openrouter.ai/api/v1/") };
        var client = new OpenRouterChatClient(http, "fixture");
        var method = typeof(OpenRouterChatClient).GetMethod("BuildRequestBody", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var request = (OpenRouterChatRequest)method.Invoke(client, [Messages(), Options(tool: tool), false])!;
        return JsonDocument.Parse(JsonSerializer.Serialize(request, OpenRouterJsonContext.Default.OpenRouterChatRequest))
            .RootElement.GetProperty("tools")[0].GetRawText();
    }

    private static async Task<string> Ollama(AIFunction? tool = null)
    {
        using var capture = new CaptureRequest();
        using var http = new HttpClient(capture) { BaseAddress = new Uri("http://fixture.invalid/") };
        using var client = new OllamaApiClient(http, "fixture");
        return await FirstTool(client, capture, strict: false, tool);
    }

    private static async Task<string> Sdk(Func<HttpClient, IChatClient> create, AIFunction? tool = null)
    {
        using var capture = new CaptureRequest();
        using var http = new HttpClient(capture) { BaseAddress = Fixture };
        using var client = create(http);
        return await FirstTool(client, capture, strict: false, tool);
    }

    private static async Task<string> FirstTool(IChatClient client, CaptureRequest capture, bool strict, AIFunction? tool)
    {
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(Messages(), Options(strict, tool)));
        return JsonDocument.Parse(Assert.IsType<string>(capture.Body)).RootElement.GetProperty("tools")[0].GetRawText();
    }

    private static JsonNode? ToNode(Amazon.Runtime.Documents.Document document)
    {
        if (document.IsDictionary())
        {
            var result = new JsonObject();
            foreach (var (key, value) in document.AsDictionary())
                result[key] = ToNode(value);
            return result;
        }
        if (document.IsList())
            return new JsonArray(document.AsList().Select(ToNode).ToArray());
        if (document.IsString())
            return JsonValue.Create(document.AsString());
        if (document.IsBool())
            return JsonValue.Create(document.AsBool());
        if (document.IsInt())
            return JsonValue.Create(document.AsInt());
        if (document.IsLong())
            return JsonValue.Create(document.AsLong());
        if (document.IsDouble())
            return JsonValue.Create(document.AsDouble());
        return null;
    }

    private sealed class CaptureRequest : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Capture complete"}}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class CaptureBedrockRequest() : AmazonBedrockRuntimeClient(
        new BasicAWSCredentials("test", "test"), Amazon.RegionEndpoint.USEast1)
    {
        public ConverseRequest? Request { get; private set; }

        public override Task<ConverseResponse> ConverseAsync(ConverseRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            throw new InvalidOperationException("Capture complete");
        }
    }
}

/// <summary>A miniature step-list DSL declared with the generator's ToolGraph-facing contract features.</summary>
[AIKeyedUnion]
[AIRecursiveContract(MaxDepth = 4)]
[JsonDerivedType(typeof(ToolStep))]
[JsonDerivedType(typeof(GroupStep))]
[JsonDerivedType(typeof(ChooseStep))]
public abstract record Step
{
    public string? Id { get; init; }
    public Condition? When { get; init; }
}

public sealed record ToolStep : Step
{
    [AIUnionKey] public required string Call { get; init; }
    [AIJsonValue] public JsonElement? Args { get; init; }
}

public sealed record GroupStep : Step
{
    [AIUnionKey] public required IReadOnlyList<Step> Steps { get; init; }
}

public sealed record ChooseStep : Step
{
    [AIUnionKey] public required IReadOnlyList<Branch> Choose { get; init; }
}

public sealed record Branch
{
    public Condition? When { get; init; }
    public bool? Otherwise { get; init; }
    public required IReadOnlyList<Step> Steps { get; init; }
}

[AIKeyedUnion]
[AIRecursiveContract(MaxDepth = 3)]
[JsonDerivedType(typeof(AllCondition))]
[JsonDerivedType(typeof(NotCondition))]
[JsonDerivedType(typeof(EqualsCondition))]
[JsonDerivedType(typeof(GtCondition))]
[JsonDerivedType(typeof(InCondition))]
[JsonDerivedType(typeof(ExistsCondition))]
public abstract record Condition;

public sealed record AllCondition : Condition
{
    [AIUnionKey] public required IReadOnlyList<Condition> All { get; init; }
}

public sealed record NotCondition : Condition
{
    [AIUnionKey] public required Condition Not { get; init; }
}

/// <summary>Operator cases: one required key, the operator, whose value is its operand list. The union has no free key.</summary>
public sealed record EqualsCondition : Condition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("equals")] public required JsonElement Operands { get; init; }
}

public sealed record GtCondition : Condition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("gt")] public required JsonElement Operands { get; init; }
}

public sealed record InCondition : Condition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("in")] public required JsonElement Operands { get; init; }
}

public sealed record ExistsCondition : Condition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("exists")] public required JsonElement Operands { get; init; }
}

public partial class PlanHarness
{
    [AIFunction]
    [System.ComponentModel.Description("Runs a plan of tool calls.")]
    public string RunPlan(IReadOnlyList<Step> steps) => steps.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
