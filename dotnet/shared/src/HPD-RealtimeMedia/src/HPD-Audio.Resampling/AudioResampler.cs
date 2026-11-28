#nullable enable

using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

namespace HPD.Audio.Resampling;

/// <summary>
/// Selects the filter an <see cref="AudioResampler"/> uses.
/// </summary>
public enum AudioResamplerQuality
{
    /// <summary>
    /// A steep filter: flat to 97.5% of the lower Nyquist frequency when upsampling (95% when
    /// downsampling) with 70 dB stopband attenuation. About 10.8 ms of latency on an 8 kHz side and
    /// 5.4 ms on a 16 kHz side.
    /// </summary>
    Standard = 0,

    /// <summary>
    /// A shorter filter: flat to 90% of the lower Nyquist frequency when upsampling (80% when
    /// downsampling) with 60 dB stopband attenuation. About 2.3 ms of latency on an 8 kHz side;
    /// enough for 3.4 kHz telephone speech.
    /// </summary>
    LowLatency = 1
}

/// <summary>
/// Converts interleaved PCM16 between 8, 16, 24, 32, 44.1, and 48 kHz with a windowed-sinc
/// polyphase filter, keeping filter state between calls so a stream can arrive in any chunking.
/// </summary>
/// <remarks>
/// <para>
/// The filter is a Kaiser-windowed sinc at the rational ratio of the two rates. Coefficient tables
/// are computed once per rate pair and quality and shared by every instance. 20 ms of input always
/// gives exactly 20 ms of output, and output samples are rounded to nearest and clamped, without
/// dither. Equal rates copy.
/// </para>
/// <para>
/// Processing does not allocate after construction. An instance is not thread-safe.
/// </para>
/// </remarks>
public sealed class AudioResampler
{
    private const int BlockFrames = 960;

    private readonly ResamplerFilter? filter;
    private readonly float[][] buffers;
    private readonly int taps;
    private int position;
    private int phase;

    /// <summary>Initializes a new instance of the <see cref="AudioResampler"/> class.</summary>
    /// <param name="inputSampleRate">The input rate: 8000, 16000, 24000, 32000, 44100, or 48000.</param>
    /// <param name="outputSampleRate">The output rate: 8000, 16000, 24000, 32000, 44100, or 48000.</param>
    /// <param name="channelCount">The number of interleaved channels: 1 or 2.</param>
    /// <param name="quality">The filter quality.</param>
    public AudioResampler(
        int inputSampleRate,
        int outputSampleRate,
        int channelCount,
        AudioResamplerQuality quality = AudioResamplerQuality.Standard)
    {
        if (!IsSupportedRate(inputSampleRate))
        {
            throw new ArgumentOutOfRangeException(nameof(inputSampleRate), inputSampleRate, "The rate must be 8000, 16000, 24000, 32000, 44100, or 48000.");
        }

        if (!IsSupportedRate(outputSampleRate))
        {
            throw new ArgumentOutOfRangeException(nameof(outputSampleRate), outputSampleRate, "The rate must be 8000, 16000, 24000, 32000, 44100, or 48000.");
        }

        if (channelCount is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channelCount), channelCount, "The channel count must be 1 or 2.");
        }

        if (quality is not (AudioResamplerQuality.Standard or AudioResamplerQuality.LowLatency))
        {
            throw new ArgumentOutOfRangeException(nameof(quality), quality, "Unknown resampler quality.");
        }

        InputSampleRate = inputSampleRate;
        OutputSampleRate = outputSampleRate;
        ChannelCount = channelCount;
        Quality = quality;
        if (inputSampleRate == outputSampleRate)
        {
            buffers = [];
            Latency = TimeSpan.Zero;
            return;
        }

        filter = ResamplerFilter.Get(inputSampleRate, outputSampleRate, quality);
        taps = filter.Taps;
        buffers = new float[channelCount][];
        for (int channel = 0; channel < channelCount; channel++)
        {
            buffers[channel] = new float[taps - 1 + BlockFrames];
        }

        position = taps - 1;
        Latency = TimeSpan.FromTicks((long)Math.Round((filter.Length - 1) / 2.0 / ((double)filter.Up * inputSampleRate) * TimeSpan.TicksPerSecond));
    }

    /// <summary>Gets the input sample rate.</summary>
    public int InputSampleRate { get; }

    /// <summary>Gets the output sample rate.</summary>
    public int OutputSampleRate { get; }

    /// <summary>Gets the number of interleaved channels.</summary>
    public int ChannelCount { get; }

    /// <summary>Gets the filter quality.</summary>
    public AudioResamplerQuality Quality { get; }

    /// <summary>Gets the filter's group delay: how far output lags input.</summary>
    public TimeSpan Latency { get; }

    /// <summary>Gets a value indicating whether a rate pair and channel count can be resampled.</summary>
    public static bool IsSupported(int inputSampleRate, int outputSampleRate, int channelCount) =>
        IsSupportedRate(inputSampleRate) && IsSupportedRate(outputSampleRate) && channelCount is 1 or 2;

    /// <summary>Gets the largest number of interleaved samples <see cref="Process(ReadOnlySpan{short}, Span{short})"/> writes for an input length.</summary>
    /// <param name="inputLength">The number of interleaved input samples.</param>
    public int GetMaxOutputLength(int inputLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputLength);
        if (filter is null)
        {
            return inputLength;
        }

        long frames = (inputLength + ChannelCount - 1) / ChannelCount;
        return checked((int)(((frames * filter.Up) + filter.Down - 1) / filter.Down * ChannelCount));
    }

    /// <summary>Resamples interleaved samples, keeping filter state for the next call.</summary>
    /// <param name="input">Interleaved input samples; a whole number of sample frames.</param>
    /// <param name="output">The destination; at least <see cref="GetMaxOutputLength"/> of the input length always suffices.</param>
    /// <returns>The number of interleaved samples written.</returns>
    /// <exception cref="ArgumentException">The input is not whole sample frames, or the output is too small.</exception>
    public int Process(ReadOnlySpan<short> input, Span<short> output)
    {
        if (input.Length % ChannelCount != 0)
        {
            throw new ArgumentException("The input must be a whole number of interleaved sample frames.", nameof(input));
        }

        if (filter is null)
        {
            if (output.Length < input.Length)
            {
                throw new ArgumentException("The output is too small.", nameof(output));
            }

            input.CopyTo(output);
            return input.Length;
        }

        return Run(input, input.Length / ChannelCount, output);
    }

    /// <summary>Resamples interleaved little-endian PCM16 bytes, keeping filter state for the next call.</summary>
    /// <param name="pcm16LittleEndian">Interleaved input bytes; a whole number of sample frames.</param>
    /// <param name="output">The destination; twice <see cref="GetMaxOutputLength"/> of the input sample count always suffices.</param>
    /// <returns>The number of bytes written.</returns>
    public int Process(ReadOnlySpan<byte> pcm16LittleEndian, Span<byte> output)
    {
        if ((pcm16LittleEndian.Length & 1) != 0)
        {
            throw new ArgumentException("The input must be whole PCM16 samples.", nameof(pcm16LittleEndian));
        }

        return 2 * Process(
            MemoryMarshal.Cast<byte, short>(pcm16LittleEndian),
            MemoryMarshal.Cast<byte, short>(output));
    }

    /// <summary>
    /// Writes the output still held in the filter delay, as if silence followed the input, then
    /// resets for a new stream. A destination of <see cref="GetMaxOutputLength"/> for 20 ms of input
    /// always suffices.
    /// </summary>
    /// <returns>The number of interleaved samples written.</returns>
    public int Flush(Span<short> output)
    {
        if (filter is null)
        {
            return 0;
        }

        int zeros = (int)Math.Ceiling((filter.Length - 1) / (2.0 * filter.Up));
        int written = Run(ReadOnlySpan<short>.Empty, zeros, output);
        Reset();
        return written;
    }

    /// <summary>Discards the filter state, so the next input starts a new stream.</summary>
    public void Reset()
    {
        foreach (float[] buffer in buffers)
        {
            Array.Clear(buffer);
        }

        position = taps - 1;
        phase = 0;
    }

    private static bool IsSupportedRate(int rate) =>
        rate is 8000 or 16000 or 24000 or 32000 or 44100 or 48000;

    /// <summary>Runs <paramref name="frames"/> input frames through the filter; an empty input means silence.</summary>
    private int Run(ReadOnlySpan<short> input, int frames, Span<short> output)
    {
        ResamplerFilter f = filter!;
        int channels = ChannelCount;
        long ahead = ((long)(frames - (position - (taps - 1))) * f.Up) - phase;
        long expected = ahead <= 0 ? 0 : (ahead + f.Down - 1) / f.Down;
        if (output.Length < expected * channels)
        {
            throw new ArgumentException("The output is too small; use GetMaxOutputLength.", nameof(output));
        }

        ReadOnlySpan<float> coefficients = f.Coefficients;
        int history = taps - 1;
        int written = 0;
        for (int offset = 0; offset < frames; offset += BlockFrames)
        {
            int block = Math.Min(BlockFrames, frames - offset);
            for (int channel = 0; channel < channels; channel++)
            {
                Span<float> destination = buffers[channel].AsSpan(history, block);
                if (input.IsEmpty)
                {
                    destination.Clear();
                    continue;
                }

                int source = (offset * channels) + channel;
                for (int i = 0; i < block; i++)
                {
                    destination[i] = input[source];
                    source += channels;
                }
            }

            int end = history + block;
            while (position < end)
            {
                ReadOnlySpan<float> phaseCoefficients = coefficients.Slice(phase * taps, taps);
                int start = position - history;
                for (int channel = 0; channel < channels; channel++)
                {
                    output[(written * channels) + channel] = ToSample(Dot(phaseCoefficients, buffers[channel].AsSpan(start, taps)));
                }

                written++;
                phase += f.Down;
                position += phase / f.Up;
                phase %= f.Up;
            }

            for (int channel = 0; channel < channels; channel++)
            {
                float[] buffer = buffers[channel];
                buffer.AsSpan(end - history, history).CopyTo(buffer);
            }

            position -= block;
        }

        return written * channels;
    }

    private static float Dot(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        float sum = 0f;
        int i = 0;
        if (Vector.IsHardwareAccelerated && left.Length >= Vector<float>.Count)
        {
            ReadOnlySpan<Vector<float>> leftVectors = MemoryMarshal.Cast<float, Vector<float>>(left);
            ReadOnlySpan<Vector<float>> rightVectors = MemoryMarshal.Cast<float, Vector<float>>(right);
            Vector<float> accumulator = Vector<float>.Zero;
            for (int k = 0; k < leftVectors.Length; k++)
            {
                accumulator += leftVectors[k] * rightVectors[k];
            }

            sum = Vector.Sum(accumulator);
            i = leftVectors.Length * Vector<float>.Count;
        }

        for (; i < left.Length; i++)
        {
            sum += left[i] * right[i];
        }

        return sum;
    }

    private static short ToSample(float value)
    {
        float rounded = MathF.Round(value);
        return rounded >= short.MaxValue
            ? short.MaxValue
            : rounded <= short.MinValue
                ? short.MinValue
                : (short)rounded;
    }
}

/// <summary>
/// One immutable polyphase coefficient table, shared by every resampler for a rate pair and quality.
/// </summary>
internal sealed class ResamplerFilter
{
    private static readonly ConcurrentDictionary<(int Input, int Output, AudioResamplerQuality Quality), ResamplerFilter> Cache = new();

    private ResamplerFilter(int up, int down, int length, float[] coefficients)
    {
        Up = up;
        Down = down;
        Length = length;
        Taps = length / up;
        Coefficients = coefficients;
    }

    /// <summary>Gets the interpolation factor L.</summary>
    public int Up { get; }

    /// <summary>Gets the decimation factor M.</summary>
    public int Down { get; }

    /// <summary>Gets the prototype filter length N, a multiple of <see cref="Up"/>.</summary>
    public int Length { get; }

    /// <summary>Gets the taps per phase T.</summary>
    public int Taps { get; }

    /// <summary>Gets phase p's taps at <c>p * Taps</c>, reversed so each output is one contiguous dot product.</summary>
    public float[] Coefficients { get; }

    public static ResamplerFilter Get(int inputRate, int outputRate, AudioResamplerQuality quality) =>
        Cache.GetOrAdd((inputRate, outputRate, quality), static key => Create(key.Input, key.Output, key.Quality));

    private static ResamplerFilter Create(int inputRate, int outputRate, AudioResamplerQuality quality)
    {
        int divisor = Gcd(inputRate, outputRate);
        int up = outputRate / divisor;
        int down = inputRate / divisor;
        bool upsampling = outputRate > inputRate;
        double lowNyquist = Math.Min(inputRate, outputRate) / 2.0;

        // Band edges relative to the lower Nyquist frequency, stopband attenuation, Kaiser beta.
        (double pass, double stop, double attenuation, double beta) = (quality, upsampling) switch
        {
            (AudioResamplerQuality.Standard, true) => (0.975, 1.025, 70.0, 6.755),
            (AudioResamplerQuality.Standard, false) => (0.95, 1.00, 70.0, 6.755),
            (AudioResamplerQuality.LowLatency, true) => (0.90, 1.10, 60.0, 5.653),
            _ => (0.80, 1.00, 60.0, 5.653)
        };

        double prototypeRate = (double)up * inputRate;
        double cutoff = (pass + stop) / 2 * lowNyquist;
        double transition = (stop - pass) * lowNyquist;
        int length = (int)Math.Ceiling((attenuation - 7.95) / (2.285 * 2 * Math.PI * transition / prototypeRate));
        length = (length + up - 1) / up * up;
        int taps = length / up;

        var prototype = new double[length];
        double center = (length - 1) / 2.0;
        double normalizedCutoff = 2 * cutoff / prototypeRate;
        double windowScale = BesselI0(beta);
        double sum = 0;
        for (int n = 0; n < length; n++)
        {
            double x = n - center;
            double argument = Math.PI * normalizedCutoff * x;
            double sinc = x == 0 ? 1 : Math.Sin(argument) / argument;
            double ratio = x / center;
            double window = BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - (ratio * ratio)))) / windowScale;
            prototype[n] = normalizedCutoff * sinc * window;
            sum += prototype[n];
        }

        // DC gain 1 at the output rate: the taps of all L phases sum to L.
        double scale = up / sum;
        var coefficients = new float[length];
        for (int p = 0; p < up; p++)
        {
            for (int j = 0; j < taps; j++)
            {
                coefficients[(p * taps) + (taps - 1 - j)] = (float)(prototype[p + (j * up)] * scale);
            }
        }

        return new ResamplerFilter(up, down, length, coefficients);
    }

    private static double BesselI0(double x)
    {
        double sum = 1;
        double term = 1;
        double half = x / 2;
        for (int k = 1; k < 100; k++)
        {
            term *= half / k;
            double squared = term * term;
            sum += squared;
            if (squared < sum * 1e-17)
            {
                break;
            }
        }

        return sum;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }
}
