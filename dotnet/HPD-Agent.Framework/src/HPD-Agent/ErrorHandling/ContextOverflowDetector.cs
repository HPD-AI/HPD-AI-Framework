using System.Text.RegularExpressions;

namespace HPD.Agent.ErrorHandling;

/// <summary>
/// Recognises the wording providers use when a request does not fit the model's context window. Shared by the
/// provider error handlers so a context overflow is classified as <see cref="ErrorCategory.ContextWindow"/>
/// instead of a generic client error.
/// </summary>
public static partial class ContextOverflowDetector
{
    private const int RegexTimeoutMs = 250;

    // Text Generation Inference (Together, Hugging Face) validation errors, which never say "context".
    [GeneratedRegex(@"`?inputs`?\s+tokens\s*\+\s*`?max_new_tokens`?\s+must\s+be\s*<=|sum\s+of\s+'?inputs'?\s+tokens\s+and\s+'?max_new_tokens'?\s+must\s+not\s+exceed|`?inputs`?\s+must\s+have\s+less\s+than\s+\d+\s+tokens", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TextGenerationInference();

    /// <summary>
    /// Returns true when the message reads as a context-window overflow.
    /// </summary>
    /// <param name="message">The provider's error message or response body.</param>
    public static bool IsContextOverflow(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        // "maximum context length", "context length exceeded", "context the overflows ... context length", "context window too long"
        if (message.Contains("context", StringComparison.OrdinalIgnoreCase) &&
            (message.Contains("length", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("too long", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Bedrock: "Input is too long for requested model."; Anthropic and Claude on Bedrock: "prompt is too long: N tokens > M maximum".
        if (message.Contains("input is too long for requested model", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase))
            return true;

        // Cohere: "too many tokens: size limit exceeded by 11326 tokens" (400; states no limit)
        if (message.Contains("too many tokens: size limit exceeded", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            return TextGenerationInference().IsMatch(message);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
