#nullable enable

namespace HPD.Audio.Codecs.Tests.Allocation;

public sealed class ComfortNoiseGeneratorTests
{
    [Theory]
    [InlineData(8000, 20)]
    [InlineData(8000, 40)]
    [InlineData(8000, 60)]
    [InlineData(8000, 80)]
    [InlineData(16000, 35)]
    [InlineData(48000, 50)]
    public void WhiteNoise_IsAtTheSignaledLevelWithinOneDecibel(int sampleRate, int level)
    {
        var generator = new ComfortNoiseGenerator(sampleRate);
        generator.Update((byte)level, []);

        double dbov = MeasureDbov(generator, sampleRate * 3, skip: sampleRate / 50);

        Assert.InRange(dbov, -level - 1.0, -level + 1.0);
    }

    [Theory]
    [InlineData(30, new double[] { -0.9 })]
    [InlineData(40, new double[] { 0.7, -0.3 })]
    [InlineData(45, new double[] { -0.8, 0.5, -0.2, 0.1, -0.05, 0.02, 0.01, -0.01, 0.0, 0.0 })]
    [InlineData(55, new double[] { 0.6, 0.6, -0.4, 0.3, 0.2, -0.1, 0.05, 0.0, 0.0, 0.05, -0.02, 0.01 })]
    public void ShapedNoise_IsAtTheSignaledLevelWithinOneDecibel(int level, double[] reflection)
    {
        byte[] coefficients = reflection.Select(ComfortNoiseGenerator.QuantizeReflectionCoefficient).ToArray();
        var generator = new ComfortNoiseGenerator(8000);
        generator.Update((byte)level, coefficients);

        double dbov = MeasureDbov(generator, 8000 * 8, skip: 800);

        Assert.InRange(dbov, -level - 1.0, -level + 1.0);
        Assert.Equal(reflection.Length, generator.Order);
    }

    [Fact]
    public void NegativeFirstCoefficient_IsLowpass_AndPositiveIsHighpass()
    {
        // For y[n] = x[n] - k y[n-1] the ratio is 2 (1 + k): 2 for white noise, about 0.06 for k = -0.97
        // (energy near 0 Hz) and about 3.94 for k = +0.97 (energy near half the sample rate).
        double lowpass = HighToLowRatio(ComfortNoiseGenerator.QuantizeReflectionCoefficient(-0.97));
        double white = HighToLowRatio(null);
        double highpass = HighToLowRatio(ComfortNoiseGenerator.QuantizeReflectionCoefficient(0.97));

        Assert.InRange(white, 1.9, 2.1);
        Assert.True(lowpass < white / 10, $"lowpass {lowpass}, white {white}");
        Assert.True(highpass > white * 1.8, $"highpass {highpass}, white {white}");
    }

    [Fact]
    public void Silence_BeforeTheFirstUpdate_AndAfterReset()
    {
        var generator = new ComfortNoiseGenerator(8000);
        short[] pcm = Enumerable.Repeat((short)99, 160).ToArray();

        generator.Render(pcm);
        Assert.All(pcm, sample => Assert.Equal(0, sample));
        Assert.False(generator.IsActive);

        generator.Update(30, []);
        generator.Render(pcm);
        Assert.Contains(pcm, sample => sample != 0);

        generator.Reset();
        generator.Render(pcm);
        Assert.All(pcm, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void FirstUpdate_FadesInOverTenMilliseconds()
    {
        var generator = new ComfortNoiseGenerator(8000);
        generator.Update(20, []);
        short[] pcm = new short[160];
        generator.Render(pcm);

        double head = Rms(pcm.AsSpan(0, 10));
        double tail = Rms(pcm.AsSpan(80, 80));
        Assert.True(head < tail / 4, $"head {head}, tail {tail}");
        Assert.True(Math.Abs(pcm[0]) < 200);
    }

    [Fact]
    public void LevelChange_CrossfadesWithoutAJump()
    {
        var generator = new ComfortNoiseGenerator(8000);
        generator.Update(50, []);
        short[] warm = new short[800];
        generator.Render(warm);

        generator.Update(26, []);
        short[] pcm = new short[1600];
        generator.Render(pcm);

        // The first 1 ms is still close to the old level; after 10 ms it is the new level.
        double oldRms = ComfortNoiseGenerator.LevelToRms(50);
        double newRms = ComfortNoiseGenerator.LevelToRms(26);
        Assert.True(Rms(pcm.AsSpan(0, 8)) < oldRms * 4, "The new level started without a fade.");
        double settled = 20 * Math.Log10(Rms(pcm.AsSpan(80)) / newRms);
        Assert.InRange(settled, -1.0, 1.0);

        // Samples rise gradually through the fade: no step much larger than the new noise itself makes.
        int largestFadeStep = 0;
        for (int i = 1; i < 80; i++)
        {
            largestFadeStep = Math.Max(largestFadeStep, Math.Abs(pcm[i] - pcm[i - 1]));
        }

        int largestSettledStep = 0;
        for (int i = 81; i < pcm.Length; i++)
        {
            largestSettledStep = Math.Max(largestSettledStep, Math.Abs(pcm[i] - pcm[i - 1]));
        }

        Assert.True(largestFadeStep <= largestSettledStep, $"fade step {largestFadeStep}, settled step {largestSettledStep}");
    }

    [Fact]
    public void Output_IsDeterministicForASeed()
    {
        short[] a = Render(new ComfortNoiseGenerator(8000, seed: 1234));
        short[] b = Render(new ComfortNoiseGenerator(8000, seed: 1234));
        short[] c = Render(new ComfortNoiseGenerator(8000, seed: 4321));

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);

        static short[] Render(ComfortNoiseGenerator generator)
        {
            generator.Update(30, [0x20, 0xA0]);
            short[] pcm = new short[1000];
            generator.Render(pcm.AsSpan(0, 333));
            generator.Render(pcm.AsSpan(333));
            return pcm;
        }
    }

    [Fact]
    public void Multichannel_RepeatsTheSampleOnEveryChannel()
    {
        var generator = new ComfortNoiseGenerator(48000, channelCount: 2);
        generator.Update(30, []);
        short[] pcm = new short[960 * 2];

        generator.Render(pcm);

        for (int i = 0; i < pcm.Length; i += 2)
        {
            Assert.Equal(pcm[i], pcm[i + 1]);
        }

        Assert.Throws<ArgumentException>(() => generator.Render(new short[3]));
    }

    [Fact]
    public void ExtremeCoefficients_StayStable()
    {
        var generator = new ComfortNoiseGenerator(8000);
        generator.Update(40, [255, 0, 255, 0, 255, 0]);
        short[] pcm = new short[8000 * 4];

        generator.Render(pcm);

        // Coefficients of +-1 are clamped to +-0.995, so the filter stays stable: the output is finite,
        // never above the signaled level, and never clipped (its poles are so close to the unit circle
        // that it takes far longer than 4 s to build up to the level).
        double rms = Rms(pcm.AsSpan(8000));
        Assert.True(rms > 0);
        Assert.True(20 * Math.Log10(rms / ComfortNoiseGenerator.FullScaleRms) <= -40 + 1);
        Assert.DoesNotContain(pcm, sample => sample is short.MaxValue or short.MinValue);
    }

    [Fact]
    public void Quantization_FollowsRfc3389Section3_2()
    {
        // k_i(N_i) = 258 (N_i - 127) / 32768 for N_i = 0...254; N = 255 is reserved.
        Assert.Equal(0.0, ComfortNoiseGenerator.DequantizeReflectionCoefficient(127));
        Assert.Equal(-258.0 * 127 / 32768, ComfortNoiseGenerator.DequantizeReflectionCoefficient(0));
        Assert.Equal(258.0 * 127 / 32768, ComfortNoiseGenerator.DequantizeReflectionCoefficient(254));
        Assert.Equal(258.0 / 32768, ComfortNoiseGenerator.DequantizeReflectionCoefficient(128));
        Assert.Equal(32766.0 / 32768, ComfortNoiseGenerator.DequantizeReflectionCoefficient(254));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComfortNoiseGenerator.DequantizeReflectionCoefficient(255));
        Assert.Equal(127, ComfortNoiseGenerator.QuantizeReflectionCoefficient(0));
        Assert.Equal(63, ComfortNoiseGenerator.QuantizeReflectionCoefficient(-0.5));
        Assert.Equal(191, ComfortNoiseGenerator.QuantizeReflectionCoefficient(0.5));
        Assert.Equal(0, ComfortNoiseGenerator.QuantizeReflectionCoefficient(-2));
        Assert.Equal(254, ComfortNoiseGenerator.QuantizeReflectionCoefficient(2));
        Assert.Equal(254, ComfortNoiseGenerator.QuantizeReflectionCoefficient(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComfortNoiseGenerator.QuantizeReflectionCoefficient(double.NaN));
        for (int value = 0; value < 255; value++)
        {
            Assert.Equal(value, ComfortNoiseGenerator.QuantizeReflectionCoefficient(ComfortNoiseGenerator.DequantizeReflectionCoefficient((byte)value)));
        }
    }

    [Fact]
    public void ReservedIndex_EndsTheModel()
    {
        byte[] reflection = [ComfortNoiseGenerator.QuantizeReflectionCoefficient(-0.9), ComfortNoiseGenerator.ReservedReflectionIndex, 200];
        var generator = new ComfortNoiseGenerator(8000);
        var firstOrder = new ComfortNoiseGenerator(8000);

        generator.Update(40, reflection);
        firstOrder.Update(40, reflection.AsSpan(0, 1));

        Assert.Equal(1, generator.Order);
        short[] withReserved = new short[1600];
        short[] expected = new short[1600];
        generator.Render(withReserved);
        firstOrder.Render(expected);
        Assert.Equal(expected, withReserved);

        generator.Update(40, [ComfortNoiseGenerator.ReservedReflectionIndex]);
        Assert.Equal(0, generator.Order);
    }

    [Fact]
    public void Constructor_ValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ComfortNoiseGenerator(4000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ComfortNoiseGenerator(8000, channelCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ComfortNoiseGenerator(8000, channelCount: 9));
    }

    [Fact]
    public void UpdateAndRender_DoNotAllocate()
    {
        var generator = new ComfortNoiseGenerator(16000, channelCount: 2);
        byte[] coefficients = [0x20, 0xA0, 0x70, 0x90, 0x60, 0x88, 0x77, 0x80, 0x7F, 0x81];
        short[] pcm = new short[320 * 2];
        generator.Update(40, coefficients);
        generator.Render(pcm);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int frame = 0; frame < 500; frame++)
        {
            if (frame % 50 == 0)
            {
                generator.Update((byte)(30 + (frame / 50)), coefficients.AsSpan(0, frame % 11));
            }

            generator.Render(pcm);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static double MeasureDbov(ComfortNoiseGenerator generator, int samples, int skip)
    {
        short[] pcm = new short[samples];
        generator.Render(pcm);
        return 20 * Math.Log10(Rms(pcm.AsSpan(skip)) / ComfortNoiseGenerator.FullScaleRms);
    }

    // Power of the first difference (high frequencies) over the power of the signal.
    private static double HighToLowRatio(byte? coefficient)
    {
        var generator = new ComfortNoiseGenerator(8000);
        generator.Update(30, coefficient is { } value ? [value] : []);
        short[] pcm = new short[16000];
        generator.Render(pcm);
        double difference = 0;
        double sum = 0;
        for (int i = 801; i < pcm.Length; i++)
        {
            double d = pcm[i] - (double)pcm[i - 1];
            difference += d * d;
            sum += pcm[i] * (double)pcm[i];
        }

        return difference / sum;
    }

    private static double Rms(ReadOnlySpan<short> samples)
    {
        double sum = 0;
        foreach (short sample in samples)
        {
            sum += sample * (double)sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }
}
