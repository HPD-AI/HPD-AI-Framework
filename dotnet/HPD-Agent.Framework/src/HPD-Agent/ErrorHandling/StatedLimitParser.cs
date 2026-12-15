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
                ?? Read(MaximumContextLength(), message);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static long? Read(Regex regex, string message)
    {
        var match = regex.Match(message);
        if (!match.Success)
            return null;
        var digits = match.Groups[1].Value.Replace(",", "", StringComparison.Ordinal);
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : null;
    }
}
