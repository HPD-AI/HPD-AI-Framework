using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Core;
using HPD.Agent.Providers.Anthropic;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>What a provider gets back of the model's own thinking (066).</summary>
public sealed class ReasoningHistoryChatClientTests
{
    [Theory]
    [InlineData(true, new[] { "signed" })]
    [InlineData(false, new string[0])]
    public async Task OnlyThinkingTheProviderCanTakeBackIsSent_AndTheHistoryDoesNotChange(bool keepSigned, string[] sent)
    {
        var history = History();
        var inner = new Recorder();

        await new ReasoningHistoryChatClient(inner, keepSigned).GetResponseAsync(history);

        Assert.Equal(sent, inner.Messages!.SelectMany(static m => m.Contents).OfType<TextReasoningContent>().Select(static t => t.Text));
        Assert.Equal(2, inner.Messages!.SelectMany(static m => m.Contents).OfType<FunctionCallContent>().Count());
        Assert.Equal(2, history.SelectMany(static m => m.Contents).OfType<TextReasoningContent>().Count());
    }

    [Fact]
    public async Task Anthropic_GetsSignedThinkingBeforeItsCall_AndNoneItDidNotSign()
    {
        using var capture = new Capture();
        using var http = new HttpClient(capture);
        using var sdk = new AnthropicClient(new ClientOptions { ApiKey = "test", HttpClient = http });
        using var client = AnthropicProvider.CreateChatClient(sdk, "fixture", 4096);

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(History()));

        var assistants = JsonNode.Parse(capture.Body!)!["messages"]!.AsArray().Where(static m => (string?)m!["role"] == "assistant").ToList();
        Assert.Equal(["thinking", "tool_use"], assistants[0]!["content"]!.AsArray().Select(static c => (string?)c!["type"]));
        Assert.Equal("c2ln", (string?)assistants[0]!["content"]![0]!["signature"]);
        Assert.Equal(["tool_use"], assistants[1]!["content"]!.AsArray().Select(static c => (string?)c!["type"]));
    }

    private static List<ChatMessage> History() =>
    [
        new(ChatRole.User, "look"),
        new(ChatRole.Assistant, [new TextReasoningContent("signed") { ProtectedData = "c2ln" }, new FunctionCallContent("a", "look", new Dictionary<string, object?>())]),
        new(ChatRole.Tool, [new FunctionResultContent("a", "1")]),
        new(ChatRole.Assistant, [new TextReasoningContent("unsigned"), new FunctionCallContent("b", "look", new Dictionary<string, object?>())]),
        new(ChatRole.Tool, [new FunctionResultContent("b", "2")])
    ];

    private sealed class Recorder : IChatClient
    {
        public List<ChatMessage>? Messages { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Messages = messages.ToList();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }
}
