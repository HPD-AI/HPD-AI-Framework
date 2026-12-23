#nullable enable

using HPD.Audio.Codecs;
using static HPD.Calls.Tests.DtmfTestSignals;

namespace HPD.Calls.Tests;

public sealed class DtmfToneGeneratorTests
{
    private static readonly int[] DtmfFrequencies = [697, 770, 852, 941, 1209, 1336, 1477, 1633];

    [Theory]
    [InlineData(DtmfDigit.One, 697, 1209)]
    [InlineData(DtmfDigit.Two, 697, 1336)]
    [InlineData(DtmfDigit.Three, 697, 1477)]
    [InlineData(DtmfDigit.A, 697, 1633)]
    [InlineData(DtmfDigit.Four, 770, 1209)]
    [InlineData(DtmfDigit.Five, 770, 1336)]
    [InlineData(DtmfDigit.Six, 770, 1477)]
    [InlineData(DtmfDigit.B, 770, 1633)]
    [InlineData(DtmfDigit.Seven, 852, 1209)]
    [InlineData(DtmfDigit.Eight, 852, 1336)]
    [InlineData(DtmfDigit.Nine, 852, 1477)]
    [InlineData(DtmfDigit.C, 852, 1633)]
    [InlineData(DtmfDigit.Star, 941, 1209)]
    [InlineData(DtmfDigit.Zero, 941, 1336)]
    [InlineData(DtmfDigit.Pound, 941, 1477)]
    [InlineData(DtmfDigit.D, 941, 1633)]
    public void Frequencies_FollowQ23(DtmfDigit digit, int low, int high)
    {
        Assert.Equal((low, high), DtmfToneGenerator.GetFrequencies(digit));
    }

    [Fact]
    public void GetFrequencies_RejectsUndefinedValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DtmfToneGenerator.GetFrequencies((DtmfDigit)16));
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(48000)]
    public void EveryDigit_IsPure_AndAtItsLevelWithinHalfADecibel(int sampleRate)
    {
        foreach (DtmfDigit digit in AllDigits)
        {
            short[] steady = SteadyTone(sampleRate, digit);
            (int low, int high) = DtmfToneGenerator.GetFrequencies(digit);
            double lowAmplitude = Amplitude(steady, sampleRate, low);
            double highAmplitude = Amplitude(steady, sampleRate, high);

            Assert.InRange(PeakToDbm0(lowAmplitude), -9.5, -8.5);
            Assert.InRange(PeakToDbm0(highAmplitude), -7.5, -6.5);

            // Every other DTMF frequency and both second harmonics are at least 40 dB below the weaker tone.
            double floor = lowAmplitude * 0.01;
            foreach (int other in DtmfFrequencies.Where(f => f != low && f != high).Concat([2 * low, 2 * high]).Where(f => f < sampleRate / 2))
            {
                double amplitude = Amplitude(steady, sampleRate, other);
                Assert.True(amplitude < floor, $"{digit} at {sampleRate} Hz: {other} Hz is {20 * Math.Log10(amplitude / lowAmplitude):F1} dB re the low tone.");
            }
        }
    }

    [Theory]
    [InlineData(AudioEncoding.Pcmu)]
    [InlineData(AudioEncoding.Pcma)]
    public void LevelsSurviveG711WithinHalfADecibel(AudioEncoding encoding)
    {
        foreach (DtmfDigit digit in AllDigits)
        {
            short[] steady = ThroughG711(SteadyTone(8000, digit), encoding);
            (int low, int high) = DtmfToneGenerator.GetFrequencies(digit);

            Assert.InRange(PeakToDbm0(Amplitude(steady, 8000, low)), -9.5, -8.5);
            Assert.InRange(PeakToDbm0(Amplitude(steady, 8000, high)), -7.5, -6.5);
        }
    }

    [Fact]
    public void DefaultPeaks_MatchTheG711OverloadPoint()
    {
        // -9 dBm0 and -7 dBm0 from a +3.17 dBm0 sine peaking at 32,124.
        var generator = new DtmfToneGenerator(8000, options: new DtmfToneOptions { Ramp = TimeSpan.Zero });
        generator.Enqueue(DtmfDigit.D, TimeSpan.FromSeconds(1));
        short[] pcm = new short[8000];
        generator.Render(pcm);

        int peak = pcm.Max(sample => Math.Abs((int)sample));
        Assert.InRange(peak, 7913 + 9962 - 40, 7913 + 9962 + 2);
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(48000)]
    public void Tones_StartAndStopWithoutClicks(int sampleRate)
    {
        var generator = new DtmfToneGenerator(sampleRate);
        generator.Enqueue(DtmfDigit.Pound, TimeSpan.FromMilliseconds(100));
        generator.Enqueue(DtmfDigit.D, TimeSpan.FromMilliseconds(100));
        short[] pcm = new short[sampleRate * 3 / 10];
        int frames = generator.Render(pcm);

        int tone = sampleRate / 10;
        int gap = sampleRate / 20;
        Assert.Equal((tone + gap) * 2, frames);
        int ramp = sampleRate / 500;

        // The steady part's largest step bounds every step, the edges included.
        int steadyStep = LargestStep(pcm.AsSpan(ramp, tone - (2 * ramp)));
        Assert.True(LargestStep(pcm.AsSpan(0, ramp + 1)) <= steadyStep);
        Assert.True(LargestStep(pcm.AsSpan(tone - ramp - 1, ramp + 2)) <= steadyStep);
        Assert.True(LargestStep(pcm.AsSpan(tone + gap - 1, ramp + 2)) <= steadyStep * 1.1);

        // The ramp begins and ends near zero, and the gap is silent.
        Assert.True(Math.Abs((int)pcm[0]) < 50);
        Assert.True(Math.Abs((int)pcm[tone - 1]) < 1500);
        Assert.All(pcm.AsSpan(tone, gap).ToArray(), sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void Output_DoesNotDependOnTheBufferSize()
    {
        short[] whole = RenderAll(new DtmfToneGenerator(16000), 16000 * 4);
        var chunked = new DtmfToneGenerator(16000);
        Enqueue(chunked);
        var pieces = new List<short>();
        short[] buffer = new short[137];
        int frames;
        while ((frames = chunked.Render(buffer)) > 0)
        {
            pieces.AddRange(buffer.AsSpan(0, frames).ToArray());
        }

        Assert.Equal(whole, pieces.ToArray());

        static short[] RenderAll(DtmfToneGenerator generator, int capacity)
        {
            Enqueue(generator);
            short[] pcm = new short[capacity];
            int written = generator.Render(pcm);
            return pcm.AsSpan(0, written).ToArray();
        }

        static void Enqueue(DtmfToneGenerator generator)
        {
            generator.Enqueue(DtmfDigit.One, TimeSpan.FromMilliseconds(73));
            generator.Enqueue(DtmfDigit.Nine, TimeSpan.FromMilliseconds(120));
            generator.Enqueue(DtmfDigit.Star, TimeSpan.FromMilliseconds(41));
        }
    }

    [Fact]
    public void Multichannel_RepeatsEachSampleOnEveryChannel()
    {
        var mono = new DtmfToneGenerator(48000);
        var stereo = new DtmfToneGenerator(48000, channelCount: 2);
        mono.Enqueue(DtmfDigit.Five, TimeSpan.FromMilliseconds(60));
        stereo.Enqueue(DtmfDigit.Five, TimeSpan.FromMilliseconds(60));
        short[] left = new short[48000 / 5];
        short[] interleaved = new short[left.Length * 2];

        int monoFrames = mono.Render(left);
        int stereoFrames = stereo.Render(interleaved);

        Assert.Equal(monoFrames, stereoFrames);
        for (int i = 0; i < monoFrames; i++)
        {
            Assert.Equal(left[i], interleaved[2 * i]);
            Assert.Equal(left[i], interleaved[(2 * i) + 1]);
        }

        Assert.Throws<ArgumentException>(() => stereo.Render(new short[3]));
    }

    [Fact]
    public void Queue_ReportsActivityAndStopsWhenEmpty()
    {
        var generator = new DtmfToneGenerator(8000, options: new DtmfToneOptions { Gap = TimeSpan.FromMilliseconds(20) });
        short[] pcm = new short[160];
        Assert.False(generator.IsActive);
        Assert.Equal(0, generator.Render(pcm));

        for (int i = 0; i < 40; i++)
        {
            generator.Enqueue(DtmfDigit.Zero, TimeSpan.FromMilliseconds(40));
        }

        Assert.True(generator.IsActive);
        Assert.Equal(40, generator.PendingDigits);
        int total = 0;
        int frames;
        while ((frames = generator.Render(pcm)) > 0)
        {
            total += frames;
        }

        Assert.Equal(40 * (320 + 160), total);
        Assert.False(generator.IsActive);

        generator.Enqueue(DtmfDigit.One, TimeSpan.FromMilliseconds(100));
        generator.Render(pcm.AsSpan(0, 10));
        generator.Clear();
        Assert.False(generator.IsActive);
        Assert.Equal(0, generator.Render(pcm));
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneGenerator(4000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneGenerator(8000, channelCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneGenerator(8000, options: new DtmfToneOptions { LowGroupDbm0 = 4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneGenerator(8000, options: new DtmfToneOptions { Ramp = TimeSpan.FromMilliseconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneGenerator(8000, options: new DtmfToneOptions { Gap = TimeSpan.FromSeconds(11) }));
        Assert.Throws<ArgumentException>(() => new DtmfToneGenerator(8000, options: new DtmfToneOptions { LowGroupDbm0 = 3, HighGroupDbm0 = 3 }));
        var generator = new DtmfToneGenerator(8000);
        Assert.Throws<ArgumentOutOfRangeException>(() => generator.Enqueue(DtmfDigit.One, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => generator.Enqueue((DtmfDigit)20, TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public void Render_DoesNotAllocate()
    {
        var generator = new DtmfToneGenerator(48000, channelCount: 2);
        short[] pcm = new short[960 * 2];

        // The first drain warms the code up. After it, the calling thread's counter still jumps by a few kilobytes now and
        // then, once, for reasons of the runtime's own; rendering that allocated would show in every drain. So the smallest
        // of several drains is judged.
        long allocated = long.MaxValue;
        for (int window = 0; window <= 5; window++)
        {
            for (int i = 0; i < 16; i++)
            {
                generator.Enqueue(AllDigits[i], TimeSpan.FromMilliseconds(80));
            }

            generator.Render(pcm);
            long before = GC.GetAllocatedBytesForCurrentThread();
            while (generator.Render(pcm) > 0)
            {
            }

            if (window > 0)
            {
                allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
            }
        }

        Assert.Equal(0, allocated);
    }

    private static short[] SteadyTone(int sampleRate, DtmfDigit digit)
    {
        var generator = new DtmfToneGenerator(sampleRate);
        generator.Enqueue(digit, TimeSpan.FromMilliseconds(500));
        short[] pcm = new short[sampleRate / 2];
        generator.Render(pcm);
        int skip = sampleRate / 100;
        return pcm.AsSpan(skip, pcm.Length - (2 * skip)).ToArray();
    }

    private static int LargestStep(ReadOnlySpan<short> samples)
    {
        int largest = 0;
        for (int i = 1; i < samples.Length; i++)
        {
            largest = Math.Max(largest, Math.Abs(samples[i] - samples[i - 1]));
        }

        return largest;
    }
}
