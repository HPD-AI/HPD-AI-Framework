using HPD.Agent.ErrorHandling;
using HPD.Agent.Voice.Pipeline.Outbound;

namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// The <see cref="ProviderErrorInfo"/> a speech failure reports: the provider's own error as its error handler classifies
/// it (code, message, category, status, request id), or a framework code for failures that are not the provider's.
/// </summary>
internal static class SpeechFailures
{
    /// <summary>Synthesis failed for a reason the framework cannot name more precisely.</summary>
    public const string SynthesisFailed = "tts.synthesis_failed";

    /// <summary>The text-to-speech output is in a format a call cannot play.</summary>
    public const string FormatUnplayable = "tts.format_unplayable";

    /// <summary>Playing synthesized audio on the call failed.</summary>
    public const string PlaybackFailed = "speech.playback_failed";

    /// <summary>
    /// Describes <paramref name="exception"/>: a format the call cannot play by its own code; anything else through
    /// <paramref name="handler"/> (the provider's, when the client offers one), else the generic HTTP classification.
    /// </summary>
    public static ProviderErrorInfo Describe(Exception exception, IProviderErrorHandler? handler, string fallbackCode)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is SpeechAudioFormatException format)
            return Framework(FormatUnplayable, format.Message);
        return ProviderErrorInfo.FromException(exception, fallbackCode, handler);
    }

    /// <summary>A failure of the framework's own, not the provider's: never retryable without a change.</summary>
    public static ProviderErrorInfo Framework(string code, string message, ErrorCategory category = ErrorCategory.ClientError) =>
        new() { Code = code, Message = message, Category = category };
}
