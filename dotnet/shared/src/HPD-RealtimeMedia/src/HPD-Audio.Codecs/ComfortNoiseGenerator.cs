#nullable enable

namespace HPD.Audio.Codecs;

/// <summary>
/// Renders RFC 3389 comfort noise: white noise at a level in -dBov, shaped by the all-pole filter its
/// quantized reflection coefficients describe, or unshaped when there are none.
/// </summary>
/// <remarks>
/// <para>
/// Level: 0 dBov is a full-scale square wave (RFC 3389 section 3), taken as the G.711 overload of
/// 32,124 in 16-bit PCM (mu-law +-8031 scaled by 4), so level <c>L</c> renders at an RMS of
/// <c>32124 x 10^(-L/20)</c>. Level 127 is effectively silence.
/// </para>
/// <para>
/// Spectrum: each coefficient index <c>N</c> of 0-254 dequantizes to <c>k = 258 (N - 127) / 32768</c>
/// (RFC 3389 section 3.2), clamped to +-0.995 so the filter stays stable. Index 255 is reserved: it and
/// the coefficients after it are ignored, leaving the lower-order model the earlier ones describe (the
/// leading stages of a lattice are a valid filter on their own). The coefficients drive an all-pole
/// lattice synthesis filter <c>1/A(z)</c> with <c>A(z) = 1 + a1 z^-1 + ... + ap z^-p</c>, where the
/// step-up recursion gives <c>a_m = k_m</c> at order <c>m</c> (a lowpass spectrum has a negative
/// <c>k1</c>). The excitation is scaled by <c>sqrt(prod(1 - k^2))</c>, the lattice's prediction-error
/// gain, so the output RMS is the signaled level whatever the shape. At most
/// <see cref="MaxReflectionCoefficients"/> coefficients are used; further ones are ignored. The
/// coefficients describe the spectrum at the payload type's clock rate, which should be the
/// generator's sample rate.
/// </para>
/// <para>
/// Each <see cref="Update"/> crossfades from the previous noise to the new over 10 ms with a raised
/// cosine, both filters fed the same excitation, so level and spectrum changes do not click; the
/// first update fades in from silence. The excitation is a deterministic, seedable pseudo-random
/// Gaussian approximation (sum of four uniform values), so output is reproducible.
/// </para>
/// <para>
/// Every buffer is allocated by the constructor: <see cref="Update"/> and <see cref="Render"/> do not
/// allocate. An instance is not thread-safe.
/// </para>
/// </remarks>
public sealed class ComfortNoiseGenerator
{
    /// <summary>The largest filter order used.</summary>
    public const int MaxReflectionCoefficients = 32;

    /// <summary>The 16-bit PCM RMS of 0 dBov: a full-scale G.711 square wave.</summary>
    public const double FullScaleRms = 32124.0;

    /// <summary>The default excitation seed.</summary>
    public const uint DefaultSeed = 0x9E3779B9;

    /// <summary>The reflection coefficient index RFC 3389 section 3.2 reserves for future use.</summary>
    public const byte ReservedReflectionIndex = 255;

    private const double MaxReflectionMagnitude = 0.995;

    // The sum of four uniform values in [-0.5, 0.5) has variance 1/3; this scales it to unit variance.
    private static readonly double GaussianScale = Math.Sqrt(3.0);

    private readonly int fadeLength;
    private readonly Voice currentVoice;
    private readonly Voice previousVoice;
    private uint rngState;
    private int fadeRemaining;
    private bool active;

    /// <summary>Initializes a new instance of the <see cref="ComfortNoiseGenerator"/> class.</summary>
    /// <param name="sampleRate">The sample rate in samples per second per channel, at least 8000.</param>
    /// <param name="channelCount">The number of interleaved channels, 1-8; every channel carries the same noise.</param>
    /// <param name="seed">The excitation seed; the same seed and calls give the same output. Zero is replaced by <see cref="DefaultSeed"/>.</param>
    public ComfortNoiseGenerator(int sampleRate, int channelCount = 1, uint seed = DefaultSeed)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 8000);
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channelCount, 8);
        SampleRate = sampleRate;
        ChannelCount = channelCount;
        fadeLength = Math.Max(1, sampleRate / 100);
        currentVoice = new Voice();
        previousVoice = new Voice();
        rngState = seed == 0 ? DefaultSeed : seed;
    }

    /// <summary>Gets the sample rate.</summary>
    public int SampleRate { get; }

    /// <summary>Gets the number of interleaved channels.</summary>
    public int ChannelCount { get; }

    /// <summary>Gets a value indicating whether a level was set: <see cref="Render"/> writes noise rather than silence.</summary>
    public bool IsActive => active;

    /// <summary>Gets the current noise level in -dBov.</summary>
    public byte Level => currentVoice.Level;

    /// <summary>Gets the number of reflection coefficients in use.</summary>
    public int Order => currentVoice.Order;

    /// <summary>
    /// Dequantizes an RFC 3389 reflection coefficient index (section 3.2): <c>k = 258 (N - 127) / 32768</c>, from
    /// -32766/32768 at 0 to +32766/32768 at 254.
    /// </summary>
    /// <param name="value">The index, 0-254.</param>
    /// <exception cref="ArgumentOutOfRangeException">The index is <see cref="ReservedReflectionIndex"/>.</exception>
    public static double DequantizeReflectionCoefficient(byte value)
    {
        if (value == ReservedReflectionIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Index 255 is reserved (RFC 3389 section 3.2).");
        }

        return 258.0 * (value - 127) / 32768.0;
    }

    /// <summary>
    /// Quantizes a reflection coefficient to an RFC 3389 index (section 3.2), rounding to the nearest step:
    /// <c>N = round(32768 k / 258 + 127)</c>, clamped to 0-254 so the reserved index is never produced.
    /// </summary>
    /// <param name="coefficient">The reflection coefficient, normally in (-1, 1).</param>
    /// <exception cref="ArgumentOutOfRangeException">The coefficient is NaN.</exception>
    public static byte QuantizeReflectionCoefficient(double coefficient)
    {
        if (double.IsNaN(coefficient))
        {
            throw new ArgumentOutOfRangeException(nameof(coefficient), coefficient, "The reflection coefficient is NaN.");
        }

        double value = Math.Round((coefficient * 32768.0 / 258.0) + 127.0, MidpointRounding.AwayFromZero);
        return (byte)Math.Clamp(value, 0, ReservedReflectionIndex - 1);
    }

    /// <summary>Gets the 16-bit PCM RMS of a level in -dBov.</summary>
    public static double LevelToRms(byte levelMinusDbov) => FullScaleRms * Math.Pow(10, -Math.Min(levelMinusDbov, (byte)127) / 20.0);

    /// <summary>
    /// Sets the noise level and spectrum from a comfort-noise payload, crossfading from the current
    /// noise over 10 ms.
    /// </summary>
    /// <param name="levelMinusDbov">The level in -dBov; values above 127 are treated as 127.</param>
    /// <param name="reflectionCoefficients">The quantized reflection coefficients; empty for white noise. A reserved index (255) and the coefficients after it are ignored.</param>
    public void Update(byte levelMinusDbov, ReadOnlySpan<byte> reflectionCoefficients)
    {
        if (active)
        {
            previousVoice.CopyFrom(currentVoice);
        }
        else
        {
            previousVoice.Silence();
        }

        currentVoice.Configure(levelMinusDbov, reflectionCoefficients);
        if (active)
        {
            // Start the new filter from the old state so the crossfade blends two continuing signals.
            currentVoice.CopyStateFrom(previousVoice);
        }
        else
        {
            currentVoice.ClearState();
        }

        fadeRemaining = fadeLength;
        active = true;
    }

    /// <summary>
    /// Fills <paramref name="destination"/> with interleaved noise, continuing from the previous call;
    /// with silence before the first <see cref="Update"/>.
    /// </summary>
    /// <param name="destination">Interleaved samples; the length must be a multiple of <see cref="ChannelCount"/>.</param>
    public void Render(Span<short> destination)
    {
        if (destination.Length % ChannelCount != 0)
        {
            throw new ArgumentException("The destination must hold whole interleaved frames.", nameof(destination));
        }

        if (!active)
        {
            destination.Clear();
            return;
        }

        int channels = ChannelCount;
        for (int i = 0; i < destination.Length; i += channels)
        {
            double excitation = NextGaussian();
            double sample = currentVoice.Process(excitation);
            if (fadeRemaining > 0)
            {
                double previous = previousVoice.Process(excitation);
                double position = (fadeLength - fadeRemaining + 1) / (double)fadeLength;
                double weight = 0.5 - (0.5 * Math.Cos(Math.PI * position));
                sample = (previous * (1 - weight)) + (sample * weight);
                fadeRemaining--;
            }

            short value = (short)Math.Clamp(Math.Round(sample), short.MinValue, short.MaxValue);
            for (int channel = 0; channel < channels; channel++)
            {
                destination[i + channel] = value;
            }
        }
    }

    /// <summary>Returns to silence until the next <see cref="Update"/>.</summary>
    public void Reset()
    {
        active = false;
        fadeRemaining = 0;
        currentVoice.Silence();
        previousVoice.Silence();
    }

    private double NextGaussian()
    {
        double sum = NextUniform() + NextUniform() + NextUniform() + NextUniform();
        return sum * GaussianScale;
    }

    // xorshift32 (Marsaglia), mapped to [-0.5, 0.5).
    private double NextUniform()
    {
        uint x = rngState;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        rngState = x;
        return (x * (1.0 / 4294967296.0)) - 0.5;
    }

    private sealed class Voice
    {
        private readonly double[] reflection = new double[MaxReflectionCoefficients];
        private readonly double[] backward = new double[MaxReflectionCoefficients];

        public byte Level { get; private set; } = 127;

        public int Order { get; private set; }

        public double Gain { get; private set; }

        public void Configure(byte levelMinusDbov, ReadOnlySpan<byte> coefficients)
        {
            Level = Math.Min(levelMinusDbov, (byte)127);
            int usable = coefficients.IndexOf(ReservedReflectionIndex);
            Order = Math.Min(usable < 0 ? coefficients.Length : usable, MaxReflectionCoefficients);
            double predictionGain = 1.0;
            for (int m = 0; m < Order; m++)
            {
                double k = Math.Clamp(DequantizeReflectionCoefficient(coefficients[m]), -MaxReflectionMagnitude, MaxReflectionMagnitude);
                reflection[m] = k;
                predictionGain *= 1 - (k * k);
            }

            Gain = LevelToRms(Level) * Math.Sqrt(predictionGain);
        }

        public void Silence()
        {
            Level = 127;
            Order = 0;
            Gain = 0;
            ClearState();
        }

        public void ClearState() => Array.Clear(backward);

        public void CopyFrom(Voice other)
        {
            Level = other.Level;
            Order = other.Order;
            Gain = other.Gain;
            Array.Copy(other.reflection, reflection, MaxReflectionCoefficients);
            Array.Copy(other.backward, backward, MaxReflectionCoefficients);
        }

        public void CopyStateFrom(Voice other) => Array.Copy(other.backward, backward, MaxReflectionCoefficients);

        // All-pole lattice: f_p = e; f_(m-1) = f_m - k_m b_(m-1)[n-1]; b_m[n] = k_m f_(m-1) + b_(m-1)[n-1]; y = b_0[n] = f_0.
        public double Process(double excitation)
        {
            double f = excitation * Gain;
            int order = Order;
            double[] k = reflection;
            double[] b = backward;
            for (int m = order - 1; m >= 0; m--)
            {
                f -= k[m] * b[m];
                if (m + 1 < order)
                {
                    b[m + 1] = (k[m] * f) + b[m];
                }
            }

            if (order > 0)
            {
                b[0] = f;
            }

            return f;
        }
    }
}
