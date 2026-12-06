#nullable enable

using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;

namespace HPD.Audio.VoiceActivity;

/// <summary>
/// Runs a voice activity detector and the acoustic endpointer over a stream of audio, and keeps the
/// most recent audio for an end-of-turn detector.
/// </summary>
/// <remarks>
/// <para>
/// The monitor works at 16 kHz mono, the rate speech models such as Silero and Smart Turn read.
/// <see cref="Write(in AudioFrame, ICollection{VoiceActivityEvent})"/> takes PCM16 frames at 8, 16,
/// 24, 32, 44.1 or 48 kHz, mono or stereo: stereo is averaged to mono and other rates are resampled
/// with <see cref="AudioResampler"/>, whose filter delays the audio by
/// <see cref="AudioResampler.Latency"/> (well under 1 ms of the reported positions). The audio is
/// cut into the detector's frames, each score goes to <see cref="Endpointer"/>, and the last
/// <see cref="HistoryDuration"/> of audio is kept for <see cref="CopyRecentAudio"/>.
/// </para>
/// <para>
/// After construction, processing allocates only when a frame is larger than any before it. An
/// instance is not thread-safe. The monitor owns the detector and disposes it.
/// </para>
/// </remarks>
public sealed class VoiceActivityMonitor : IDisposable
{
    /// <summary>The sample rate the monitor works at: 16000 Hz.</summary>
    public const int SampleRate = 16_000;

    private readonly IVoiceActivityDetector detector;
    private readonly float[] frame;
    private readonly float[] history;
    private readonly TimeSpan frameDuration;
    private int frameFill;
    private int historyStart;
    private int historyCount;
    private AudioResampler? resampler;
    private byte[] mixBuffer = [];
    private short[] resampleBuffer = [];
    private float[] sampleBuffer = [];
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="VoiceActivityMonitor"/> class.</summary>
    /// <param name="detector">The detector; it must read 16 kHz frames. The monitor disposes it.</param>
    /// <param name="endpointing">The endpointing settings, or null for the defaults.</param>
    /// <param name="historyDuration">How much recent audio to keep; the default is 8 seconds, what Smart Turn reads.</param>
    /// <exception cref="ArgumentException">The detector does not read 16 kHz frames.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="historyDuration"/> is negative or longer than 60 seconds.</exception>
    public VoiceActivityMonitor(
        IVoiceActivityDetector detector,
        VoiceActivityEndpointingOptions? endpointing = null,
        TimeSpan? historyDuration = null)
    {
        ArgumentNullException.ThrowIfNull(detector);
        if (detector.SampleRate != SampleRate)
        {
            throw new ArgumentException($"The monitor works at {SampleRate} Hz; the detector reads {detector.SampleRate} Hz frames. Configure the detector for 16 kHz.", nameof(detector));
        }

        if (detector.FrameSize <= 0)
        {
            throw new ArgumentException("The detector's frame size must be positive.", nameof(detector));
        }

        TimeSpan historyLength = historyDuration ?? TimeSpan.FromSeconds(8);
        if (historyLength < TimeSpan.Zero || historyLength > TimeSpan.FromSeconds(60))
        {
            throw new ArgumentOutOfRangeException(nameof(historyDuration), historyLength, "The history is from zero to 60 seconds.");
        }

        this.detector = detector;
        Endpointer = new VoiceActivityEndpointer(endpointing);
        frame = new float[detector.FrameSize];
        frameDuration = TimeSpan.FromTicks(detector.FrameSize * TimeSpan.TicksPerSecond / SampleRate);
        history = new float[(int)(historyLength.Ticks * SampleRate / TimeSpan.TicksPerSecond)];
        HistoryDuration = TimeSpan.FromTicks(history.Length * TimeSpan.TicksPerSecond / SampleRate);
    }

    /// <summary>Gets the endpointer, to read its state or to end a turn, change a pause's timeout, or reset it.</summary>
    public VoiceActivityEndpointer Endpointer { get; }

    /// <summary>Gets how much recent audio the monitor keeps.</summary>
    public TimeSpan HistoryDuration { get; }

    /// <summary>Gets the speech probability of the last detector frame, or 0 before the first.</summary>
    public float LastProbability { get; private set; }

    /// <summary>Gets the duration of recent audio held, up to <see cref="HistoryDuration"/>.</summary>
    public TimeSpan RecentAudioDuration => TimeSpan.FromTicks(historyCount * TimeSpan.TicksPerSecond / SampleRate);

    /// <summary>Processes a PCM16 frame and adds the events it causes, in order.</summary>
    /// <param name="audio">A PCM16 frame, mono or stereo, at 8, 16, 24, 32, 44.1 or 48 kHz.</param>
    /// <param name="events">Receives the events, oldest first.</param>
    /// <exception cref="ArgumentException">The frame's format is not supported or its data is shorter than its sample count.</exception>
    public void Write(in AudioFrame audio, ICollection<VoiceActivityEvent> events)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(events);
        AudioFormat format = audio.Format;
        if (format.SampleFormat != AudioSampleFormat.Pcm16 || format.ChannelCount is not (1 or 2) ||
            !AudioResampler.IsSupported(format.SampleRate, SampleRate, 1))
        {
            throw new ArgumentException($"The monitor reads PCM16 mono or stereo at 8, 16, 24, 32, 44.1 or 48 kHz; the frame is {format.SampleFormat}, {format.ChannelCount} channels, {format.SampleRate} Hz.", nameof(audio));
        }

        int samples = audio.SamplesPerChannel;
        ReadOnlySpan<byte> data = audio.Data.Span;
        if (samples < 0 || data.Length < samples * format.ChannelCount * 2)
        {
            throw new ArgumentException("The frame's data is shorter than its sample count.", nameof(audio));
        }

        ReadOnlySpan<byte> mono = data[..(samples * format.ChannelCount * 2)];
        if (format.ChannelCount == 2)
        {
            Grow(ref mixBuffer, samples * 2);
            AudioChannelMixer.Mix(mono, 2, mixBuffer, 1, samples);
            mono = mixBuffer.AsSpan(0, samples * 2);
        }

        ReadOnlySpan<short> pcm = MemoryMarshal.Cast<byte, short>(mono);
        if (format.SampleRate != SampleRate)
        {
            if (resampler is null || resampler.InputSampleRate != format.SampleRate)
            {
                resampler = new AudioResampler(format.SampleRate, SampleRate, 1);
            }

            Grow(ref resampleBuffer, resampler.GetMaxOutputLength(pcm.Length));
            int written = resampler.Process(pcm, resampleBuffer);
            pcm = resampleBuffer.AsSpan(0, written);
        }

        Grow(ref sampleBuffer, pcm.Length);
        for (int index = 0; index < pcm.Length; index++)
        {
            sampleBuffer[index] = pcm[index] / 32768f;
        }

        Write(sampleBuffer.AsSpan(0, pcm.Length), events);
    }

    /// <summary>Processes 16 kHz mono samples in [-1, 1] and adds the events they cause, in order.</summary>
    /// <param name="samples">Any number of samples; a partial detector frame is kept for the next call.</param>
    /// <param name="events">Receives the events, oldest first.</param>
    public void Write(ReadOnlySpan<float> samples, ICollection<VoiceActivityEvent> events)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(events);
        AppendHistory(samples);
        while (!samples.IsEmpty)
        {
            int take = Math.Min(frame.Length - frameFill, samples.Length);
            samples[..take].CopyTo(frame.AsSpan(frameFill));
            frameFill += take;
            samples = samples[take..];
            if (frameFill == frame.Length)
            {
                frameFill = 0;
                LastProbability = Math.Clamp(detector.Detect(frame), 0f, 1f);
                Endpointer.Process(LastProbability, frameDuration, events);
            }
        }
    }

    /// <summary>
    /// Copies the most recent audio, oldest first, ending with the last sample written, as 16 kHz mono
    /// samples: what an end-of-turn detector reads.
    /// </summary>
    /// <param name="destination">Receives up to its length of the most recent samples.</param>
    /// <returns>The number of samples copied: the smaller of the destination's length and the audio held.</returns>
    public int CopyRecentAudio(Span<float> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int count = Math.Min(destination.Length, historyCount);
        int start = (historyStart + historyCount - count) % Math.Max(history.Length, 1);
        int first = Math.Min(count, history.Length - start);
        history.AsSpan(start, first).CopyTo(destination);
        history.AsSpan(0, count - first).CopyTo(destination[first..]);
        return count;
    }

    /// <summary>Copies up to <paramref name="duration"/> of the most recent audio into a new array, as <see cref="CopyRecentAudio"/> does.</summary>
    public float[] GetRecentAudio(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        long wanted = duration.Ticks * SampleRate / TimeSpan.TicksPerSecond;
        var result = new float[(int)Math.Min(wanted, historyCount)];
        CopyRecentAudio(result);
        return result;
    }

    /// <summary>
    /// Starts a new stream after a break in the audio: resets the detector, the resampler and the
    /// endpointer, and drops the partial frame and the recent audio.
    /// </summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        detector.Reset();
        resampler?.Reset();
        Endpointer.Reset();
        frameFill = 0;
        historyStart = 0;
        historyCount = 0;
        LastProbability = 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        detector.Dispose();
    }

    private void AppendHistory(ReadOnlySpan<float> samples)
    {
        if (history.Length == 0)
        {
            return;
        }

        if (samples.Length >= history.Length)
        {
            samples[^history.Length..].CopyTo(history);
            historyStart = 0;
            historyCount = history.Length;
            return;
        }

        int end = (historyStart + historyCount) % history.Length;
        int first = Math.Min(samples.Length, history.Length - end);
        samples[..first].CopyTo(history.AsSpan(end));
        samples[first..].CopyTo(history);
        int overflow = Math.Max(0, historyCount + samples.Length - history.Length);
        historyCount += samples.Length - overflow;
        historyStart = (historyStart + overflow) % history.Length;
    }

    private static void Grow<T>(ref T[] buffer, int length)
    {
        if (buffer.Length < length)
        {
            buffer = new T[length];
        }
    }
}
