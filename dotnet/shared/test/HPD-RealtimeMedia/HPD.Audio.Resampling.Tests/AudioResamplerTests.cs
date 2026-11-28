#nullable enable

using System.Numerics;
using HPD.Audio.Resampling;

namespace HPD.Audio.Resampling.Tests;

public sealed class AudioResamplerTests
{
    private static readonly int[] Rates = [8000, 16000, 24000, 32000, 44100, 48000];

    public static TheoryData<int, int> DifferentRatePairs()
    {
        var data = new TheoryData<int, int>();
        foreach (int input in Rates)
        {
            foreach (int output in Rates)
            {
                if (input != output)
                {
                    data.Add(input, output);
                }
            }
        }

        return data;
    }

    public static TheoryData<int, int> AllRatePairs()
    {
        var data = new TheoryData<int, int>();
        foreach (int input in Rates)
        {
            foreach (int output in Rates)
            {
                data.Add(input, output);
            }
        }

        return data;
    }

    [Fact]
    public void Upsampling_A3900HzToneFrom8kTo48k_KeepsEveryImage60dBDown()
    {
        // -6 dBFS for 1 s, 20 ms at a time.
        short[] input = Tone(8000, 3900, 16384, 8000);
        short[] output = ProcessInFrames(new AudioResampler(8000, 48000, 1), input, 1);

        // Trim 50 ms, then a 32768-point Blackman-Harris FFT.
        double[] spectrum = MagnitudeSpectrumDb(output.AsSpan(48000 / 20, 32768));
        double binHz = 48000.0 / 32768;
        double peak = spectrum.Max();
        int toneBin = (int)Math.Round(3900 / binHz);
        Assert.InRange(Array.IndexOf(spectrum, peak), toneBin - 2, toneBin + 2);

        double worst = double.NegativeInfinity;
        for (int bin = 1; bin < spectrum.Length; bin++)
        {
            double frequency = bin * binHz;
            if (Math.Abs(frequency - 3900) > 50)
            {
                worst = Math.Max(worst, spectrum[bin] - peak);
            }
        }

        Assert.True(worst <= -60, $"Largest component outside 3.9 kHz is {worst:F1} dB.");
    }

    [Theory]
    [MemberData(nameof(DifferentRatePairs))]
    public void Passband_IsFlatWithinATenthOfADecibel(int inputRate, int outputRate)
    {
        double lowNyquist = Math.Min(inputRate, outputRate) / 2.0;
        foreach (double fraction in new[] { 0.1, 0.5, 0.9 })
        {
            double gain = MeasureGainDb(inputRate, outputRate, fraction * lowNyquist);
            Assert.True(Math.Abs(gain) <= 0.1, $"{inputRate}->{outputRate} at {fraction} f_low: {gain:F3} dB.");
        }

        double edge = (outputRate > inputRate ? 0.975 : 0.95) * lowNyquist;
        double edgeGain = MeasureGainDb(inputRate, outputRate, edge);
        Assert.True(edgeGain >= -0.5, $"{inputRate}->{outputRate} at the passband edge: {edgeGain:F3} dB.");
    }

    [Theory]
    [MemberData(nameof(DifferentRatePairs))]
    public void Downsampling_ATonePastTheOutputBand_IsAttenuatedAtLeast60dB(int inputRate, int outputRate)
    {
        double frequency = 1.1 * outputRate / 2;
        if (outputRate > inputRate || frequency >= inputRate / 2.0)
        {
            return;
        }

        short[] input = Tone(inputRate, frequency, 16000, inputRate / 2);
        short[] output = ProcessInFrames(new AudioResampler(inputRate, outputRate, 1), input, 1);
        double inputRms = Rms(input.AsSpan(inputRate / 10));
        double outputRms = Math.Max(Rms(output.AsSpan(outputRate / 10)), 1e-9);
        double attenuation = 20 * Math.Log10(outputRms / inputRms);
        Assert.True(attenuation <= -60, $"{inputRate}->{outputRate} at 1.1 f_low: {attenuation:F1} dB.");
    }

    [Theory]
    [InlineData(8000, 44100, 2)]
    [InlineData(48000, 16000, 1)]
    [InlineData(44100, 48000, 2)]
    [InlineData(24000, 8000, 1)]
    public void RandomChunking_IsBitIdenticalToOneCall(int inputRate, int outputRate, int channels)
    {
        short[] input = Noise(inputRate / 2 * channels, seed: 7);
        var whole = new AudioResampler(inputRate, outputRate, channels);
        short[] expected = new short[whole.GetMaxOutputLength(input.Length)];
        int expectedLength = whole.Process(input, expected);

        var chunked = new AudioResampler(inputRate, outputRate, channels);
        var random = new Random(11);
        var actual = new List<short>();
        int offset = 0;
        while (offset < input.Length)
        {
            int frames = Math.Min(random.Next(0, 2000), (input.Length - offset) / channels);
            ReadOnlySpan<short> chunk = input.AsSpan(offset, frames * channels);
            short[] output = new short[chunked.GetMaxOutputLength(chunk.Length)];
            int written = chunked.Process(chunk, output);
            actual.AddRange(output.AsSpan(0, written).ToArray());
            offset += chunk.Length;
        }

        Assert.Equal(expected.AsSpan(0, expectedLength).ToArray(), actual.ToArray());
    }

    [Theory]
    [MemberData(nameof(AllRatePairs))]
    public void TwentyMillisecondsIn_GivesExactlyTwentyMillisecondsOut(int inputRate, int outputRate)
    {
        foreach (int channels in new[] { 1, 2 })
        {
            var resampler = new AudioResampler(inputRate, outputRate, channels);
            short[] frame = new short[inputRate / 50 * channels];
            short[] output = new short[resampler.GetMaxOutputLength(frame.Length)];
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(outputRate / 50 * channels, resampler.Process(frame, output));
            }
        }
    }

    [Theory]
    [MemberData(nameof(DifferentRatePairs))]
    public void ImpulsePeak_ArrivesAtTheLatency(int inputRate, int outputRate)
    {
        foreach (AudioResamplerQuality quality in new[] { AudioResamplerQuality.Standard, AudioResamplerQuality.LowLatency })
        {
            var resampler = new AudioResampler(inputRate, outputRate, 1, quality);
            short[] input = new short[inputRate / 10];
            input[0] = 30000;
            short[] output = new short[resampler.GetMaxOutputLength(input.Length)];
            int written = resampler.Process(input, output);
            int peak = 0;
            for (int i = 1; i < written; i++)
            {
                if (Math.Abs(output[i]) > Math.Abs(output[peak]))
                {
                    peak = i;
                }
            }

            double expected = resampler.Latency.TotalSeconds * outputRate;
            Assert.True(Math.Abs(peak - expected) <= 1, $"{inputRate}->{outputRate} {quality}: peak {peak}, latency {expected:F2} samples.");
        }
    }

    [Fact]
    public void Latency_MatchesTheFilterSpecification()
    {
        Assert.InRange(new AudioResampler(8000, 48000, 1).Latency.TotalMilliseconds, 10.5, 11.0);
        Assert.InRange(new AudioResampler(16000, 48000, 1).Latency.TotalMilliseconds, 5.2, 5.6);
        Assert.InRange(new AudioResampler(8000, 48000, 1, AudioResamplerQuality.LowLatency).Latency.TotalMilliseconds, 2.1, 2.9);
        Assert.Equal(TimeSpan.Zero, new AudioResampler(16000, 16000, 1).Latency);
    }

    [Fact]
    public void Stereo_KeepsChannelsIsolated()
    {
        short[] mono = Tone(8000, 1000, 20000, 8000);
        short[] stereo = new short[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            stereo[2 * i] = mono[i];
        }

        short[] output = ProcessInFrames(new AudioResampler(8000, 48000, 2), stereo, 2);
        double rightSquares = 0;
        for (int i = 1; i < output.Length; i += 2)
        {
            rightSquares += (double)output[i] * output[i];
        }

        double rightDbfs = 20 * Math.Log10(Math.Max(Math.Sqrt(rightSquares / (output.Length / 2)), 1e-9) / 32768);
        Assert.True(rightDbfs <= -90, $"Right channel at {rightDbfs:F1} dBFS.");
        Assert.True(Rms(Deinterleave(output, 2, 0)) > 10000);
    }

    [Fact]
    public void Reset_MakesTheResamplerEqualToAFreshOne()
    {
        short[] first = Noise(1600, seed: 3);
        short[] second = Noise(1600, seed: 4);
        var used = new AudioResampler(16000, 44100, 1);
        short[] scratch = new short[used.GetMaxOutputLength(first.Length)];
        _ = used.Process(first, scratch);
        used.Reset();

        var fresh = new AudioResampler(16000, 44100, 1);
        short[] expected = new short[fresh.GetMaxOutputLength(second.Length)];
        short[] actual = new short[expected.Length];
        int expectedLength = fresh.Process(second, expected);
        int actualLength = used.Process(second, actual);

        Assert.Equal(expected.AsSpan(0, expectedLength).ToArray(), actual.AsSpan(0, actualLength).ToArray());
    }

    [Fact]
    public void FullScaleSquare_ClampsInsteadOfWrapping()
    {
        // A 500 Hz full-scale square at 8 kHz: 8 samples high, 8 low.
        short[] input = new short[8000];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = (i / 8) % 2 == 0 ? short.MaxValue : short.MinValue;
        }

        var resampler = new AudioResampler(8000, 48000, 1);
        short[] output = ProcessInFrames(resampler, input, 1);
        int delay = (int)Math.Round(resampler.Latency.TotalSeconds * 48000);
        int clamped = 0;
        for (int i = 4800; i < output.Length; i++)
        {
            int inputIndex = (i - delay) / 6;
            int phaseInHalf = (i - delay) % 48;
            bool high = (inputIndex / 8) % 2 == 0;
            if (output[i] is short.MaxValue or short.MinValue)
            {
                clamped++;
            }

            // Away from the edges the output keeps the square's sign: clamping never wraps around.
            if (phaseInHalf is > 12 and < 36)
            {
                Assert.True(high ? output[i] > 16000 : output[i] < -16000, $"Sample {i} is {output[i]}.");
            }
        }

        Assert.True(clamped > 0, "The square's overshoot never reached full scale.");
    }

    [Fact]
    public void Flush_WritesTheDelayedTailAndResets()
    {
        var resampler = new AudioResampler(8000, 16000, 1);
        short[] input = Tone(8000, 440, 10000, 160);
        short[] output = new short[resampler.GetMaxOutputLength(input.Length)];
        int written = resampler.Process(input, output);
        short[] tail = new short[resampler.GetMaxOutputLength(160)];
        int flushed = resampler.Flush(tail);

        int delay = (int)Math.Round(resampler.Latency.TotalSeconds * 16000);
        Assert.Equal(320, written);
        Assert.InRange(flushed, delay, delay + 2);
        Assert.Contains(tail.Take(flushed), sample => Math.Abs(sample) > 1000);
        Assert.Equal(320, resampler.Process(input, output));
    }

    [Fact]
    public void ByteApi_MatchesTheSampleApi()
    {
        short[] input = Noise(960, seed: 5);
        byte[] bytes = new byte[input.Length * 2];
        Buffer.BlockCopy(input, 0, bytes, 0, bytes.Length);
        var samples = new AudioResampler(48000, 8000, 1);
        var raw = new AudioResampler(48000, 8000, 1);
        short[] expected = new short[samples.GetMaxOutputLength(input.Length)];
        byte[] actual = new byte[expected.Length * 2];

        int expectedLength = samples.Process(input, expected);
        int actualLength = raw.Process(bytes, actual);

        Assert.Equal(expectedLength * 2, actualLength);
        short[] decoded = new short[expectedLength];
        Buffer.BlockCopy(actual, 0, decoded, 0, actualLength);
        Assert.Equal(expected.AsSpan(0, expectedLength).ToArray(), decoded);
    }

    [Fact]
    public void Arguments_AreValidated()
    {
        Assert.False(AudioResampler.IsSupported(11025, 8000, 1));
        Assert.False(AudioResampler.IsSupported(8000, 16000, 3));
        Assert.True(AudioResampler.IsSupported(44100, 8000, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioResampler(22050, 8000, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioResampler(8000, 16000, 0));
        var resampler = new AudioResampler(8000, 16000, 2);
        Assert.Throws<ArgumentException>(() => resampler.Process(new short[3], new short[16]));
        Assert.Throws<ArgumentException>(() => resampler.Process(new short[320], new short[10]));
    }

    [Fact]
    public void RoundTrip_1kHzFrom8kTo48kAndBack_KeepsTheLevelWithinATenthOfADecibel()
    {
        short[] input = Tone(8000, 1000, 16000, 8000);
        short[] up = ProcessInFrames(new AudioResampler(8000, 48000, 1), input, 1);
        short[] down = ProcessInFrames(new AudioResampler(48000, 8000, 1), up, 1);
        double gain = 20 * Math.Log10(Rms(down.AsSpan(800, 6400)) / Rms(input.AsSpan(800, 6400)));
        Assert.True(Math.Abs(gain) <= 0.1, $"Round trip changed the level by {gain:F3} dB.");
    }

    [Fact]
    public void Process_DoesNotAllocateAfterWarmup()
    {
        var resampler = new AudioResampler(8000, 48000, 2);
        short[] input = Noise(320, seed: 9);
        short[] output = new short[resampler.GetMaxOutputLength(input.Length)];
        for (int i = 0; i < 100; i++)
        {
            _ = resampler.Process(input, output);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _ = resampler.Process(input, output);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    internal static short[] Tone(int sampleRate, double frequency, double amplitude, int samples)
    {
        short[] tone = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            tone[i] = (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * frequency * i / sampleRate));
        }

        return tone;
    }

    internal static short[] Noise(int samples, int seed)
    {
        var random = new Random(seed);
        short[] noise = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            noise[i] = (short)random.Next(-12000, 12000);
        }

        return noise;
    }

    internal static short[] ProcessInFrames(AudioResampler resampler, short[] input, int channels)
    {
        int frame = resampler.InputSampleRate / 50 * channels;
        var output = new List<short>(resampler.GetMaxOutputLength(input.Length));
        short[] scratch = new short[resampler.GetMaxOutputLength(frame)];
        for (int offset = 0; offset < input.Length; offset += frame)
        {
            int length = Math.Min(frame, input.Length - offset);
            int written = resampler.Process(input.AsSpan(offset, length), scratch);
            output.AddRange(scratch.AsSpan(0, written).ToArray());
        }

        return [.. output];
    }

    private static double MeasureGainDb(int inputRate, int outputRate, double frequency)
    {
        const double Amplitude = 10000;
        short[] input = Tone(inputRate, frequency, Amplitude, inputRate / 2);
        short[] output = ProcessInFrames(new AudioResampler(inputRate, outputRate, 1), input, 1);
        ReadOnlySpan<short> steady = output.AsSpan(outputRate / 20, outputRate * 2 / 5);
        return 20 * Math.Log10(HannAmplitude(steady, outputRate, frequency) / Amplitude);
    }

    /// <summary>Estimates a tone's amplitude with a Hann-windowed DFT at its exact frequency.</summary>
    private static double HannAmplitude(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double real = 0;
        double imaginary = 0;
        double windowSum = 0;
        int n = samples.Length;
        for (int i = 0; i < n; i++)
        {
            double window = 0.5 - (0.5 * Math.Cos(2 * Math.PI * i / (n - 1)));
            double angle = 2 * Math.PI * frequency * i / sampleRate;
            real += window * samples[i] * Math.Cos(angle);
            imaginary -= window * samples[i] * Math.Sin(angle);
            windowSum += window;
        }

        return 2 * Math.Sqrt((real * real) + (imaginary * imaginary)) / windowSum;
    }

    private static double Rms(ReadOnlySpan<short> samples)
    {
        double sum = 0;
        foreach (short sample in samples)
        {
            sum += (double)sample * sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }

    private static short[] Deinterleave(short[] samples, int channels, int channel)
    {
        short[] result = new short[samples.Length / channels];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = samples[(i * channels) + channel];
        }

        return result;
    }

    /// <summary>Returns the magnitude in dB of each bin up to Nyquist, with a 4-term Blackman-Harris window.</summary>
    private static double[] MagnitudeSpectrumDb(ReadOnlySpan<short> samples)
    {
        int n = samples.Length;
        var data = new Complex[n];
        for (int i = 0; i < n; i++)
        {
            double x = 2 * Math.PI * i / (n - 1);
            double window = 0.35875 - (0.48829 * Math.Cos(x)) + (0.14128 * Math.Cos(2 * x)) - (0.01168 * Math.Cos(3 * x));
            data[i] = new Complex(samples[i] * window, 0);
        }

        Fft(data);
        var magnitude = new double[n / 2];
        for (int i = 0; i < magnitude.Length; i++)
        {
            magnitude[i] = 20 * Math.Log10(Math.Max(data[i].Magnitude, 1e-12));
        }

        return magnitude;
    }

    /// <summary>In-place iterative radix-2 FFT; the length must be a power of two.</summary>
    private static void Fft(Complex[] data)
    {
        int n = data.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }

            j ^= bit;
            if (i < j)
            {
                (data[i], data[j]) = (data[j], data[i]);
            }
        }

        for (int length = 2; length <= n; length <<= 1)
        {
            double angle = -2 * Math.PI / length;
            var step = new Complex(Math.Cos(angle), Math.Sin(angle));
            for (int start = 0; start < n; start += length)
            {
                Complex twiddle = Complex.One;
                for (int k = 0; k < length / 2; k++)
                {
                    Complex even = data[start + k];
                    Complex odd = data[start + k + (length / 2)] * twiddle;
                    data[start + k] = even + odd;
                    data[start + k + (length / 2)] = even - odd;
                    twiddle *= step;
                }
            }
        }
    }
}
