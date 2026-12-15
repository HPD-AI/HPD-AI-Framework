using FluentAssertions;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers.Anthropic;
using HPD.Agent.Providers.GoogleAI;
using HPD.Agent.Providers.OpenAI;
using HPD.Agent.Providers.OpenAICompatible;
using Xunit;

namespace HPD.Agent.Tests.Providers;

/// <summary>
/// A context-window error carries the limit the provider states, never the size of the rejected request.
/// </summary>
public class StatedInputLimitTests
{
    [Theory]
    [InlineData("This model's maximum context length is 128000 tokens. However, your messages resulted in 150000 tokens. Please reduce the length of the messages.", 128_000)]
    [InlineData("maximum context length is 8,192 tokens, however you requested 9000 tokens (8500 in the messages, 500 in the completion)", 8_192)]
    [InlineData("prompt is too long: 210000 tokens > 200000 maximum", 200_000)]
    [InlineData("input token count (1500000) exceeds the maximum number of tokens allowed (1048576)", 1_048_576)]
    [InlineData("The input token count (1500000) exceeds the maximum number of tokens allowed (1048576).", 1_048_576)]
    public void Parser_TakesTheLimit_NotTheRequestSize(string message, long expected) =>
        StatedLimitParser.TryParseInputLimit(message).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("context length exceeded")]
    [InlineData("maximum context length is unknown")]
    [InlineData("your messages resulted in 150000 tokens")]
    [InlineData("maximum context length is 0 tokens")]
    [InlineData("maximum context length is 99999999999999999999999 tokens")]
    public void Parser_ReturnsNull_WhenNoLimitIsStated(string? message) =>
        StatedLimitParser.TryParseInputLimit(message).Should().BeNull();

    private static HttpRequestException Bad(string message) =>
        new(message, null, System.Net.HttpStatusCode.BadRequest);

    [Fact]
    public void OpenAICompatible_ReadsTheLimit_OnlyForContextWindowErrors()
    {
        var handler = new OpenAICompatibleErrorHandler("groq");

        var overflow = handler.ParseError(Bad("Status: 400 maximum context length is 131072 tokens. However, you requested 140000 tokens"))!;
        var noLimit = handler.ParseError(Bad("Status: 400 context length exceeded"))!;
        var other = handler.ParseError(new HttpRequestException(
            "maximum context length is 131072 tokens", null, System.Net.HttpStatusCode.InternalServerError))!;

        overflow.Category.Should().Be(ErrorCategory.ContextWindow);
        overflow.StatedInputLimit.Should().Be(131_072);
        noLimit.Category.Should().Be(ErrorCategory.ContextWindow);
        noLimit.StatedInputLimit.Should().BeNull();
        other.Category.Should().NotBe(ErrorCategory.ContextWindow);
        other.StatedInputLimit.Should().BeNull();
    }

    [Fact]
    public void OpenAI_ReadsTheLimit_FromAnAzureRequestFailure()
    {
        var handler = new OpenAIErrorHandler();
        var exception = new Azure.RequestFailedException(400, 
            "Service request failed.\nStatus: 400 (Bad Request)\n\"code\": \"context_length_exceeded\" " +
            "This model's maximum context length is 128000 tokens. However, your messages resulted in 150000 tokens.");

        var details = handler.ParseError(exception)!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(128_000);
    }

    [Fact]
    public void OpenAI_WithoutAStatedLimit_ReturnsNull()
    {
        var exception = new Azure.RequestFailedException(400, 
            "Service request failed.\nStatus: 400 (Bad Request)\n\"code\": \"context_length_exceeded\"");

        var details = new OpenAIErrorHandler().ParseError(exception)!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().BeNull();
    }

    [Fact]
    public void Anthropic_ReadsTheLimit_FromAPromptTooLongMessage()
    {
        var exception = new Anthropic.Exceptions.Anthropic4xxException(
            Bad("bad request"))
        {
            StatusCode = System.Net.HttpStatusCode.BadRequest,
            ResponseBody = "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"prompt is too long: 210000 tokens > 200000 maximum\"}}"
        };

        var details = new AnthropicErrorHandler().ParseError(exception);

        details.Should().NotBeNull();
        details!.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(200_000);
    }

    [Fact]
    public void Gemini_ReadsTheLimit_FromAnInputTokenCountMessage()
    {
        var googleHandler = new GoogleAIErrorHandler();

        var details = googleHandler.ParseError(Bad("The input token count (1500000) exceeds the maximum number of tokens allowed (1048576)."))!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(1_048_576);
    }
}
