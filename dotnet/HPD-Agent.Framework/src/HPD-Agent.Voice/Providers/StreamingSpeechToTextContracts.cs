namespace HPD.Agent.Voice.Providers;

/// <summary>
/// Owns one retained provider-native streaming speech-to-text session: audio is
/// written in, transcript observations are read out.
/// </summary>
/// <remarks>
/// Call <see cref="ConnectAsync"/> once, then write audio and read observations
/// concurrently. <see cref="StopAsync"/> ends the session.
/// </remarks>
public interface IStreamingSpeechToTextParticipant : IAsyncDisposable
{
    /// <summary>The participant's lifecycle state.</summary>
    StreamingSpeechToTextParticipantState State { get; }

    /// <summary>
    /// The provider session epoch: incremented each time the participant connects,
    /// so observations from an earlier session can be told apart.
    /// </summary>
    ulong ProviderSessionEpoch { get; }

    /// <summary>
    /// Opens the provider session.
    /// </summary>
    /// <param name="request">The model, audio format and transcription settings.</param>
    /// <param name="cancellationToken">Cancels connecting.</param>
    /// <returns>The provider's confirmation of the session and its effective audio format.</returns>
    ValueTask<StreamingSpeechToTextReady> ConnectAsync(
        StreamingSpeechToTextConnectRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends the next chunk of audio to the provider.
    /// </summary>
    /// <param name="chunk">The audio chunk, in the connected audio format.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    ValueTask WriteAudioAsync(
        StreamingSpeechToTextAudioChunk chunk,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the provider to commit the audio buffered so far into a transcript
    /// (used with <see cref="StreamingSpeechToTextCommitStrategy.Manual"/>).
    /// </summary>
    /// <remarks>
    /// The final transcript of the commit names it in <see cref="StreamingSpeechToTextObservation.CommitOperationId"/>.
    /// An empty commit is not an error: with no audio written since the previous commit nothing is sent and the
    /// dispatch says <see cref="StreamingSpeechToTextCommitDispatchOutcome.Empty"/>; a commit the provider finds empty
    /// is answered by a final transcript with empty text that names it.
    /// </remarks>
    /// <param name="request">The commit operation.</param>
    /// <param name="cancellationToken">Cancels the dispatch.</param>
    /// <returns>Confirmation that the commit was dispatched; its outcome arrives as observations.</returns>
    /// <exception cref="InvalidOperationException">The session connected with provider turn detection.</exception>
    ValueTask<StreamingSpeechToTextCommitDispatch> CommitAsync(
        StreamingSpeechToTextCommitRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads normalized transcript observations as the provider produces them.
    /// Only one reader is allowed.
    /// </summary>
    /// <param name="cancellationToken">Stops reading.</param>
    /// <returns>The observations in provider order.</returns>
    IAsyncEnumerable<StreamingSpeechToTextObservation> ReadObservationsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes transcription settings on the live session.
    /// </summary>
    /// <param name="request">The settings to apply.</param>
    /// <param name="cancellationToken">Cancels the update.</param>
    /// <returns>Whether the settings were applied, unchanged, rejected, or need a reconnect.</returns>
    ValueTask<StreamingSpeechToTextUpdateDisposition> UpdateAsync(
        StreamingSpeechToTextUpdateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes the provider session.
    /// </summary>
    /// <param name="cancellationToken">Cancels a graceful stop.</param>
    ValueTask StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Creates streaming speech-to-text participants for one configured provider and model.
/// </summary>
/// <remarks>
/// Speech-to-text providers expose this through
/// <c>ISpeechToTextClient.GetService(typeof(IStreamingSpeechToTextParticipantFactory))</c>.
/// </remarks>
public interface IStreamingSpeechToTextParticipantFactory
{
    /// <summary>The provider, model and transcription settings participants are created with.</summary>
    StreamingSpeechToTextParticipantConfiguration Configuration { get; }

    /// <summary>
    /// Creates a new, unconnected participant.
    /// </summary>
    /// <param name="cancellationToken">Cancels creation.</param>
    /// <returns>The participant. The caller disposes it.</returns>
    ValueTask<IStreamingSpeechToTextParticipant> CreateAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The provider, model and transcription settings a participant factory is configured with.
/// </summary>
public sealed record StreamingSpeechToTextParticipantConfiguration
{
    /// <summary>The key of the speech-to-text provider.</summary>
    public required string ProviderKey { get; init; }

    /// <summary>The transcription model.</summary>
    public required string ModelId { get; init; }

    /// <summary>The guarantees the provider's participant makes.</summary>
    public required StreamingSpeechToTextContributionSafety Safety { get; init; }

    /// <summary>The expected language, or <see langword="null"/> to let the provider detect it.</summary>
    public string? LanguageCode { get; init; }

    /// <summary>Words or phrases the provider should favour when transcribing.</summary>
    public IReadOnlyList<string> Keyterms { get; init; } = Array.Empty<string>();

    /// <summary>Whether word timestamps are requested.</summary>
    public bool IncludeTimestamps { get; init; } = true;

    /// <summary>Whether language detection is requested.</summary>
    public bool IncludeLanguageDetection { get; init; } = true;
}

/// <summary>
/// Guarantees a streaming speech-to-text participant makes.
/// </summary>
[Flags]
public enum StreamingSpeechToTextContributionSafety
{
    /// <summary>No guarantees.</summary>
    None = 0,

    /// <summary>The participant keeps one live provider session open for its lifetime.</summary>
    RetainedLiveSession = 1,

    /// <summary>Diagnostic detail the participant reports is bounded in size.</summary>
    BoundedTelemetry = 2,

    /// <summary>The participant does not report raw audio or transcript text in diagnostics by default.</summary>
    PrivacySafeByDefault = 4,

    /// <summary>All of the guarantees above.</summary>
    Complete = RetainedLiveSession | BoundedTelemetry | PrivacySafeByDefault
}

/// <summary>
/// Lifecycle states of a streaming speech-to-text participant.
/// </summary>
public enum StreamingSpeechToTextParticipantState
{
    /// <summary>Created and not yet connected.</summary>
    Created = 0,

    /// <summary>Opening the provider session.</summary>
    Connecting = 1,

    /// <summary>Connected and accepting audio.</summary>
    Ready = 2,

    /// <summary>Closing the provider session.</summary>
    Stopping = 3,

    /// <summary>The provider session is closed.</summary>
    Stopped = 4,

    /// <summary>The provider session failed.</summary>
    Faulted = 5
}

/// <summary>
/// Who decides when buffered audio is committed into a transcript. Each value means the same for every provider.
/// </summary>
public enum StreamingSpeechToTextCommitStrategy
{
    /// <summary>
    /// The default: the caller commits with <see cref="IStreamingSpeechToTextParticipant.CommitAsync"/> (a voice call
    /// commits at each end of speech its own voice activity detection finds), and the provider never commits on its own.
    /// </summary>
    Manual = 0,

    /// <summary>
    /// The provider commits when its own voice activity detection (turn detection) finds the end of speech; the caller
    /// cannot commit. A provider or model without it refuses the connect with <see cref="NotSupportedException"/>.
    /// </summary>
    ProviderVoiceActivityDetection = 1
}

/// <summary>
/// Settings for connecting a streaming speech-to-text participant.
/// </summary>
public sealed record StreamingSpeechToTextConnectRequest
{
    /// <summary>The transcription model.</summary>
    public required string ModelId { get; init; }

    /// <summary>The format of the audio that will be written.</summary>
    public required StreamingSpeechToTextAudioFormat AudioFormat { get; init; }

    /// <summary>Who decides when buffered audio is committed. Defaults to <see cref="StreamingSpeechToTextCommitStrategy.Manual"/>.</summary>
    public StreamingSpeechToTextCommitStrategy CommitStrategy { get; init; } = StreamingSpeechToTextCommitStrategy.Manual;

    /// <summary>The expected language, or <see langword="null"/> to let the provider detect it.</summary>
    public string? LanguageCode { get; init; }

    /// <summary>Earlier transcript text the provider can use as context, if it supports it.</summary>
    public string? PreviousText { get; init; }

    /// <summary>Whether word timestamps are requested.</summary>
    public bool IncludeTimestamps { get; init; } = true;

    /// <summary>Whether language detection is requested.</summary>
    public bool IncludeLanguageDetection { get; init; } = true;

    /// <summary>Words or phrases the provider should favour when transcribing.</summary>
    public IReadOnlyList<string> Keyterms { get; init; } = Array.Empty<string>();

    /// <summary>
    /// How long a sent commit waits for its transcript before the participant stops holding it (the call's
    /// <c>Voice.Turn.CommitTimeout</c>); null keeps the participant's own default.
    /// </summary>
    public TimeSpan? CommitTimeout { get; init; }
}

/// <summary>
/// The format of audio written to a streaming speech-to-text participant.
/// </summary>
public sealed record StreamingSpeechToTextAudioFormat
{
    /// <summary>Samples per second.</summary>
    public required int SampleRateHz { get; init; }

    /// <summary>The number of interleaved channels.</summary>
    public required int ChannelCount { get; init; }

    /// <summary>Bits per sample.</summary>
    public required int BitsPerSample { get; init; }

    /// <summary>The sample encoding. Defaults to <c>pcm</c>.</summary>
    public string Encoding { get; init; } = "pcm";
}

/// <summary>
/// One chunk of audio written to a streaming speech-to-text participant. The payload is copied on construction.
/// </summary>
public sealed class StreamingSpeechToTextAudioChunk
{
    private readonly byte[] _payload;

    /// <summary>
    /// Creates an audio chunk.
    /// </summary>
    /// <param name="sequence">The chunk's position in the stream, starting at 1.</param>
    /// <param name="payload">The audio bytes. Must not be empty.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> is 0.</exception>
    /// <exception cref="ArgumentException"><paramref name="payload"/> is empty.</exception>
    public StreamingSpeechToTextAudioChunk(ulong sequence, ReadOnlySpan<byte> payload)
    {
        if (sequence == 0)
            throw new ArgumentOutOfRangeException(nameof(sequence));
        if (payload.IsEmpty)
            throw new ArgumentException("An audio chunk cannot be empty.", nameof(payload));

        Sequence = sequence;
        _payload = payload.ToArray();
    }

    /// <summary>The chunk's position in the stream, starting at 1.</summary>
    public ulong Sequence { get; }

    /// <summary>The audio bytes.</summary>
    public ReadOnlyMemory<byte> Payload => _payload;
}

/// <summary>
/// The provider's confirmation that a streaming speech-to-text session is open.
/// </summary>
public sealed record StreamingSpeechToTextReady
{
    /// <summary>The epoch of the session that opened.</summary>
    public required ulong ProviderSessionEpoch { get; init; }

    /// <summary>The provider's identifier for the session.</summary>
    public required string ProviderSessionId { get; init; }

    /// <summary>The audio format the provider accepted.</summary>
    public required StreamingSpeechToTextAudioFormat EffectiveAudioFormat { get; init; }
}

/// <summary>
/// A request to commit the audio buffered so far.
/// </summary>
public sealed record StreamingSpeechToTextCommitRequest
{
    /// <summary>The caller's identifier for this commit.</summary>
    public required string OperationId { get; init; }
}

/// <summary>
/// Confirmation that a commit was sent to the provider.
/// </summary>
public sealed record StreamingSpeechToTextCommitDispatch
{
    /// <summary>The caller's identifier for the commit.</summary>
    public required string OperationId { get; init; }

    /// <summary>The epoch of the session the commit was sent on.</summary>
    public required ulong ProviderSessionEpoch { get; init; }

    /// <summary>The commit's position among commits sent on this session; 0 when nothing was sent (<see cref="StreamingSpeechToTextCommitDispatchOutcome.Empty"/>).</summary>
    public required ulong DispatchSequence { get; init; }

    /// <summary>What is known about the commit's outcome when it was dispatched.</summary>
    public StreamingSpeechToTextCommitDispatchOutcome Outcome { get; init; } =
        StreamingSpeechToTextCommitDispatchOutcome.DispatchedOutcomeUnknown;

    /// <summary>
    /// Silence the participant wrote to the provider before the commit (samples per channel, at the connected rate), for
    /// a provider that needs a minimum of audio per commit. The provider's clock counts it, so word timings after it are
    /// later by that much than the audio the caller wrote. Zero when none was added.
    /// </summary>
    public long PaddingSamples { get; init; }
}

/// <summary>
/// What is known about a commit when it is dispatched.
/// </summary>
public enum StreamingSpeechToTextCommitDispatchOutcome
{
    /// <summary>The commit was sent; its result arrives later as observations.</summary>
    DispatchedOutcomeUnknown = 0,

    /// <summary>
    /// Nothing was committed and nothing was sent: no audio was written since the previous commit. No transcript follows.
    /// </summary>
    Empty = 1
}

/// <summary>
/// Kinds of normalized speech-to-text observation.
/// </summary>
public enum StreamingSpeechToTextObservationKind
{
    /// <summary>An interim transcript that may still change.</summary>
    PartialTranscript = 0,

    /// <summary>A final transcript for a segment.</summary>
    FinalTranscript = 1,

    /// <summary>A final transcript for a segment, with word timings.</summary>
    FinalTranscriptWithTimestamps = 2,

    /// <summary>A transcript for committed audio.</summary>
    CommittedTranscript = 3,

    /// <summary>A transcript for committed audio, with word timings.</summary>
    CommittedTranscriptWithTimestamps = 4,

    /// <summary>The provider reported an error.</summary>
    Error = 5,

    /// <summary>The provider sent a message the participant does not recognise.</summary>
    Unknown = 6,

    /// <summary>The provider session closed.</summary>
    SessionClosed = 7
}

/// <summary>
/// One normalized observation read from a streaming speech-to-text participant.
/// </summary>
public sealed record StreamingSpeechToTextObservation
{
    /// <summary>The epoch of the session that produced the observation.</summary>
    public required ulong ProviderSessionEpoch { get; init; }

    /// <summary>The observation's position in the participant's output.</summary>
    public required ulong Sequence { get; init; }

    /// <summary>What the observation is.</summary>
    public required StreamingSpeechToTextObservationKind Kind { get; init; }

    /// <summary>The transcript text, for transcript observations.</summary>
    public string? Text { get; init; }

    /// <summary>
    /// The <see cref="StreamingSpeechToTextCommitRequest.OperationId"/> of the commit this observation answers: set on
    /// the final transcript of a commit sent with <see cref="IStreamingSpeechToTextParticipant.CommitAsync"/> (both
    /// forms, when the provider sends one plain and one with timestamps), and on an error that ends that commit; when
    /// the provider knows it, also on a partial transcript of the committed audio. Null for audio the provider committed
    /// on its own (<see cref="StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection"/>).
    /// </summary>
    public string? CommitOperationId { get; init; }

    /// <summary>The detected or configured language, when known.</summary>
    public string? LanguageCode { get; init; }

    /// <summary>The provider's own event type, when known.</summary>
    public string? ProviderEventType { get; init; }

    /// <summary>A short, safe-to-log code for errors and unknown messages.</summary>
    public string? SafeCode { get; init; }

    /// <summary>Bounded provider-supplied detail, for errors.</summary>
    public string? Detail { get; init; }

    /// <summary>The SHA-256 digest of the provider message, for correlating diagnostics without the payload.</summary>
    public string? EvidenceSha256 { get; init; }

    /// <summary>Word timings, when timestamps were requested and returned.</summary>
    public IReadOnlyList<StreamingSpeechToTextWordTiming> WordTimings { get; init; } =
        Array.Empty<StreamingSpeechToTextWordTiming>();
}

/// <summary>
/// The timing of one transcribed word.
/// </summary>
public sealed record StreamingSpeechToTextWordTiming
{
    /// <summary>The word.</summary>
    public required string Text { get; init; }

    /// <summary>When the word starts, relative to the session's audio.</summary>
    public TimeSpan? Start { get; init; }

    /// <summary>When the word ends, relative to the session's audio.</summary>
    public TimeSpan? End { get; init; }
}

/// <summary>
/// A request to change transcription settings on a live session.
/// </summary>
public sealed record StreamingSpeechToTextUpdateRequest
{
    /// <summary>The caller's identifier for this update.</summary>
    public required string OperationId { get; init; }

    /// <summary>A digest of the requested settings, so repeated identical updates can be recognised.</summary>
    public required ReadOnlyMemory<byte> Fingerprint { get; init; }

    /// <summary>The new language, or <see langword="null"/> for none.</summary>
    public string? LanguageCode { get; init; }

    /// <summary>The new key terms, or <see langword="null"/> to leave them unchanged.</summary>
    public IReadOnlyList<string>? Keyterms { get; init; }
}

/// <summary>
/// The result of a settings update on a live session.
/// </summary>
public enum StreamingSpeechToTextUpdateDisposition
{
    /// <summary>The settings already matched; nothing changed.</summary>
    Unchanged = 0,

    /// <summary>The settings were applied to the live session.</summary>
    Applied = 1,

    /// <summary>The settings can only take effect on a new session.</summary>
    ReconnectRequired = 2,

    /// <summary>The provider refused the settings.</summary>
    Rejected = 3,

    /// <summary>The update was sent but its result is not known.</summary>
    OutcomeUnknown = 4
}
