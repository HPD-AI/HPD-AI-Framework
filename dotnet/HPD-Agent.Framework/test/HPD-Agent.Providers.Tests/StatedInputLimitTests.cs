using FluentAssertions;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers.Anthropic;
using HPD.Agent.Providers.AzureAI;
using HPD.Agent.Providers.Bedrock;
using HPD.Agent.Providers.GoogleAI;
using HPD.Agent.Providers.HuggingFace;
using HPD.Agent.Providers.Mistral;
using HPD.Agent.Providers.OpenAI;
using HPD.Agent.Providers.OpenAICompatible;
using HPD.Agent.Providers.OpenRouter;
using HPD.Agent.Providers.Together;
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

    // Each message below is real provider output; the source is named beside it.
    [Theory]
    // Mistral (Google Cloud community thread, Mistral Large 2407, code 3051)
    [InlineData("Prompt contains 65673 tokens, too large for model with 32768 maximum context length", 32_768)]
    // Together AI (DeepLearning.AI community thread, HTTP 422), Text Generation Inference wording
    [InlineData("Input validation error: `inputs` tokens + `max_new_tokens` must be <= 8193. Given: 6376 `inputs` tokens and 2048 `max_new_tokens`", 8_193)]
    // Together AI (Portkey error library, together-ai)
    [InlineData("Input validation error: The sum of 'inputs' tokens and 'max_new_tokens' must not exceed 4097.", 4_097)]
    // Hugging Face Text Generation Inference (router/src/validation.rs): the bound is exclusive
    [InlineData("Input validation error: `inputs` must have less than 1024 tokens. Given: 1699", 1_023)]
    // LM Studio (bug tracker issue 546, quoted by aiqnahub.com)
    [InlineData("Trying to keep the first 111490 tokens when context overflows. However, the model is loaded with context length of only 32768 tokens, which is not enough. Try to load the model with a larger context length, or provide a shorter input.", 32_768)]
    // DeepSeek (n8n community thread) and Azure AI serverless Llama (Microsoft Q&A): the OpenAI wording
    [InlineData("This model's maximum context length is 65536 tokens. However, you requested 73149 tokens (73149 in the messages, 0 in the completion).", 65_536)]
    [InlineData("This model's maximum context length is 8192 tokens. However, you requested 113137 tokens (111089 in the messages, 2048 in the completion).", 8_192)]
    public void Parser_TakesTheLimit_FromMoreProviders(string message, long expected) =>
        StatedLimitParser.TryParseInputLimit(message).Should().Be(expected);

    [Theory]
    // TGI "max_new_tokens must be <= N" bounds the output, not the context
    [InlineData("Input validation error: `max_new_tokens` must be <= 4096. Given: 5000")]
    // Cohere states no limit (docs.cohere.com/errors-reference)
    [InlineData("too many tokens: size limit exceeded by 11326 tokens")]
    // Bedrock states no limit
    [InlineData("Input is too long for requested model.")]
    [InlineData("`inputs` must have less than 1 tokens. Given: 5")]
    public void Parser_ReturnsNull_ForMessagesThatStateNoContextLimit(string message) =>
        StatedLimitParser.TryParseInputLimit(message).Should().BeNull();

    [Theory]
    [InlineData("Prompt contains 65673 tokens, too large for model with 32768 maximum context length")]
    [InlineData("Input validation error: `inputs` tokens + `max_new_tokens` must be <= 8193. Given: 6376 `inputs` tokens and 2048 `max_new_tokens`")]
    [InlineData("Input validation error: The sum of 'inputs' tokens and 'max_new_tokens' must not exceed 4097.")]
    [InlineData("Input validation error: `inputs` must have less than 1024 tokens. Given: 1699")]
    [InlineData("Input is too long for requested model.")]
    [InlineData("too many tokens: size limit exceeded by 11326 tokens")]
    [InlineData("prompt is too long: 210000 tokens > 200000 maximum")]
    public void Detector_RecognisesTheRealOverflowWordings(string message) =>
        ContextOverflowDetector.IsContextOverflow(message).Should().BeTrue();

    [Theory]
    [InlineData("Input validation error: `max_new_tokens` must be <= 4096. Given: 5000")]
    [InlineData("Invalid API key")]
    [InlineData(null)]
    public void Detector_IgnoresOtherErrors(string? message) =>
        ContextOverflowDetector.IsContextOverflow(message).Should().BeFalse();

    [Fact]
    public void Mistral_ClassifiesAnOverflow_AndReadsTheLimit()
    {
        var details = new MistralErrorHandler().ParseError(
            Bad("{\"object\":\"error\",\"message\":\"Prompt contains 65673 tokens, too large for model with 32768 maximum context length\",\"type\":\"invalid_request_error\",\"param\":null,\"code\":\"3051\"}"))!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(32_768);
    }

    [Fact]
    public void Mistral_KeepsOtherBadRequests_AsClientErrors()
    {
        var details = new MistralErrorHandler().ParseError(Bad("{\"message\":\"Invalid model: nope\",\"type\":\"invalid_model\"}"))!;

        details.Category.Should().NotBe(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().BeNull();
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.UnprocessableEntity, "Input validation error: `inputs` tokens + `max_new_tokens` must be <= 8193. Given: 6376 `inputs` tokens and 2048 `max_new_tokens`", 8_193)]
    [InlineData(System.Net.HttpStatusCode.BadRequest, "Input validation error: The sum of 'inputs' tokens and 'max_new_tokens' must not exceed 4097.", 4_097)]
    public void Together_ClassifiesTgiValidationErrors_AsContextWindow(System.Net.HttpStatusCode status, string message, long expected)
    {
        var details = new TogetherErrorHandler().ParseError(new HttpRequestException(message, null, status))!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(expected);
    }

    [Fact]
    public void HuggingFace_ClassifiesAnInputTooLong_AsContextWindow()
    {
        var details = new HuggingFaceErrorHandler().ParseError(
            Bad("Input validation error: `inputs` must have less than 1024 tokens. Given: 1699"))!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(1_023);
    }

    [Fact]
    public void LmStudio_ReadsTheLoadedContextLength_ThroughTheSharedHandler()
    {
        var details = new OpenAICompatibleErrorHandler("lmstudio").ParseError(Bad(
            "Trying to keep the first 111490 tokens when context overflows. However, the model is loaded with context length of only 32768 tokens, which is not enough."))!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(32_768);
    }

    [Fact]
    public void AzureAI_ClassifiesTheOpenAIWording_AsContextWindow()
    {
        var exception = new Azure.RequestFailedException(400,
            "This model's maximum context length is 8192 tokens. However, you requested 113137 tokens (111089 in the messages, 2048 in the completion).");

        var details = new AzureAIErrorHandler().ParseError(exception)!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
    }

    [Fact]
    public void Bedrock_ClassifiesInputIsTooLong_AsContextWindow()
    {
        var exception = new Amazon.Runtime.AmazonServiceException("Input is too long for requested model.")
        {
            StatusCode = System.Net.HttpStatusCode.BadRequest,
            ErrorCode = "ValidationException"
        };

        var details = new BedrockErrorHandler().ParseError(exception)!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().BeNull();
    }

    [Fact]
    public void OpenRouter_ClassifiesAnOverflow_AndReadsTheLimit()
    {
        var details = new OpenRouterErrorHandler().ParseError(Bad(
            "{\"error\":{\"code\":400,\"message\":\"This model's maximum context length is 65536 tokens. However, you requested 73149 tokens (73149 in the messages, 0 in the completion).\"}}"))!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
        details.StatedInputLimit.Should().Be(65_536);
    }

    [Fact]
    public void GenericHandler_ClassifiesAnOverflow_ForProvidersWithoutAHandler()
    {
        var details = new GenericErrorHandler().ParseError(
            Bad("This model's maximum context length is 65536 tokens. However, you requested 73149 tokens."))!;

        details.Category.Should().Be(ErrorCategory.ContextWindow);
    }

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
