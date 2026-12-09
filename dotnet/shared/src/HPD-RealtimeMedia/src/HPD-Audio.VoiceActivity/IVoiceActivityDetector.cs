#nullable enable

namespace HPD.Audio.VoiceActivity;

/// <summary>
/// Scores fixed-size frames of mono audio for speech.
/// </summary>
/// <remarks>
/// <para>
/// A detector reads frames of exactly <see cref="FrameSize"/> samples at <see cref="SampleRate"/>,
/// as floats in [-1, 1] (a PCM16 sample divided by 32768), and returns the probability that the
/// frame holds speech. Detectors may keep state across frames (a noise floor, a recurrent model
/// state), so one instance serves one audio stream; <see cref="Reset"/> starts a new stream.
/// </para>
/// <para>
/// <see cref="VoiceActivityMonitor"/> feeds a detector from <c>AudioFrame</c>s at any supported rate
/// and turns its scores into speech and silence events with <see cref="VoiceActivityEndpointer"/>.
/// An instance is not thread-safe.
/// </para>
/// </remarks>
public interface IVoiceActivityDetector : IDisposable
{
    /// <summary>Gets the sample rate, in hertz, of the frames the detector reads.</summary>
    int SampleRate { get; }

    /// <summary>Gets the number of samples in each frame.</summary>
    int FrameSize { get; }

    /// <summary>Scores one frame.</summary>
    /// <param name="frame">Exactly <see cref="FrameSize"/> mono samples in [-1, 1].</param>
    /// <returns>The probability, in [0, 1], that the frame holds speech.</returns>
    /// <exception cref="ArgumentException"><paramref name="frame"/> is not <see cref="FrameSize"/> samples long.</exception>
    float Detect(ReadOnlySpan<float> frame);

    /// <summary>Discards the state carried between frames, so the next frame starts a new stream.</summary>
    void Reset();
}
