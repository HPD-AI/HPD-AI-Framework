using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using GenerativeAI;
using GenerativeAI.Microsoft;
using HPD.Agent.Providers.GoogleAI;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// Gemini's CONTINUATION finish reason reaches HPD as a Microsoft.Extensions.AI continuation token, a token HPD passes
/// back is sent as <c>continuationToken</c>, and the SDK never resumes on its own. Replayed HTTP only.
/// </summary>
public sealed class GoogleContinuationTests
{
    private const string Model = "gemini-2.5-flash";

    /// <summary>A stream the server stopped at the per-request token limit.</summary>
    private const string PausedStream = """
        [{"candidates":[{"content":{"role":"model","parts":[{"text":"Hel"}]},"index":0}],
          "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":2,"totalTokenCount":14},"responseId":"r1"},
         {"candidates":[{"content":{"role":"model","parts":[{"text":"lo"}]},"finishReason":"CONTINUATION",
                         "continuationToken":"tok-1","index":0}],
          "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":3,"totalTokenCount":15},"responseId":"r1"}]
        """;

    private const string FinishedStream = """
        [{"candidates":[{"content":{"role":"model","parts":[{"text":" world"}]},"finishReason":"STOP","index":0}],
          "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":4,"totalTokenCount":16},"responseId":"r2"}]
        """;

    [Fact]
    public async Task A_paused_stream_is_one_request_whose_last_update_carries_the_token()
    {
        var handler = new SequenceHandler(PausedStream, FinishedStream);
        using var client = CreateClient(handler);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(update);

        handler.Bodies.Should().ContainSingle("the SDK's automatic continuation is off");
        Decode(updates[^1].ContinuationToken).Should().Be("tok-1");
        updates[0].ContinuationToken.Should().BeNull();
    }

    [Fact]
    public async Task A_finished_stream_carries_no_token()
    {
        var handler = new SequenceHandler(FinishedStream);
        using var client = CreateClient(handler);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(update);

        updates.Should().OnlyContain(static update => update.ContinuationToken == null);
    }

    [Fact]
    public async Task A_resumed_stream_sends_the_token_with_the_identical_prompt()
    {
        var handler = new SequenceHandler(PausedStream, FinishedStream);
        using var client = CreateClient(handler);
        ChatMessage[] prompt = [new(ChatRole.System, "be brief"), new(ChatRole.User, "hi")];

        ResponseContinuationToken? token = null;
        await foreach (var update in client.GetStreamingResponseAsync(prompt))
            token = update.ContinuationToken ?? token;
        await foreach (var _ in client.GetStreamingResponseAsync(prompt, new ChatOptions { ContinuationToken = token }))
        {
        }

        handler.Bodies.Should().HaveCount(2);
        var first = JsonNode.Parse(handler.Bodies[0])!.AsObject();
        var second = JsonNode.Parse(handler.Bodies[1])!.AsObject();
        first.ContainsKey("continuationToken").Should().BeFalse();
        second["continuationToken"]!.GetValue<string>().Should().Be("tok-1");
        JsonNode.DeepEquals(first["contents"], second["contents"]).Should().BeTrue();
        JsonNode.DeepEquals(first["systemInstruction"], second["systemInstruction"]).Should().BeTrue();
    }

    [Fact]
    public async Task A_non_streaming_call_is_resumed_and_its_usage_summed()
    {
        var handler = new SequenceHandler(
            """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"Hel"}]},"finishReason":"CONTINUATION",
                            "continuationToken":"tok-1","index":0}],
             "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":3,"totalTokenCount":15},"responseId":"r1"}
            """,
            """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"lo"}]},"finishReason":"STOP","index":0}],
             "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":4,"totalTokenCount":16},"responseId":"r2"}
            """);
        using var client = CreateClient(handler);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        handler.Bodies.Should().HaveCount(2);
        JsonNode.Parse(handler.Bodies[1])!["continuationToken"]!.GetValue<string>().Should().Be("tok-1");
        string.Concat(response.Messages.Select(static m => m.Text)).Should().Be("Hello");
        response.ContinuationToken.Should().BeNull();
        response.Usage!.InputTokenCount.Should().Be(24, "each hop is a request that resends the prompt");
        response.Usage.OutputTokenCount.Should().Be(7);
    }

    private static string? Decode(ResponseContinuationToken? token) =>
        token is null ? null : Encoding.UTF8.GetString(token.ToBytes().Span);

    /// <summary>The provider's stack, with the SDK model's HttpClient replaced by a replaying one.</summary>
    private static IChatClient CreateClient(HttpMessageHandler handler)
    {
        var client = GoogleAIProvider.CreateChatClient("fixture-key", "v1beta", validateAccessToken: false, Model);
        var sdk = client.GetService<GenerativeAIChatClient>()!;
        var replay = new GenerativeModel(sdk.model.Platform, Model, httpClient: new HttpClient(handler))
        {
            FunctionCallingBehaviour = sdk.model.FunctionCallingBehaviour,
            EnableAutomaticContinuation = sdk.model.EnableAutomaticContinuation
        };
        typeof(GenerativeAIChatClient)
            .GetField("<model>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sdk, replay);
        return client;
    }

    /// <summary>Answers each request with the next body and keeps the request bodies.</summary>
    private sealed class SequenceHandler(params string[] responses) : HttpMessageHandler
    {
        private int _next;

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            if (_next >= responses.Length)
                throw new InvalidOperationException("No more replayed responses.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responses[_next++], Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
