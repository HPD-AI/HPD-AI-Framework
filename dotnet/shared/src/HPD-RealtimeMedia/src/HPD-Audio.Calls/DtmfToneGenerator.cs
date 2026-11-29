#nullable enable

namespace HPD.Audio.Calls;

/// <summary>Configures a <see cref="DtmfToneGenerator"/>.</summary>
public sealed record DtmfToneOptions
{
    /// <summary>Gets the level of the low-group (row) tone in dBm0. The default is -9.</summary>
    public double LowGroupDbm0 { get; init; } = -9;

    /// <summary>
    /// Gets the level of the high-group (column) tone in dBm0. The default is -7: the high tone 2 dB
    /// above the low one, which offsets the usual line loss at higher frequencies.
    /// </summary>
    public double HighGroupDbm0 { get; init; } = -7;

    /// <summary>Gets the raised-cosine rise and fall time of each tone. The default is 2 ms.</summary>
    public TimeSpan Ramp { get; init; } = TimeSpan.FromMilliseconds(2);

    /// <summary>Gets the silence after each tone. The default is 50 ms.</summary>
    public TimeSpan Gap { get; init; } = TimeSpan.FromMilliseconds(50);

    internal void Validate()
    {
        ValidateLevel(LowGroupDbm0, nameof(LowGroupDbm0));
        ValidateLevel(HighGroupDbm0, nameof(HighGroupDbm0));
        if (DtmfLevels.Dbm0ToPeak(LowGroupDbm0) + DtmfLevels.Dbm0ToPeak(HighGroupDbm0) > short.MaxValue)
        {
            throw new ArgumentException("The two tone levels together exceed 16-bit full scale.", nameof(HighGroupDbm0));
        }

        if (Ramp < TimeSpan.Zero || Ramp > TimeSpan.FromMilliseconds(20))
        {
            throw new ArgumentOutOfRangeException(nameof(Ramp), Ramp, "The ramp must be between 0 and 20 ms.");
        }

        if (Gap < TimeSpan.Zero || Gap > TimeSpan.FromSeconds(10))
        {
            throw new ArgumentOutOfRangeException(nameof(Gap), Gap, "The gap must be between 0 and 10 seconds.");
        }
    }

    private static void ValidateLevel(double level, string name)
    {
        if (!double.IsFinite(level) || level < -60 || level > DtmfLevels.OverloadDbm0)
        {
            throw new ArgumentOutOfRangeException(name, level, "A tone level must be between -60 dBm0 and the G.711 overload point, +3.17 dBm0.");
        }
    }
}

/// <summary>
/// Converts between dBm0 and 16-bit PCM sine amplitude using the G.711 overload point: a sine whose
/// peak is the largest mu-law magnitude (8031 x 4 = 32,124 in 16-bit PCM) is +3.17 dBm0
/// (ITU-T G.711; the digital milliwatt, 0 dBm0, then peaks at about 22,350).
/// </summary>
internal static class DtmfLevels
{
    public const double OverloadDbm0 = 3.17;
    public const double OverloadPeak = 32124.0;

    public static double Dbm0ToPeak(double dbm0) => OverloadPeak * Math.Pow(10, (dbm0 - OverloadDbm0) / 20.0);

    public static double PeakToDbm0(double peak) => OverloadDbm0 + (20.0 * Math.Log10(peak / OverloadPeak));
}

/// <summary>
/// Renders DTMF digits as ITU-T Q.23 dual tones in 16-bit PCM, for sending digits in-band on a path
/// that carries only audio (G.711 or L16 RTP without telephone-event, carrier media streams).
/// </summary>
/// <remarks>
/// <para>
/// Each digit is its low-group tone (697, 770, 852, or 941 Hz) plus its high-group tone (1209, 1336,
/// 1477, or 1633 Hz) at the levels of <see cref="DtmfToneOptions"/>, defaulting to -9 and -7 dBm0
/// (peaks of about 7,913 and 9,962), shaped by raised-cosine ramps so the tone starts and stops
/// without a click, then followed by the gap's silence. The oscillators are phase-continuous across
/// <see cref="Render"/> calls, so the buffer size does not affect the output. Every channel of an
/// interleaved multichannel output carries the same signal.
/// </para>
/// <para>
/// <see cref="Render"/> does not allocate; <see cref="Enqueue"/> allocates only when its queue grows
/// past 16 digits. An instance is not thread-safe.
/// </para>
/// </remarks>
public sealed class DtmfToneGenerator
{
    private static readonly int[] LowFrequencies = [697, 770, 852, 941];
    private static readonly int[] HighFrequencies = [1209, 1336, 1477, 1633];

    private readonly double lowAmplitude;
    private readonly double highAmplitude;
    private readonly int rampSamples;
    private readonly int gapSamples;

    private QueuedTone[] queue = new QueuedTone[16];
    private int queueHead;
    private int queueCount;

    private bool rendering;
    private QueuedTone tone;
    private int toneRamp;
    private long position;
    private double lowPhase;
    private double highPhase;
    private double lowStep;
    private double highStep;

    /// <summary>Initializes a new instance of the <see cref="DtmfToneGenerator"/> class.</summary>
    /// <param name="sampleRate">The sample rate in samples per second per channel, at least 8000.</param>
    /// <param name="channelCount">The number of interleaved channels, 1-8.</param>
    /// <param name="options">Levels, ramp, and gap; null uses the defaults.</param>
    public DtmfToneGenerator(int sampleRate, int channelCount = 1, DtmfToneOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channelCount, 8);
        options ??= new DtmfToneOptions();
        options.Validate();
        SampleRate = sampleRate;
        ChannelCount = channelCount;
        Options = options;
        lowAmplitude = DtmfLevels.Dbm0ToPeak(options.LowGroupDbm0);
        highAmplitude = DtmfLevels.Dbm0ToPeak(options.HighGroupDbm0);
        rampSamples = (int)Math.Round(options.Ramp.TotalSeconds * sampleRate);
        gapSamples = (int)Math.Round(options.Gap.TotalSeconds * sampleRate);
    }

    /// <summary>Gets the sample rate.</summary>
    public int SampleRate { get; }

    /// <summary>Gets the number of interleaved channels.</summary>
    public int ChannelCount { get; }

    /// <summary>Gets the options.</summary>
    public DtmfToneOptions Options { get; }

    /// <summary>Gets a value indicating whether a tone or its gap is being rendered or digits are queued.</summary>
    public bool IsActive => rendering || queueCount > 0;

    /// <summary>Gets the number of digits queued and not yet started.</summary>
    public int PendingDigits => queueCount;

    /// <summary>Gets the Q.23 frequencies of a digit in hertz.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="digit"/> is not a defined value.</exception>
    public static (int Low, int High) GetFrequencies(DtmfDigit digit)
    {
        // Keypad rows 1 2 3 A / 4 5 6 B / 7 8 9 C / * 0 # D.
        (int row, int column) = digit switch
        {
            DtmfDigit.One => (0, 0),
            DtmfDigit.Two => (0, 1),
            DtmfDigit.Three => (0, 2),
            DtmfDigit.A => (0, 3),
            DtmfDigit.Four => (1, 0),
            DtmfDigit.Five => (1, 1),
            DtmfDigit.Six => (1, 2),
            DtmfDigit.B => (1, 3),
            DtmfDigit.Seven => (2, 0),
            DtmfDigit.Eight => (2, 1),
            DtmfDigit.Nine => (2, 2),
            DtmfDigit.C => (2, 3),
            DtmfDigit.Star => (3, 0),
            DtmfDigit.Zero => (3, 1),
            DtmfDigit.Pound => (3, 2),
            DtmfDigit.D => (3, 3),
            _ => throw new ArgumentOutOfRangeException(nameof(digit), digit, "The value is not a DTMF digit.")
        };
        return (LowFrequencies[row], HighFrequencies[column]);
    }

    /// <summary>Queues a digit: its tone for <paramref name="duration"/>, then the gap.</summary>
    /// <param name="digit">The digit.</param>
    /// <param name="duration">The tone duration, from 1 ms to 60 s. Ramps longer than half the tone are shortened to half.</param>
    public void Enqueue(DtmfDigit digit, TimeSpan duration)
    {
        (int low, int high) = GetFrequencies(digit);
        if (duration < TimeSpan.FromMilliseconds(1) || duration > TimeSpan.FromSeconds(60))
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "The tone duration must be between 1 ms and 60 seconds.");
        }

        int samples = Math.Max(1, (int)Math.Round(duration.TotalSeconds * SampleRate));
        if (queueCount == queue.Length)
        {
            var grown = new QueuedTone[queue.Length * 2];
            for (int i = 0; i < queueCount; i++)
            {
                grown[i] = queue[(queueHead + i) % queue.Length];
            }

            queue = grown;
            queueHead = 0;
        }

        queue[(queueHead + queueCount) % queue.Length] = new QueuedTone(digit, low, high, samples);
        queueCount++;
    }

    /// <summary>Drops the queued digits and stops the current tone at once.</summary>
    public void Clear()
    {
        queueHead = 0;
        queueCount = 0;
        rendering = false;
    }

    /// <summary>
    /// Renders queued tones and gaps into <paramref name="destination"/>, continuing from the previous
    /// call. It stops when the queue runs out; the rest of <paramref name="destination"/> is untouched.
    /// </summary>
    /// <param name="destination">Interleaved samples; the length must be a multiple of <see cref="ChannelCount"/>.</param>
    /// <returns>The number of frames (samples per channel) written; 0 when idle.</returns>
    public int Render(Span<short> destination)
    {
        int channels = ChannelCount;
        if (destination.Length % channels != 0)
        {
            throw new ArgumentException("The destination must hold whole interleaved frames.", nameof(destination));
        }

        int frames = destination.Length / channels;
        int written = 0;
        while (written < frames)
        {
            if (!rendering && !StartNext())
            {
                break;
            }

            long total = (long)tone.Samples + gapSamples;
            int run = (int)Math.Min(frames - written, total - position);
            for (int i = 0; i < run; i++)
            {
                short value = position < tone.Samples ? NextToneSample() : (short)0;
                int offset = (written + i) * channels;
                for (int channel = 0; channel < channels; channel++)
                {
                    destination[offset + channel] = value;
                }

                position++;
            }

            written += run;
            if (position >= total)
            {
                rendering = false;
            }
        }

        return written;
    }

    private bool StartNext()
    {
        if (queueCount == 0)
        {
            return false;
        }

        tone = queue[queueHead];
        queueHead = (queueHead + 1) % queue.Length;
        queueCount--;
        toneRamp = Math.Min(rampSamples, tone.Samples / 2);
        position = 0;
        lowPhase = 0;
        highPhase = 0;
        lowStep = 2 * Math.PI * tone.Low / SampleRate;
        highStep = 2 * Math.PI * tone.High / SampleRate;
        rendering = true;
        return true;
    }

    private short NextToneSample()
    {
        double value = (lowAmplitude * Math.Sin(lowPhase)) + (highAmplitude * Math.Sin(highPhase));
        lowPhase += lowStep;
        if (lowPhase >= 2 * Math.PI)
        {
            lowPhase -= 2 * Math.PI;
        }

        highPhase += highStep;
        if (highPhase >= 2 * Math.PI)
        {
            highPhase -= 2 * Math.PI;
        }

        if (toneRamp > 0)
        {
            long fromEnd = tone.Samples - 1 - position;
            long edge = Math.Min(position, fromEnd);
            if (edge < toneRamp)
            {
                // Raised cosine from 0 at the first (last) sample to 1 after the ramp.
                double gain = 0.5 - (0.5 * Math.Cos(Math.PI * (edge + 0.5) / toneRamp));
                value *= gain;
            }
        }

        return (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue);
    }

    private readonly record struct QueuedTone(DtmfDigit Digit, int Low, int High, int Samples);
}
