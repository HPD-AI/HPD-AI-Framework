#nullable enable

using System.Buffers;
using System.Buffers.Binary;

namespace HPD.Audio.Primitives;

/// <summary>
/// Creates audio sources that synthesize PCM16 audio: a sine tone and silence.
/// </summary>
/// <remarks>
/// <para>
/// Each source produces 20 ms frames in the requested format. When the sample rate is not a multiple
/// of 50, frame lengths differ by one sample so that frame boundaries stay on the 20 ms grid. The last
/// frame is shorter when the duration ends inside it, so the total sample count equals the duration
/// rounded to the nearest sample.
/// </para>
/// <para>
/// Frames are always immediately available: <see cref="IAudioFrameReader.TryRead"/> returns a frame
/// until the source completes, and <see cref="IAudioSource.ReadAsync"/> completes synchronously. The
/// source reuses one rented buffer, so a frame's <see cref="AudioFrame.Data"/> is valid until the next
/// read or until the source is disposed; copy it to keep it longer. One reader at a time.
/// </para>
/// </remarks>
public static class AudioSources
{
    /// <summary>
    /// Creates a source that plays a sine tone at <paramref name="frequencyHz"/>, with the same sample
    /// on every channel and continuous phase across frames.
    /// </summary>
    /// <param name="frequencyHz">The tone frequency in hertz: greater than 0 and below half the sample rate.</param>
    /// <param name="format">The output format: PCM16 with a positive sample rate and channel count.</param>
    /// <param name="duration">The length of the tone, or <see langword="null"/> to play until the source is disposed.</param>
    /// <param name="levelDbfs">The peak level in dBFS: 0 or below, where 0 is full scale.</param>
    /// <returns>A source that completes after <paramref name="duration"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="format"/> is not PCM16 with a positive sample rate and channel count.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="frequencyHz"/> is not finite, not above 0 or not below half the sample rate;
    /// <paramref name="levelDbfs"/> is not finite or above 0; or <paramref name="duration"/> is negative.
    /// </exception>
    public static IAudioSource Tone(double frequencyHz, AudioFormat format, TimeSpan? duration = null, double levelDbfs = -12)
    {
        AudioFrameClock.ValidateFormat(format, nameof(format));
        if (!double.IsFinite(frequencyHz) || frequencyHz <= 0 || frequencyHz >= format.SampleRate / 2.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frequencyHz),
                frequencyHz,
                $"The tone frequency must be above 0 Hz and below half the sample rate ({format.SampleRate / 2.0} Hz).");
        }

        if (!double.IsFinite(levelDbfs) || levelDbfs > 0)
        {
            throw new ArgumentOutOfRangeException(nameof(levelDbfs), levelDbfs, "The level must be a finite value of 0 dBFS or below.");
        }

        long? totalSamples = duration is { } length ? AudioFrameClock.ToSamples(length, format.SampleRate, nameof(duration)) : null;
        return new ToneAudioSource(format, totalSamples, frequencyHz, levelDbfs);
    }

    /// <summary>
    /// Creates a source that plays silence (all-zero samples) for <paramref name="duration"/>.
    /// </summary>
    /// <param name="format">The output format: PCM16 with a positive sample rate and channel count.</param>
    /// <param name="duration">The length of the silence.</param>
    /// <returns>A source that completes after <paramref name="duration"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="format"/> is not PCM16 with a positive sample rate and channel count.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is negative.</exception>
    public static IAudioSource Silence(AudioFormat format, TimeSpan duration)
    {
        AudioFrameClock.ValidateFormat(format, nameof(format));
        long totalSamples = AudioFrameClock.ToSamples(duration, format.SampleRate, nameof(duration));
        return new SilenceAudioSource(format, totalSamples);
    }

    private sealed class ToneAudioSource : SynthesizedAudioSource
    {
        private readonly double amplitude;
        private readonly double cyclesPerSample;
        private double cyclePosition;

        public ToneAudioSource(AudioFormat format, long? totalSamples, double frequencyHz, double levelDbfs)
            : base(format, totalSamples)
        {
            amplitude = short.MaxValue * Math.Pow(10, levelDbfs / 20);
            cyclesPerSample = frequencyHz / format.SampleRate;
        }

        protected override void Render(Span<byte> destination, int samplesPerChannel)
        {
            int channels = Format.ChannelCount;
            int offset = 0;
            for (int i = 0; i < samplesPerChannel; i++)
            {
                // The phase is kept as a fraction of a cycle in [0, 1), so it never loses precision
                // however long the tone plays, and the next frame continues where this one stopped.
                short sample = (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * cyclePosition));
                cyclePosition += cyclesPerSample;
                if (cyclePosition >= 1)
                {
                    cyclePosition -= 1;
                }

                for (int channel = 0; channel < channels; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(destination[offset..], sample);
                    offset += sizeof(short);
                }
            }
        }
    }

    private sealed class SilenceAudioSource : SynthesizedAudioSource
    {
        public SilenceAudioSource(AudioFormat format, long totalSamples)
            : base(format, totalSamples)
        {
        }

        protected override void Render(Span<byte> destination, int samplesPerChannel) => destination.Clear();
    }

    /// <summary>
    /// The shared frame clock, buffer and state handling of the synthesized sources.
    /// </summary>
    private abstract class SynthesizedAudioSource : IAudioSource
    {
        private readonly object gate = new();
        private readonly long? totalSamples;
        private byte[]? buffer;
        private long position;
        private long frameIndex;
        private bool disposed;

        protected SynthesizedAudioSource(AudioFormat format, long? totalSamples)
        {
            Format = format;
            this.totalSamples = totalSamples;
            buffer = ArrayPool<byte>.Shared.Rent(AudioFrameClock.MaxSamplesPerFrame(format.SampleRate) * format.ChannelCount * sizeof(short));
        }

        public AudioFormat Format { get; }

        public bool CanChangeFormat => false;

        public AudioSourceState State
        {
            get
            {
                lock (gate)
                {
                    if (disposed)
                    {
                        return AudioSourceState.Disposed;
                    }

                    return IsFinished ? AudioSourceState.Completed : AudioSourceState.Open;
                }
            }
        }

        private bool IsFinished => totalSamples is { } total && position >= total;

        public bool TryRead(out AudioFrame frame)
        {
            lock (gate)
            {
                if (disposed || IsFinished)
                {
                    frame = default;
                    return false;
                }

                int samples = AudioFrameClock.SamplesInFrame(frameIndex, Format.SampleRate);
                if (totalSamples is { } total)
                {
                    samples = (int)Math.Min(samples, total - position);
                }

                int bytes = samples * Format.ChannelCount * sizeof(short);
                Render(buffer.AsSpan(0, bytes), samples);
                frame = new AudioFrame
                {
                    Data = buffer.AsMemory(0, bytes),
                    Format = Format,
                    SamplesPerChannel = samples,
                    SequenceNumber = frameIndex,
                    CaptureTime = AudioFrameClock.ToTime(position, Format.SampleRate)
                };
                position += samples;
                frameIndex++;
                return true;
            }
        }

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryRead(out AudioFrame frame))
            {
                return new ValueTask<AudioReadResult>(new AudioReadResult { HasFrame = true, Frame = frame });
            }

            lock (gate)
            {
                if (disposed)
                {
                    throw new AudioSourceException(AudioStreamErrorKind.Disposed, "The audio source is disposed.");
                }
            }

            return new ValueTask<AudioReadResult>(new AudioReadResult { HasFrame = false });
        }

        public ValueTask DisposeAsync()
        {
            byte[]? rented;
            lock (gate)
            {
                disposed = true;
                rented = buffer;
                buffer = null;
            }

            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>Writes <paramref name="samplesPerChannel"/> interleaved PCM16 sample frames.</summary>
        protected abstract void Render(Span<byte> destination, int samplesPerChannel);
    }
}

/// <summary>
/// The 20 ms frame grid shared by the sources in this assembly.
/// </summary>
internal static class AudioFrameClock
{
    /// <summary>The number of frames per second (20 ms frames).</summary>
    public const int FramesPerSecond = 50;

    /// <summary>Gets the sample count of frame <paramref name="frameIndex"/>, so that frame boundaries stay on the 20 ms grid.</summary>
    public static int SamplesInFrame(long frameIndex, int sampleRate) =>
        (int)(BoundaryOf(frameIndex + 1, sampleRate) - BoundaryOf(frameIndex, sampleRate));

    /// <summary>Gets the largest sample count of any frame at <paramref name="sampleRate"/>.</summary>
    public static int MaxSamplesPerFrame(int sampleRate) => (sampleRate + FramesPerSecond - 1) / FramesPerSecond;

    /// <summary>Converts a sample position to a time offset.</summary>
    public static TimeSpan ToTime(long samples, int sampleRate) =>
        TimeSpan.FromTicks((long)((Int128)samples * TimeSpan.TicksPerSecond / sampleRate));

    /// <summary>Converts a duration to a sample count, rounded to the nearest sample.</summary>
    public static long ToSamples(TimeSpan duration, int sampleRate, string parameterName)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, duration, "The duration must not be negative.");
        }

        return (long)((((Int128)duration.Ticks * sampleRate) + (TimeSpan.TicksPerSecond / 2)) / TimeSpan.TicksPerSecond);
    }

    /// <summary>Throws when <paramref name="format"/> is not PCM16 with a positive sample rate and channel count.</summary>
    public static void ValidateFormat(in AudioFormat format, string parameterName)
    {
        if (format.SampleFormat != AudioSampleFormat.Pcm16 || format.SampleRate <= 0 || format.ChannelCount <= 0)
        {
            throw new ArgumentException("The format must be PCM16 with a positive sample rate and channel count.", parameterName);
        }

        if ((long)MaxSamplesPerFrame(format.SampleRate) * format.ChannelCount * sizeof(short) > Array.MaxLength)
        {
            throw new ArgumentException("A 20 ms frame in this format is larger than the largest buffer.", parameterName);
        }
    }

    private static long BoundaryOf(long frameIndex, int sampleRate) =>
        (long)((Int128)frameIndex * sampleRate / FramesPerSecond);
}
