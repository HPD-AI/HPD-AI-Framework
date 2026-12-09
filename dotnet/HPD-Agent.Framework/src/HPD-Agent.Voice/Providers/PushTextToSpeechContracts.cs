namespace HPD.Agent.Voice.Providers;

/// <summary>
/// Opens push-text speech-synthesis streams: text is pushed in as the agent
/// generates it and audio is read back as the provider produces it.
/// </summary>
/// <remarks>
/// Text-to-speech providers expose this through
/// <c>ITextToSpeechClient.GetService(typeof(IPushTextToSpeechStreamFactory))</c>.
/// </remarks>
public interface IPushTextToSpeechStreamFactory
{
    /// <summary>
    /// Opens one synthesis stream for a single response.
    /// </summary>
    /// <param name="request">The stream settings: identities, provider, model, voice and pacing.</param>
    /// <param name="cancellationToken">Cancels opening the stream.</param>
    /// <returns>The open stream. The caller disposes it.</returns>
    ValueTask<IPushTextToSpeechStream> OpenStreamAsync(
        PushTextToSpeechStreamRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One open push-text speech-synthesis stream.
/// </summary>
public interface IPushTextToSpeechStream : IAsyncDisposable
{
    /// <summary>
    /// Pushes the next piece of text to synthesize.
    /// </summary>
    /// <param name="input">The text and where it sits in the response's source text.</param>
    /// <param name="cancellationToken">Cancels the push.</param>
    ValueTask PushTextAsync(
        PushTextToSpeechInput input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Signals that no more text follows, so the provider can flush the remaining audio.
    /// </summary>
    /// <param name="cancellationToken">Cancels the signal.</param>
    ValueTask CompleteInputAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads synthesized audio as the provider produces it. The sequence ends after
    /// the input is complete and all audio has been delivered.
    /// </summary>
    /// <param name="cancellationToken">Stops reading.</param>
    /// <returns>The audio updates in playback order.</returns>
    IAsyncEnumerable<PushTextToSpeechAudioUpdate> ReadAudioAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Abandons the stream: pending text is dropped and no further audio is produced.
    /// </summary>
    /// <param name="cancellationToken">Cancels the cancellation request itself.</param>
    ValueTask CancelAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Settings for opening a push-text speech-synthesis stream.
/// </summary>
public sealed record PushTextToSpeechStreamRequest
{
    /// <summary>The audio session the speech belongs to.</summary>
    public required AudioSessionId SessionId { get; init; }

    /// <summary>The output flow the synthesized audio is played on.</summary>
    public required OutputFlowId OutputFlowId { get; init; }

    /// <summary>The response whose text is spoken.</summary>
    public required ResponseId ResponseId { get; init; }

    /// <summary>The key of the provider that synthesizes the speech.</summary>
    public required string ProviderKey { get; init; }

    /// <summary>The synthesis model, or <see langword="null"/> for the provider default.</summary>
    public string? ModelId { get; init; }

    /// <summary>The voice, or <see langword="null"/> for the provider default.</summary>
    public string? VoiceId { get; init; }

    /// <summary>The language of the text, or <see langword="null"/> to let the provider decide.</summary>
    public string? Language { get; init; }

    /// <summary>The provider-specific output format, or <see langword="null"/> for the provider default.</summary>
    public string? OutputFormat { get; init; }

    /// <summary>The requested audio media type, or <see langword="null"/> for the provider default.</summary>
    public string? ContentType { get; init; }

    /// <summary>The speaking-rate multiplier, or <see langword="null"/> for the provider default.</summary>
    public float? Speed { get; init; }

    /// <summary>How the provider aggregates pushed text before synthesizing it.</summary>
    public PushTextInputAggregationMode InputAggregationMode { get; init; } =
        PushTextInputAggregationMode.ProviderDefault;
}

/// <summary>
/// One piece of text pushed into a synthesis stream.
/// </summary>
public sealed record PushTextToSpeechInput
{
    /// <summary>The response the text belongs to.</summary>
    public required ResponseId ResponseId { get; init; }

    /// <summary>The text to synthesize.</summary>
    public required string Text { get; init; }

    /// <summary>The start offset of this text in the response's source text.</summary>
    public int SourceTextStart { get; init; }

    /// <summary>The length of this text in the response's source text.</summary>
    public int SourceTextLength { get; init; }

    /// <summary>Whether this is the last piece of text for the response.</summary>
    public bool IsFinalInput { get; init; }
}

/// <summary>
/// One chunk of synthesized audio read from a synthesis stream.
/// </summary>
public sealed record PushTextToSpeechAudioUpdate
{
    /// <summary>The encoded audio bytes.</summary>
    public required ReadOnlyMemory<byte> AudioData { get; init; }

    /// <summary>The media type of <see cref="AudioData"/>, when the provider reports it.</summary>
    public string? MediaType { get; init; }

    /// <summary>The model that produced the audio, when the provider reports it.</summary>
    public string? ModelId { get; init; }
}

/// <summary>How a push-text speech provider groups pushed text before it synthesizes it.</summary>
public enum PushTextInputAggregationMode
{
    /// <summary>The provider's own setting.</summary>
    ProviderDefault = 0,

    /// <summary>Each pushed piece as it arrives.</summary>
    RawDelta = 1,

    /// <summary>Whole sentences.</summary>
    Sentence = 2,

    /// <summary>Token by token.</summary>
    Token = 3,

    /// <summary>Only when the caller flushes.</summary>
    ManualFlush = 4
}
