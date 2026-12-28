#pragma warning disable OPENAI001
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json.Nodes;
using HPD.Agent.Providers.Mistral;
using HPD.Agent.Providers.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace HPD.Agent.Providers.Tests;

/// <summary>A thread's cache key reaches the providers that route by it, and only those (067).</summary>
public sealed class PromptCacheKeyTests
{
    [Theory]
    [InlineData("responses")]
    [InlineData("completions")]
    [InlineData("mistral")]
    public async Task EveryRequestOfAThreadCarriesTheSameKey_AndAnotherThreadAnother(string api)
    {
        var first = await SendAsync(api, Key("t1"));
        var again = await SendAsync(api, Key("t1"));
        var other = await SendAsync(api, Key("t2"));

        var key = (string?)first["prompt_cache_key"];
        Assert.Matches("^hpd-[0-9a-f]{32}$", key);
        Assert.Equal(key, (string?)again["prompt_cache_key"]);
        Assert.NotEqual(key, (string?)other["prompt_cache_key"]);
        Assert.DoesNotContain("hpd.promptCacheKey", first.ToJsonString());
        Assert.Equal("fixture", (string?)first["model"]);
        Assert.Contains("hello", first.ToJsonString());
    }

    [Fact]
    public async Task TheDevelopersOwnKeyIsKept()
    {
        var openAI = await SendAsync("responses", client =>
        {
            var options = Key("t1")(client);
            options.RawRepresentationFactory = static _ => new CreateResponseOptions { PromptCacheKey = "mine" };
            return options;
        });
        var mistral = await SendAsync("mistral", client =>
            Key("t1")(client).UseMistralChatRequestOptions(new MistralChatRequestOptions { PromptCacheKey = "mine" }));

        Assert.Equal("mine", (string?)openAI["prompt_cache_key"]);
        Assert.Equal("mine", (string?)mistral["prompt_cache_key"]);
    }

    [Fact]
    public async Task AnotherServerThatSpeaksTheApiGetsNoKey() =>
        Assert.Null((await SendAsync("compatible", Key("t1")))["prompt_cache_key"]);

    private static Func<IChatClient, ChatOptions> Key(string thread) => client =>
    {
        var options = new ChatOptions();
        PromptCacheKeyChatClient.Set(options, client, "session", thread);
        return options;
    };

    private static async Task<JsonNode> SendAsync(string api, Func<IChatClient, ChatOptions> options)
    {
        using var capture = new Capture();
        using var http = new HttpClient(capture);
        using var client = api == "mistral"
            ? MistralProvider.CreateChatClient(MistralProvider.CreateMistralClient("test", http, new Uri("https://fixture.test")), "fixture")
            : OpenAIStreamingUsage.CreateChatClient(new OpenAIClient(new ApiKeyCredential("test"), new OpenAIClientOptions
            {
                Transport = new HttpClientPipelineTransport(http),
                RetryPolicy = new ClientRetryPolicy(0)
            }), "fixture", api == "responses" ? null : OpenAIChatApi.ChatCompletions, "openai", sendsCacheKey: api != "compatible");
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync("hello", options(client)));
        return JsonNode.Parse(capture.Body!)!;
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
        }
    }
}
