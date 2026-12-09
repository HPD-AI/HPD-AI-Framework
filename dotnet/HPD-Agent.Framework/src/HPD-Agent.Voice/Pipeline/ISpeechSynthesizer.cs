using HPD.Agent.ErrorHandling;
using HPD.Audio.Primitives;

namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Streaming text-to-speech for one call (tracker item 5), resolved from the answering agent's clients. Frames come as
/// PCM16 mono at one rate the call accepts (<see cref="SampleRate"/>); the synthesizer decodes and resamples its
/// provider's audio.
/// </summary>
internal interface ISpeechSynthesizer : IAsyncDisposable
{
    /// <summary>The rate of every frame it yields: 8, 16, 24, 32, 44.1 or 48 kHz.</summary>
    int SampleRate { get; }

    /// <summary>
    /// Synthesizes one message: its pieces in order, as they arrive, yielding audio as it is produced. Each item says
    /// which pieces its audio speaks. Each frame owns its data. Ends when the pieces end and their audio is out.
    /// </summary>
    /// <param name="messageId">The assistant message spoken.</param>
    /// <param name="chunks">The message's pieces; enumerated once.</param>
    /// <param name="cancellationToken">Stops synthesis.</param>
    IAsyncEnumerable<SpeechAudio> SynthesizeAsync(
        string messageId,
        IAsyncEnumerable<SpeechChunk> chunks,
        CancellationToken cancellationToken);

    /// <summary>
    /// Opens the provider connection ahead of synthesis when the client can (decision D20 (c),
    /// <see cref="Providers.ISpeechConnectionWarmup"/>). Never throws.
    /// </summary>
    ValueTask WarmUpAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>
    /// Describes a failure of <see cref="SynthesizeAsync"/> for <see cref="SpeechOutputFailedEvent"/>: through the
    /// provider's error handler when the client offers one, so the event carries the provider's code and message.
    /// </summary>
    ProviderErrorInfo DescribeFailure(Exception exception) =>
        SpeechFailures.Describe(exception, handler: null, SpeechFailures.SynthesisFailed);
}

/// <summary>
/// A piece of synthesized audio and the text it speaks. Consecutive items with the same <see cref="FirstChunk"/> are one
/// run of audio: one synthesis of one piece, or one push-text stream over many.
/// </summary>
/// <param name="Frame">The audio; may be empty when the item only carries <see cref="Words"/>.</param>
/// <param name="FirstChunk">The first piece the run speaks.</param>
/// <param name="LastChunk">The last piece the run speaks so far.</param>
internal readonly record struct SpeechAudio(AudioFrame Frame, int FirstChunk, int LastChunk)
{
    /// <summary>
    /// Word timings from the provider's alignment, when it gives them: offsets into the run's text (its pieces' texts
    /// joined by one space) and times from the run's first audio.
    /// </summary>
    public IReadOnlyList<SpeechWordTiming>? Words { get; init; }
}

/// <summary>When one word of a run of speech plays.</summary>
/// <param name="TextStart">The word's offset in the run's text.</param>
/// <param name="TextLength">The word's length.</param>
/// <param name="Start">When the word starts, from the run's first audio.</param>
/// <param name="End">When it ends.</param>
internal readonly record struct SpeechWordTiming(int TextStart, int TextLength, TimeSpan Start, TimeSpan End);
