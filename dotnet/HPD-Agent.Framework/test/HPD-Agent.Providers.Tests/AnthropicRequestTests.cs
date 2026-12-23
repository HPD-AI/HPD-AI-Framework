using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Core;
using HPD.Agent.Providers.Anthropic;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>What goes over the wire to Anthropic: the cache marks, and the retry when thinking no longer fits (067).</summary>
public sealed class AnthropicRequestTests
{
    [Fact]
    public async Task ByDefault_ThePromptAndTheConversationAreMarkedForTheCache()
    {
        using var api = new Api(HttpStatusCode.OK, Stream);

        var updates = await api.SendAsync(History(), Options());

        var body = Assert.Single(api.Bodies);
        Assert.Equal(["be brief", "instructions"], body["system"]!.AsArray().Select(static block => (string?)block!["text"]));
        Assert.Equal([null, "5m"], body["system"]!.AsArray().Select(Ttl));
        // The last two messages that are not the model's: where the previous request ended, and where this one does.
        Assert.Equal(["user:", "assistant:,", "user:5m", "assistant:,", "user:5m"], body["messages"]!.AsArray()
            .Select(static message => message!["role"] + ":" + string.Join(",", message["content"]!.AsArray().Select(Ttl))));
        // The thinking comes back with the signature, which the API sends as a piece with no text.
        Assert.Contains(updates.SelectMany(static update => update.Contents).OfType<TextReasoningContent>(), static thinking => thinking.ProtectedData == "c2ln");
    }

    [Fact]
    public async Task MarksOfTheDevelopersOwn_OrTurnedOff_AddNone()
    {
        using var api = new Api(HttpStatusCode.OK, Stream);
        var own = History();
        own[0].Contents[0].WithCacheControl(global::Anthropic.Models.Messages.Ttl.Ttl1h);

        await api.SendAsync(own, Options());
        await api.SendAsync(History(), Options().UseAnthropicChatRequestOptions(new AnthropicChatRequestOptions { CacheControl = new() { Enabled = false } }));

        Assert.Equal([1, 0], api.Bodies.Select(static body => body.ToJsonString().Split("cache_control").Length - 1));
    }

    [Fact]
    public void AConversationKeptLongerThanThePrompt_IsRefusedHere() =>
        Assert.Throws<ArgumentException>(() => new AnthropicChatRequestOptions
        {
            CacheControl = new() { Conversation = AnthropicCacheTtl.OneHour }
        }.ToAdditionalProperties());

    [Fact]
    public async Task ThinkingOfAChangedConversation_IsSentAgainAskingToDropIt_AndAskedForFromThenOn()
    {
        using var api = new Api(HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"messages.1.content.0: Invalid `signature` in `thinking` block. The block is bound to a different conversation."}}""",
            HttpStatusCode.OK, Stream);

        await api.SendAsync(History(), Options());
        await api.SendAsync(History(), Options());

        var otherModel = Options();
        otherModel.ModelId = "claude-older";
        await api.SendAsync(History(), otherModel);

        Assert.Equal(4, api.Bodies.Count);
        Assert.Null(api.Bodies[3]["thinking"]);
        Assert.Null(api.Bodies[0]["thinking"]);
        Assert.Null(api.Betas[0]);
        for (var i = 1; i < 3; i++)
        {
            Assert.Equal("""{"type":"adaptive","block_binding":{"prefix_mismatch_behavior":"drop_block"}}""", api.Bodies[i]["thinking"]!.ToJsonString());
            Assert.Equal("thinking-binding-controls-2026-08-01", api.Betas[i]);
            Assert.True(JsonNode.DeepEquals(api.Bodies[0]["messages"], api.Bodies[i]["messages"]));
        }
    }

    [Fact]
    public async Task AnotherBadRequest_IsNotSentAgain()
    {
        using var api = new Api(HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens is too large"}}""");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => api.SendAsync(History(), Options()));

        Assert.Contains("max_tokens is too large", error.Message);
        Assert.Single(api.Bodies);
    }

    private static string? Ttl(JsonNode? block) => (string?)block!["cache_control"]?["ttl"];

    private static ChatOptions Options() => new() { Instructions = "instructions" };

    private static List<ChatMessage> History() =>
    [
        new(ChatRole.System, "be brief"),
        new(ChatRole.User, "look"),
        new(ChatRole.Assistant, [new TextReasoningContent("") { ProtectedData = "c2ln" }, Call("a")]),
        new(ChatRole.Tool, [new FunctionResultContent("a", "1")]),
        new(ChatRole.Assistant, [new TextContent("again"), Call("b")]),
        new(ChatRole.Tool, [new FunctionResultContent("b", "2")])
    ];

    private static FunctionCallContent Call(string id) => new(id, "look", new Dictionary<string, object?>());

    private static readonly string Stream = string.Concat(new (string Type, string Data)[]
    {
        ("message_start", """{"type":"message_start","message":{"id":"m","type":"message","role":"assistant","model":"claude","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}}"""),
        ("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}"""),
        ("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"c2ln"}}"""),
        ("content_block_stop", """{"type":"content_block_stop","index":0}"""),
        ("message_delta", """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":2}}"""),
        ("message_stop", """{"type":"message_stop"}""")
    }.Select(static evt => $"event: {evt.Type}\ndata: {evt.Data}\n\n"));

    /// <summary>The provider's client over a fake API that gives the first answer once and the last one from then on.</summary>
    private sealed class Api : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _answers;
        private readonly IChatClient _client;

        public Api(HttpStatusCode status, string body, HttpStatusCode? then = null, string? thenBody = null)
        {
            _answers = new([(status, body)]);
            if (then is { } next)
                _answers.Enqueue((next, thenBody!));
            _client = AnthropicProvider.CreateChatClient(new AnthropicClient(new ClientOptions
            {
                ApiKey = "test",
                HttpClient = new HttpClient(this),
                Handlers = [new AnthropicThinkingBindingHandler()],
                MaxRetries = 0
            }), "claude", 4096);
        }

        public List<JsonNode> Bodies { get; } = [];
        public List<string?> Betas { get; } = [];

        public async Task<List<ChatResponseUpdate>> SendAsync(List<ChatMessage> messages, ChatOptions options)
        {
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in _client.GetStreamingResponseAsync(messages, options))
                updates.Add(update);
            return updates;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!);
            Betas.Add(request.Headers.TryGetValues("anthropic-beta", out var betas) ? string.Join(",", betas) : null);
            var (status, body) = _answers.Count > 1 ? _answers.Dequeue() : _answers.Peek();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, status == HttpStatusCode.OK ? "text/event-stream" : "application/json")
            };
        }
    }
}
