using System.ClientModel;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.Providers.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;
using Xunit;

namespace HPD.Agent.Providers.Tests;

public sealed class OpenAIRequestTokenCounterTests
{
    private static readonly IChatRequestTokenCounter Counter = OpenAIRequestTokenCounter.Instance;

    private static Task<RequestTokenCount?> Count(string model, params ChatMessage[] messages) =>
        Counter.CountAsync(new ChatRequestSnapshot(model, "openai", messages)).AsTask();

    // Framing for one user message: 3 (message) + tokens("user") + text + 3 (reply priming).
    [Theory]
    [InlineData("gpt-4o", "hello world", 2)]
    [InlineData("gpt-4", "tiktoken is great!", 6)] // the OpenAI cookbook's own example for cl100k_base
    [InlineData("gpt-3.5-turbo", "hello world", 2)]
    public async Task Text_is_tokenized_with_the_models_encoding(string model, string text, int textTokens)
    {
        var count = await Count(model, new ChatMessage(ChatRole.User, text));
        // "user" is one token in both encodings.
        count!.Tokens.Should().Be(3 + 1 + textTokens + 3);
    }

    [Theory]
    [InlineData("gpt-4o-mini")]
    [InlineData("gpt-4.1")]
    [InlineData("gpt-5.2")]
    [InlineData("o3")]
    [InlineData("o4-mini")]
    [InlineData("gpt-4-turbo")]
    [InlineData("gpt-3.5-turbo")]
    public async Task Known_models_are_counted(string model) =>
        (await Count(model, new ChatMessage(ChatRole.User, "hi"))).Should().NotBeNull();

    [Theory]
    [InlineData("llama-3")]
    [InlineData("claude-opus")]
    [InlineData("")]
    [InlineData("omni-moderation-latest")]
    public async Task Unknown_models_return_null(string model) =>
        (await Count(model, new ChatMessage(ChatRole.User, "hi"))).Should().BeNull();

    [Fact]
    public async Task Image_content_returns_null()
    {
        var message = new ChatMessage(ChatRole.User, [new TextContent("look"), new DataContent(new byte[] { 1, 2, 3 }, "image/png")]);
        (await Count("gpt-4o", message)).Should().BeNull();
    }

    [Fact]
    public async Task Instructions_tool_calls_results_and_tool_schemas_add_tokens()
    {
        var baseline = (await Count("gpt-4o", new ChatMessage(ChatRole.User, "hi")))!.Tokens;
        var messages = new[]
        {
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "get_weather", new Dictionary<string, object?> { ["city"] = "Paris" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "sunny")]),
        };
        var tool = AIFunctionFactory.Create((string city) => city, "get_weather", "Gets the weather");
        var full = await Counter.CountAsync(new ChatRequestSnapshot("gpt-4o", "openai", messages, "Be brief.", [tool]));
        full!.Tokens.Should().BeGreaterThan(baseline + 20);
    }

    [Fact]
    public async Task Result_is_deterministic_and_thread_safe()
    {
        var message = new ChatMessage(ChatRole.User, "The quick brown fox jumps over the lazy dog.");
        var counts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => Count("gpt-4o", message))));
        counts.Select(c => c!.Tokens).Distinct().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(OpenAIChatApi.ChatCompletions)]
    [InlineData(OpenAIChatApi.Responses)]
    public void Counter_is_reachable_through_the_built_client(OpenAIChatApi api)
    {
        var sdk = new OpenAIClient(new ApiKeyCredential("test"));
        using var client = OpenAIStreamingUsage.CreateChatClient(sdk, "gpt-4o", api, "openai");
        var counter = client.GetRequestTokenCounter();
        counter.Should().NotBeNull();
        counter!.CounterId.Should().Be("openai-tiktoken/v1");
        // Survives a further delegating wrapper.
        using var wrapped = new ChatClientBuilder(client).Use(inner => new PassThrough(inner)).Build();
        wrapped.GetRequestTokenCounter().Should().BeSameAs(counter);
    }

    private sealed class PassThrough(IChatClient inner) : DelegatingChatClient(inner);
}
