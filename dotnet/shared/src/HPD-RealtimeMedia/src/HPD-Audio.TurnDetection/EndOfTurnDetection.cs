#nullable enable

namespace HPD.Audio.TurnDetection;

/// <summary>
/// Judges whether a speaker has finished their turn.
/// </summary>
/// <remarks>
/// A detector is asked once the speaker has been silent for a short while (about 200 ms; see
/// <c>VoiceActivityEventKind.EndOfTurnCheck</c> in <c>HPD-Audio.VoiceActivity</c>). Each detector
/// reads only the request fields it understands: an audio model reads <see cref="EndOfTurnRequest.Audio"/>,
/// a text model the transcript. The caller decides what to do with the probability, such as end the
/// turn after a short silence when it is high and wait longer when it is low.
/// </remarks>
public interface IEndOfTurnDetector
{
    /// <summary>Returns the probability that the turn has finished.</summary>
    /// <param name="request">The audio and text of the turn so far.</param>
    /// <param name="ct">Cancels the detection.</param>
    ValueTask<EndOfTurnResult> DetectAsync(EndOfTurnRequest request, CancellationToken ct);
}

/// <summary>What an <see cref="IEndOfTurnDetector"/> judges.</summary>
public sealed record EndOfTurnRequest
{
    /// <summary>
    /// Gets the end of the turn's audio: up to the last <see cref="EndOfTurnAudio.MaximumDuration"/>
    /// (8 s) of 16 kHz mono samples in [-1, 1], ending at the present.
    /// </summary>
    public required ReadOnlyMemory<float> Audio { get; init; }

    /// <summary>Gets the transcript of the turn so far, if known.</summary>
    public string? Transcript { get; init; }

    /// <summary>Gets the text the assistant last said, if any.</summary>
    public string? LastAssistantText { get; init; }

    /// <summary>Gets the language of the speech, as a BCP 47 tag, if known.</summary>
    public string? Language { get; init; }
}

/// <summary>An end-of-turn judgment.</summary>
/// <param name="Probability">The probability, from 0 to 1, that the turn has finished.</param>
/// <param name="Eager">
/// True when the detector reports an early, tentative end of turn that a caller may act on
/// speculatively. Reported but not acted on in this version.
/// </param>
public sealed record EndOfTurnResult(double Probability, bool Eager = false);

/// <summary>The audio format of <see cref="EndOfTurnRequest.Audio"/>.</summary>
public static class EndOfTurnAudio
{
    /// <summary>The sample rate of the audio: 16000 Hz, mono.</summary>
    public const int SampleRate = 16_000;

    /// <summary>The most audio a request carries, in samples: 8 seconds at 16 kHz.</summary>
    public const int MaximumSamples = 8 * SampleRate;

    /// <summary>Gets the most audio a request carries: 8 seconds.</summary>
    public static TimeSpan MaximumDuration => TimeSpan.FromSeconds(8);
}
