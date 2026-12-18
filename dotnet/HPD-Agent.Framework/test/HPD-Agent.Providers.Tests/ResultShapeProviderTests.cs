#pragma warning disable OPENAI001
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Anthropic;
using Anthropic.Core;
using GenerativeAI.Core;
using GenerativeAI.Microsoft.Extensions;
using HPD.Agent.Providers.GoogleAI;
using HPD.Agent.Providers.OpenAICompatible;
using HPD.Agent.Providers.OpenRouter;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace HPD.Agent.Providers.Tests.ToolGraphSchemas;

/// <summary>
/// Result shapes in tool descriptions (058): the options ResultShapedTools shapes, sent by AgentTurn, go through each provider's real
/// request-building path, and the tool description on the wire carries the <c>Returns:</c> line exactly when the
/// setting is on.
/// </summary>
public sealed class ResultShapeProviderTests
{
    private const string Description = "Looks up an order by id.";

    private static readonly Lazy<AIFunction> LookupFunction = new(() =>
        Assert.Single(ShapeProbeHarnessRegistration.CreateToolHarness(new ShapeProbeHarness())));

    private static readonly Uri Fixture = new("https://fixture.invalid/");

    public static TheoryData<string, bool> Providers()
    {
        var data = new TheoryData<string, bool>();
        foreach (var provider in ((IEnumerable<object[]>)ToolGraphSchemaProviderTests.PassThroughProviders).Select(static row => (string)row[0])
                     .Concat(["bedrock", "gemini"]))
        {
            data.Add(provider, true);
            data.Add(provider, false);
        }
        return data;
    }

    [Fact]
    public void ProbeTool_DeclaresItsResultShape()
    {
        Assert.Equal(Description, LookupFunction.Value.Description);
        Assert.Equal("Returns: { id: string, total: integer }", ResultShapeText.DescriptionLine(LookupFunction.Value.ReturnJsonSchema));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task WireDescription_CarriesTheReturnsLine_OnlyWhenOn(string provider, bool on)
    {
        var sent = await SentDescription(provider, on);

        var expected = on
            ? Description + "\n" + ResultShapeText.DescriptionLine(LookupFunction.Value.ReturnJsonSchema)
            : Description;
        Assert.Equal(expected, sent);
    }

    private static Task<string?> SentDescription(string provider, bool on) => provider switch
    {
        "openai-chat" => Http(on, Path("function", "description"), (http, _) =>
            new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) })
                .GetChatClient("fixture").AsIChatClient()),
        "openai-chat-strict" => Http(on, Path("function", "description"), (http, _) =>
            new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) })
                .GetChatClient("fixture").AsIChatClient(), strict: true),
        "openai-responses" => Http(on, Path("description"), (http, _) =>
            new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) })
                .GetResponsesClient().AsIChatClient("fixture")),
        "openai-responses-strict" => Http(on, Path("description"), (http, _) =>
            new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions { Transport = new HttpClientPipelineTransport(http) })
                .GetResponsesClient().AsIChatClient("fixture"), strict: true),
        "anthropic" => Http(on, Path("description"), (http, disposables) =>
        {
            var sdk = new AnthropicClient(new ClientOptions { ApiKey = "test", HttpClient = http });
            disposables.Add(sdk);
            return sdk.AsIChatClient("fixture", 4096);
        }),
        "openai-compatible-strict" => Http(on, Path("function", "description"), (http, _) =>
        {
            http.BaseAddress = Fixture;
            return new OpenAICompatibleChatClient(http, new OpenAICompatibleChatClientOptions
            {
                ProviderKey = "test",
                DisplayName = "Test",
                ProviderUri = Fixture,
                DefaultModelId = "fixture",
                RequestProfile = OpenAICompatibleRequestProfile.All
            });
        }, strict: true),
        "openrouter" => Http(on, Path("function", "description"), (http, _) =>
        {
            http.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
            return new OpenRouterChatClient(http, "fixture");
        }),
        "ollama" => Http(on, Path("function", "description"), (http, _) =>
        {
            http.BaseAddress = new Uri("http://fixture.invalid/");
            return new OllamaApiClient(http, "fixture");
        }),
        "mistral" => Http(on, Path("function", "description"), (http, _) =>
        {
            http.BaseAddress = Fixture;
            var client = new global::Mistral.MistralClient(http, Fixture, null, false);
            client.AuthorizeUsingBearer("test");
            return client;
        }),
        "cohere" => Http(on, Path("function", "description"), (http, _) =>
        {
            http.BaseAddress = Fixture;
            var client = new global::Cohere.CohereClient(http, Fixture, null, false);
            client.AuthorizeUsingBearer("test");
            return client;
        }),
        "together" => Http(on, Path("function", "description"), (http, _) =>
        {
            http.BaseAddress = Fixture;
            var client = new global::Together.TogetherClient(http, Fixture, null, false);
            client.AuthorizeUsingBearer("test");
            return client;
        }),
        "bedrock" => Bedrock(on),
        "gemini" => Gemini(on),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static string[] Path(params string[] path) => path;

    /// <summary>Shapes the request as the agent does (ResultShapedTools) and sends it through AgentTurn to <paramref name="client"/>, which may fail once it has sent it.</summary>
    private static async Task Send(IChatClient client, bool on, bool strict = false)
    {
        var options = new ChatOptions { Tools = [LookupFunction.Value], ModelId = "fixture" };
        if (strict)
            options.AdditionalProperties = new AdditionalPropertiesDictionary { ["strict"] = true };
        var shaped = new ResultShapedTools().Apply(
            options, new AgentConfig { ToolOutputs = new ToolOutputSettings { ShowResultShape = on } }, null);
        if (on)
            Assert.NotSame(options, shaped);
        else
            Assert.Same(options, shaped);
        try
        {
            await foreach (var _ in new AgentTurn().RunAsync([new ChatMessage(ChatRole.User, "look up A-1")], shaped, client))
            {
            }
        }
        catch (Exception)
        {
            // The capture answers with an error once the request is on the wire.
        }
        Assert.Equal(Description, LookupFunction.Value.Description);
    }

    private static async Task<string?> Http(bool on, string[] path, Func<HttpClient, List<IDisposable>, IChatClient> create, bool strict = false)
    {
        using var capture = new CaptureRequest();
        using var http = new HttpClient(capture);
        var disposables = new List<IDisposable>();
        try
        {
            using var client = create(http, disposables);
            await Send(client, on, strict);
        }
        finally
        {
            foreach (var disposable in disposables)
                disposable.Dispose();
        }

        var body = Assert.IsType<string>(capture.Body);
        var tools = JsonNode.Parse(body)!["tools"]!.AsArray();
        JsonNode? tool = Assert.Single(tools);
        foreach (var name in path)
            tool = tool![name];
        return tool?.GetValue<string>();
    }

    private static async Task<string?> Bedrock(bool on)
    {
        using var sdk = new CaptureBedrockRequest();
        using var client = new ToolSchemaCompatibilityChatClient(sdk.AsIChatClient("fixture"), HPD.Agent.Providers.Bedrock.BedrockProvider.ToolSchemas);
        await Send(client, on);

        var tools = Assert.IsType<ToolConfiguration>(sdk.ToolConfig).Tools;
        return Assert.Single(tools).ToolSpec.Description;
    }

    private static async Task<string?> Gemini(bool on)
    {
        var simulation = new GeminiCapture();
        await Send(simulation.Client, on);

        var declaration = Assert.Single(simulation.Body!["tools"]![0]!["functionDeclarations"]!.AsArray())!;
        Assert.Equal("LookupProbeOrder", declaration["name"]!.GetValue<string>());
        return declaration["description"]?.GetValue<string>();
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
        public ToolConfiguration? ToolConfig { get; private set; }

        public override Task<ConverseResponse> ConverseAsync(ConverseRequest request, CancellationToken cancellationToken = default)
        {
            ToolConfig = request.ToolConfig;
            throw new InvalidOperationException("Capture complete");
        }

        public override Task<ConverseStreamResponse> ConverseStreamAsync(ConverseStreamRequest request, CancellationToken cancellationToken = default)
        {
            ToolConfig = request.ToolConfig;
            throw new InvalidOperationException("Capture complete");
        }
    }

    /// <summary>
    /// Gemini's request as the SDK builds it (<c>ToGenerateContentRequest</c>) behind HPD's schema client and
    /// platform adapter, with the HTTP exchange replaced by a text reply (as in <c>GoogleJsonSchemaTests</c>).
    /// </summary>
    private sealed class GeminiCapture : IChatClient
    {
        private static readonly JsonSerializerOptions SdkJson = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true
        };

        private readonly GoogleImageToolResultPlatformAdapter _adapter = new("test", "v1beta", false, "gemini-3-flash-preview");

        public GeminiCapture() => Client = new GoogleJsonSchemaChatClient(this, _adapter.Schemas);

        public IChatClient Client { get; }

        public JsonObject? Body { get; private set; }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await SendAsync(messages, options, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await SendAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private async Task SendAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://generativelanguage.googleapis.com/v1beta/models/gemini-3-flash-preview:generateContent")
            {
                Content = new StringContent(JsonSerializer.Serialize(messages.ToGenerateContentRequest(options), SdkJson), Encoding.UTF8, "application/json")
            };
            await ((IPlatformAdapter)_adapter).AddAuthorizationAsync(request, false, cancellationToken);
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        }
    }
}

public sealed record ShapeProbeOrder(string Id, int Total);

public partial class ShapeProbeHarness
{
    [AIFunction]
    [System.ComponentModel.Description("Looks up an order by id.")]
    public ShapeProbeOrder LookupProbeOrder(string id) => new(id, 1);
}
