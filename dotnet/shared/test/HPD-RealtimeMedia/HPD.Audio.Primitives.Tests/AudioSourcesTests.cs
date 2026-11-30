using HPD.Audio.Primitives;

namespace HPD.Audio.Primitives.Tests;

public sealed class AudioSourcesTests
{
    private static AudioFormat Format(int sampleRate, int channels = 1) =>
        new() { SampleRate = sampleRate, ChannelCount = channels, SampleFormat = AudioSampleFormat.Pcm16 };

    [Theory]
    [InlineData(8000, 1000.0)]
    [InlineData(16000, 440.0)]
    [InlineData(48000, 1234.5)]
    public async Task Tone_HasRequestedFrequencyAndLevel(int sampleRate, double frequency)
    {
        await using IAudioSource tone = AudioSources.Tone(frequency, Format(sampleRate), TimeSpan.FromSeconds(2), levelDbfs: -12);
        (short[] samples, _) = await AudioRead.AllAsync(tone);

        double expectedPeak = short.MaxValue * Math.Pow(10, -12 / 20.0);
        Assert.InRange(samples.Max(sample => (double)sample), expectedPeak - 2, expectedPeak + 1);
        Assert.InRange(samples.Min(sample => (double)sample), -expectedPeak - 1, -expectedPeak + 2);

        // Goertzel at the tone frequency recovers its amplitude, and a neighboring frequency finds almost nothing.
        Assert.InRange(GoertzelAmplitude(samples, sampleRate, frequency), expectedPeak * 0.99, expectedPeak * 1.01);
        Assert.True(GoertzelAmplitude(samples, sampleRate, frequency * 1.25) < expectedPeak * 0.01);

        // Zero crossings: two per cycle.
        int crossings = 0;
        for (int i = 1; i < samples.Length; i++)
        {
            if ((samples[i - 1] < 0) != (samples[i] < 0))
            {
                crossings++;
            }
        }

        Assert.InRange(crossings / 2.0 / 2.0, frequency - 1, frequency + 1);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-6.0)]
    [InlineData(-40.0)]
    public async Task Tone_PeakMatchesLevel(double levelDbfs)
    {
        await using IAudioSource tone = AudioSources.Tone(1000, Format(8000), TimeSpan.FromSeconds(1), levelDbfs);
        (short[] samples, _) = await AudioRead.AllAsync(tone);

        double expectedPeak = short.MaxValue * Math.Pow(10, levelDbfs / 20);
        Assert.InRange(samples.Max(sample => (double)sample), expectedPeak - 2, expectedPeak + 1);
        Assert.True(samples.Max() <= short.MaxValue);
        Assert.True(samples.Min() >= -short.MaxValue);
    }

    [Fact]
    public void Tone_PhaseIsContinuousAcrossFrames()
    {
        // 440 Hz at 8 kHz is not a whole number of cycles per 20 ms frame, so a phase reset shows.
        const int rate = 8000;
        const double frequency = 440;
        IAudioSource tone = AudioSources.Tone(frequency, Format(rate), TimeSpan.FromSeconds(10), levelDbfs: -6);
        (short[] samples, List<int> lengths) = AudioRead.AllSync(tone);

        Assert.Equal(500, lengths.Count);
        double amplitude = short.MaxValue * Math.Pow(10, -6 / 20.0);
        for (int n = 0; n < samples.Length; n++)
        {
            double expected = amplitude * Math.Sin(2 * Math.PI * frequency * n / rate);
            Assert.True(Math.Abs(samples[n] - expected) <= 1.5, $"Sample {n} is {samples[n]}, expected {expected:F1}.");
        }
    }

    [Theory]
    [InlineData(8000, 1, 1000, 8000, 160)]
    [InlineData(8000, 1, 30, 240, 160)]
    [InlineData(48000, 2, 1000, 48000, 960)]
    [InlineData(44100, 2, 250, 11025, 882)]
    public async Task Tone_DurationIsExactInSamples(int rate, int channels, int milliseconds, int expectedSamples, int fullFrame)
    {
        await using IAudioSource tone = AudioSources.Tone(300, Format(rate, channels), TimeSpan.FromMilliseconds(milliseconds));
        (short[] samples, List<int> lengths) = await AudioRead.AllAsync(tone);

        Assert.Equal(expectedSamples * channels, samples.Length);
        Assert.Equal(expectedSamples, lengths.Sum());
        Assert.All(lengths.Take(lengths.Count - 1), length => Assert.Equal(fullFrame, length));
        Assert.Equal(AudioSourceState.Completed, tone.State);
    }

    [Fact]
    public void Tone_RateNotAMultipleOf50_KeepsFramesOnThe20MsGrid()
    {
        // 11025 Hz has 220.5 samples per 20 ms: frames alternate 220 and 221.
        IAudioSource tone = AudioSources.Tone(500, Format(11025), TimeSpan.FromSeconds(1));
        (_, List<int> lengths) = AudioRead.AllSync(tone);

        Assert.Equal(50, lengths.Count);
        Assert.Equal(11025, lengths.Sum());
        Assert.All(lengths, length => Assert.InRange(length, 220, 221));
    }

    [Fact]
    public void Tone_WritesTheSameSampleOnEveryChannel()
    {
        IAudioSource tone = AudioSources.Tone(700, Format(16000, channels: 6), TimeSpan.FromMilliseconds(100));
        (short[] samples, _) = AudioRead.AllSync(tone);

        Assert.Equal(1600 * 6, samples.Length);
        for (int frame = 0; frame < 1600; frame++)
        {
            for (int channel = 1; channel < 6; channel++)
            {
                Assert.Equal(samples[frame * 6], samples[(frame * 6) + channel]);
            }
        }

        Assert.Contains(samples, sample => sample != 0);
    }

    [Fact]
    public async Task Tone_WithoutDuration_PlaysUntilDisposed()
    {
        IAudioSource tone = AudioSources.Tone(1000, Format(8000));
        for (int i = 0; i < 5000; i++)
        {
            Assert.True(tone.TryRead(out AudioFrame frame));
            Assert.Equal(160, frame.SamplesPerChannel);
        }

        Assert.Equal(AudioSourceState.Open, tone.State);
        await tone.DisposeAsync();

        Assert.Equal(AudioSourceState.Disposed, tone.State);
        Assert.False(tone.TryRead(out _));
        AudioSourceException error = await Assert.ThrowsAsync<AudioSourceException>(async () => await tone.ReadAsync());
        Assert.Equal(AudioStreamErrorKind.Disposed, error.Kind);
        await tone.DisposeAsync();
    }

    [Fact]
    public void Tone_RejectsInvalidArguments()
    {
        AudioFormat format = Format(8000);
        Assert.Throws<ArgumentOutOfRangeException>("frequencyHz", () => AudioSources.Tone(0, format));
        Assert.Throws<ArgumentOutOfRangeException>("frequencyHz", () => AudioSources.Tone(-100, format));
        Assert.Throws<ArgumentOutOfRangeException>("frequencyHz", () => AudioSources.Tone(4000, format));
        Assert.Throws<ArgumentOutOfRangeException>("frequencyHz", () => AudioSources.Tone(5000, format));
        Assert.Throws<ArgumentOutOfRangeException>("frequencyHz", () => AudioSources.Tone(double.NaN, format));
        Assert.Throws<ArgumentOutOfRangeException>("frequencyHz", () => AudioSources.Tone(double.PositiveInfinity, format));
        Assert.Throws<ArgumentOutOfRangeException>("levelDbfs", () => AudioSources.Tone(1000, format, levelDbfs: 0.5));
        Assert.Throws<ArgumentOutOfRangeException>("levelDbfs", () => AudioSources.Tone(1000, format, levelDbfs: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>("levelDbfs", () => AudioSources.Tone(1000, format, levelDbfs: double.NegativeInfinity));
        Assert.Throws<ArgumentOutOfRangeException>("duration", () => AudioSources.Tone(1000, format, TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentException>("format", () => AudioSources.Tone(1000, Format(8000, channels: 0)));
        Assert.Throws<ArgumentException>("format", () => AudioSources.Tone(1000, Format(0)));
        Assert.Throws<ArgumentException>("format", () => AudioSources.Tone(1000, new AudioFormat { SampleRate = 8000, ChannelCount = 1, SampleFormat = 0 }));
        Assert.Throws<ArgumentException>("format", () => AudioSources.Tone(1000, Format(8000, channels: int.MaxValue)));
        Assert.NotNull(AudioSources.Tone(3999.9, format));
    }

    [Theory]
    [InlineData(8000, 1, 1000, 8000)]
    [InlineData(48000, 2, 30, 1440)]
    [InlineData(22050, 1, 1001, 22072)]
    public async Task Silence_IsAllZerosWithExactLength(int rate, int channels, int milliseconds, int expectedSamples)
    {
        await using IAudioSource silence = AudioSources.Silence(Format(rate, channels), TimeSpan.FromMilliseconds(milliseconds));
        Assert.Equal(AudioSourceState.Open, silence.State);
        (short[] samples, List<int> lengths) = await AudioRead.AllAsync(silence);

        Assert.Equal(expectedSamples * channels, samples.Length);
        Assert.Equal(expectedSamples, lengths.Sum());
        Assert.All(samples, sample => Assert.Equal(0, sample));
        Assert.Equal(AudioSourceState.Completed, silence.State);
        Assert.False((await silence.ReadAsync()).HasFrame);
    }

    [Fact]
    public async Task Silence_AfterAnotherRenterDirtiedThePool_IsStillZero()
    {
        // The buffer comes from the shared pool, which hands back arrays with old contents.
        byte[] dirty = System.Buffers.ArrayPool<byte>.Shared.Rent(320);
        dirty.AsSpan().Fill(0x7F);
        System.Buffers.ArrayPool<byte>.Shared.Return(dirty);

        await using IAudioSource silence = AudioSources.Silence(Format(8000), TimeSpan.FromMilliseconds(40));
        (short[] samples, _) = AudioRead.AllSync(silence);
        Assert.Equal(320, samples.Length);
        Assert.All(samples, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public async Task Silence_WithZeroDuration_CompletesAtOnce()
    {
        await using IAudioSource silence = AudioSources.Silence(Format(8000), TimeSpan.Zero);
        Assert.Equal(AudioSourceState.Completed, silence.State);
        Assert.False(silence.TryRead(out _));
        Assert.False((await silence.ReadAsync()).HasFrame);
    }

    [Fact]
    public void Silence_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>("duration", () => AudioSources.Silence(Format(8000), TimeSpan.FromTicks(-1)));
        Assert.Throws<ArgumentException>("format", () => AudioSources.Silence(Format(-8000), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Sources_ReadAsync_HonorsCancellation()
    {
        await using IAudioSource tone = AudioSources.Tone(1000, Format(8000));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await tone.ReadAsync(cts.Token));
    }

    [Fact]
    public void Sources_DeclareFixedFormat()
    {
        AudioFormat format = Format(16000, 2);
        IAudioSource tone = AudioSources.Tone(1000, format);
        IAudioSource silence = AudioSources.Silence(format, TimeSpan.FromSeconds(1));
        Assert.False(tone.CanChangeFormat);
        Assert.False(silence.CanChangeFormat);
        Assert.Equal(16000, tone.Format.SampleRate);
        Assert.Equal(2, silence.Format.ChannelCount);
    }

    [Fact]
    public async Task Sources_SteadyStateReading_DoesNotAllocate()
    {
        IAudioSource tone = AudioSources.Tone(1000, Format(48000, 2));
        IAudioSource silence = AudioSources.Silence(Format(48000, 2), TimeSpan.FromHours(1));
        for (int i = 0; i < 10; i++)
        {
            tone.TryRead(out _);
            await tone.ReadAsync();
            silence.TryRead(out _);
            await silence.ReadAsync();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
        {
            tone.TryRead(out _);
            AudioRead.Synchronously(tone.ReadAsync());
            silence.TryRead(out _);
            AudioRead.Synchronously(silence.ReadAsync());
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        await tone.DisposeAsync();
        await silence.DisposeAsync();
    }

    private static double GoertzelAmplitude(short[] samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0, beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        double power = (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
        return 2 * Math.Sqrt(Math.Max(0, power)) / samples.Length;
    }
}
