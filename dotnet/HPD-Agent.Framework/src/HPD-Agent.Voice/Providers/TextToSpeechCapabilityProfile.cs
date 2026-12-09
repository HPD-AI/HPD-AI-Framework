namespace HPD.Agent.Voice.Providers;

/// <summary>
/// What a text-to-speech client can do.
/// </summary>
/// <remarks>
/// Text-to-speech providers expose this through
/// <c>ITextToSpeechClient.GetService(typeof(TextToSpeechCapabilityProfile))</c>.
/// A client that does not expose one is treated as the defaults below.
/// </remarks>
public sealed record TextToSpeechCapabilityProfile
{
    /// <summary>Whether the client synthesizes a completed piece of text in one call.</summary>
    public bool SupportsCompletedTextSynthesis { get; init; } = true;

    /// <summary>Whether the client streams audio for a completed piece of text.</summary>
    public bool SupportsCompletedTextAudioStreaming { get; init; }

    /// <summary>
    /// Whether the client accepts text pushed in as it is generated, through an
    /// <see cref="IPushTextToSpeechStreamFactory"/>.
    /// </summary>
    public bool SupportsPushTextAudioStreaming { get; init; }

    /// <summary>Whether the client returns text-to-audio alignment.</summary>
    public bool SupportsAlignment { get; init; }

    /// <summary>Whether synthesis can be cancelled before any audio is produced.</summary>
    public bool SupportsCancellationBeforeAudio { get; init; } = true;

    /// <summary>Whether synthesis can be cancelled after audio has started.</summary>
    public bool SupportsCancellationAfterAudio { get; init; }

    /// <summary>The output formats the client prefers for streaming, most preferred first.</summary>
    public IReadOnlyList<string> PreferredStreamingFormats { get; init; } = [];
}
