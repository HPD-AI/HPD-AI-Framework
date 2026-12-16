using System.Globalization;
using System.Text.RegularExpressions;

namespace HPD.Agent.ErrorHandling;

/// <summary>
/// Reads the model's input limit out of a provider's context-window error message. It takes the limit the provider
/// states, never the size of the rejected request, and returns null when the message does not state one clearly.
/// </summary>
public static partial class StatedLimitParser
{
    private const int RegexTimeoutMs = 250;

    // OpenAI, Azure, Groq, vLLM and most OpenAI-compatible servers:
    // "This model's maximum context length is 128000 tokens. However, your messages resulted in 150000 tokens"
    [GeneratedRegex(@"maximum\s+context\s+length\s+(?:is|of)\s+(\d[\d,]*)\s+tokens?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MaximumContextLength();

    // Anthropic: "prompt is too long: 210000 tokens > 200000 maximum"
    [GeneratedRegex(@"prompt\s+is\s+too\s+long:\s*\d[\d,]*\s+tokens?\s*>\s*(\d[\d,]*)\s+maximum", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AnthropicPromptTooLong();

    // Gemini: "input token count (N) exceeds the maximum number of tokens allowed (M)"
    [GeneratedRegex(@"exceeds\s+the\s+maximum\s+number\s+of\s+tokens\s+allowed\s*\(\s*(\d[\d,]*)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex GeminiTokensAllowed();

    // Mistral: "Prompt contains 65673 tokens, too large for model with 32768 maximum context length" (code 3051)
    [GeneratedRegex(@"too\s+large\s+for\s+model\s+with\s+(\d[\d,]*)\s+maximum\s+context\s+length", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MistralTooLarge();

    // Text Generation Inference servers (Together, Hugging Face), total form:
    // "Input validation error: `inputs` tokens + `max_new_tokens` must be <= 8193. Given: 6376 `inputs` tokens and 2048 `max_new_tokens`"
    [GeneratedRegex(@"`?inputs`?\s+tokens\s*\+\s*`?max_new_tokens`?\s+must\s+be\s*<=\s*(\d[\d,]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TgiTotalTokens();

    // Together: "Input validation error: The sum of 'inputs' tokens and 'max_new_tokens' must not exceed 4097."
    [GeneratedRegex(@"sum\s+of\s+'?inputs'?\s+tokens\s+and\s+'?max_new_tokens'?\s+must\s+not\s+exceed\s+(\d[\d,]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TogetherSumMustNotExceed();

    // Text Generation Inference, input form (exclusive bound): "`inputs` must have less than 1024 tokens. Given: 1699"
    [GeneratedRegex(@"`?inputs`?\s+must\s+have\s+less\s+than\s+(\d[\d,]*)\s+tokens", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TgiInputsLessThan();

    // LM Studio: "Trying to keep the first 111490 tokens when context overflows. However, the model is loaded with context length of only 32768 tokens, which is not enough."
    [GeneratedRegex(@"loaded\s+with\s+context\s+length\s+of\s+only\s+(\d[\d,]*)\s+tokens", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex LmStudioContextOnly();

    /// <summary>
    /// Gets the input limit in tokens that the message states, or null when it states none.
    /// </summary>
    /// <param name="message">The provider's error message.</param>
    public static long? TryParseInputLimit(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;
        try
        {
            return Read(AnthropicPromptTooLong(), message)
                ?? Read(GeminiTokensAllowed(), message)
                ?? Read(MistralTooLarge(), message)
                ?? Read(TgiTotalTokens(), message)
                ?? Read(TogetherSumMustNotExceed(), message)
                ?? Read(TgiInputsLessThan(), message, -1)
                ?? Read(LmStudioContextOnly(), message)
                ?? Read(MaximumContextLength(), message);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static long? Read(Regex regex, string message, long adjust = 0)
    {
        var match = regex.Match(message);
        if (!match.Success)
            return null;
        var digits = match.Groups[1].Value.Replace(",", "", StringComparison.Ordinal);
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value + adjust > 0
            ? value + adjust
            : null;
    }
}
