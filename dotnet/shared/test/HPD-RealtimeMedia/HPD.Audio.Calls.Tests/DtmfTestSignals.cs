#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;

namespace HPD.Audio.Calls.Tests;

/// <summary>Signal helpers for the in-band DTMF tests.</summary>
internal static class DtmfTestSignals
{
    /// <summary>The 16-bit peak of a +3.17 dBm0 sine (the G.711 mu-law overload).</summary>
    public const double OverloadPeak = 32124.0;

    public static readonly DtmfDigit[] AllDigits =
    [
        DtmfDigit.One, DtmfDigit.Two, DtmfDigit.Three, DtmfDigit.A,
        DtmfDigit.Four, DtmfDigit.Five, DtmfDigit.Six, DtmfDigit.B,
        DtmfDigit.Seven, DtmfDigit.Eight, DtmfDigit.Nine, DtmfDigit.C,
        DtmfDigit.Star, DtmfDigit.Zero, DtmfDigit.Pound, DtmfDigit.D
    ];

    public static double Dbm0ToPeak(double dbm0) => OverloadPeak * Math.Pow(10, (dbm0 - 3.17) / 20.0);

    public static double PeakToDbm0(double peak) => 3.17 + (20 * Math.Log10(peak / OverloadPeak));

    /// <summary>A dual tone at arbitrary frequencies and levels with 2 ms raised-cosine ramps.</summary>
    public static double[] DualTone(int sampleRate, double low, double high, double lowDbm0, double highDbm0, double milliseconds)
    {
        int samples = (int)Math.Round(milliseconds * sampleRate / 1000.0);
        int ramp = Math.Min(sampleRate / 500, samples / 2);
        double lowPeak = Dbm0ToPeak(lowDbm0);
        double highPeak = Dbm0ToPeak(highDbm0);
        double[] output = new double[samples];
        for (int n = 0; n < samples; n++)
        {
            double value = (lowPeak * Math.Sin(2 * Math.PI * low * n / sampleRate)) + (highPeak * Math.Sin(2 * Math.PI * high * n / sampleRate));
            int edge = Math.Min(n, samples - 1 - n);
            if (edge < ramp)
            {
                value *= 0.5 - (0.5 * Math.Cos(Math.PI * (edge + 0.5) / ramp));
            }

            output[n] = value;
        }

        return output;
    }

    public static double[] Silence(int sampleRate, double milliseconds) => new double[(int)Math.Round(milliseconds * sampleRate / 1000.0)];

    public static double[] Concat(params double[][] parts) => parts.SelectMany(part => part).ToArray();

    /// <summary>Adds Gaussian white noise at an RMS level in dBm0 (relative to a sine of that level's RMS).</summary>
    public static double[] AddNoise(double[] signal, double noiseDbm0, int seed)
    {
        var random = new Random(seed);
        double rms = Dbm0ToPeak(noiseDbm0) / Math.Sqrt(2);
        double[] output = new double[signal.Length];
        for (int i = 0; i < signal.Length; i++)
        {
            double u1 = 1.0 - random.NextDouble();
            double u2 = random.NextDouble();
            double gaussian = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            output[i] = signal[i] + (gaussian * rms);
        }

        return output;
    }

    public static short[] ToPcm(double[] signal) =>
        signal.Select(value => (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue)).ToArray();

    /// <summary>Passes 16-bit PCM through G.711 companding sample by sample (encode then decode).</summary>
    public static short[] ThroughG711(ReadOnlySpan<short> pcm, AudioEncoding encoding)
    {
        short[] output = new short[pcm.Length];
        for (int i = 0; i < pcm.Length; i++)
        {
            output[i] = G711Codec.DecodeSample(G711Codec.EncodeSample(pcm[i], encoding), encoding);
        }

        return output;
    }

    /// <summary>
    /// The amplitude of the component at <paramref name="frequency"/>, from a Blackman-Harris windowed
    /// DFT (sidelobes below -92 dB), so neighboring components do not leak into it.
    /// </summary>
    public static double Amplitude(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        int length = samples.Length;
        double re = 0, im = 0, windowSum = 0;
        for (int n = 0; n < length; n++)
        {
            double x = 2 * Math.PI * n / (length - 1);
            double w = 0.35875 - (0.48829 * Math.Cos(x)) + (0.14128 * Math.Cos(2 * x)) - (0.01168 * Math.Cos(3 * x));
            double angle = 2 * Math.PI * frequency * n / sampleRate;
            re += samples[n] * w * Math.Cos(angle);
            im -= samples[n] * w * Math.Sin(angle);
            windowSum += w;
        }

        return 2 * Math.Sqrt((re * re) + (im * im)) / windowSum;
    }

    public static List<DtmfEvent> Detect(DtmfToneDetector detector, ReadOnlySpan<short> pcm, DateTimeOffset at, int chunk = 160)
    {
        var events = new List<DtmfEvent>();
        for (int offset = 0; offset < pcm.Length; offset += chunk)
        {
            int length = Math.Min(chunk, pcm.Length - offset);
            detector.Process(pcm.Slice(offset, length), at + TimeSpan.FromTicks(offset * TimeSpan.TicksPerSecond / detector.SampleRate), events.Add);
        }

        detector.Flush(events.Add);
        return events;
    }
}
