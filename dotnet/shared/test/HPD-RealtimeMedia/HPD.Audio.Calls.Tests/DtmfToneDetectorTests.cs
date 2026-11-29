#nullable enable

using HPD.Audio.Codecs;
using static HPD.Audio.Calls.Tests.DtmfTestSignals;

namespace HPD.Audio.Calls.Tests;

public sealed class DtmfToneDetectorTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(8000, AudioEncoding.Pcmu)]
    [InlineData(8000, AudioEncoding.Pcma)]
    [InlineData(16000, AudioEncoding.Pcmu)]
    [InlineData(16000, AudioEncoding.Pcma)]
    [InlineData(48000, AudioEncoding.Pcmu)]
    [InlineData(48000, AudioEncoding.Pcma)]
    public void GeneratorThroughG711_DetectsAll16KeysInOrder(int sampleRate, AudioEncoding encoding)
    {
        var generator = new DtmfToneGenerator(sampleRate, options: new DtmfToneOptions { Gap = TimeSpan.FromMilliseconds(60) });
        int lead = sampleRate / 10;
        foreach (DtmfDigit digit in AllDigits)
        {
            generator.Enqueue(digit, TimeSpan.FromMilliseconds(80));
        }

        short[] pcm = new short[lead + (16 * sampleRate * 140 / 1000) + lead];
        generator.Render(pcm.AsSpan(lead));
        short[] line = ThroughG711(pcm, encoding);

        List<DtmfEvent> events = Detect(new DtmfToneDetector(sampleRate), line, Epoch, chunk: sampleRate / 50);

        Assert.Equal(AllDigits, events.Select(e => e.Digit));
        for (int i = 0; i < events.Count; i++)
        {
            DtmfEvent e = events[i];
            Assert.Equal(DtmfSource.InBand, e.Source);
            DateTimeOffset expectedStart = Epoch + TimeSpan.FromMilliseconds(100 + (140 * i));
            Assert.InRange((e.StartedAt - expectedStart).TotalMilliseconds, -10, 15);
            Assert.NotNull(e.Duration);
            Assert.InRange(e.Duration!.Value.TotalMilliseconds, 60, 90);
        }
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void FrequencyDeviationOfOneAndAHalfPercent_IsAccepted(int sampleRate)
    {
        foreach (double lowFactor in new[] { 0.985, 1.0, 1.015 })
        {
            foreach (double highFactor in new[] { 0.985, 1.0, 1.015 })
            {
                foreach (DtmfDigit digit in AllDigits)
                {
                    (int low, int high) = DtmfToneGenerator.GetFrequencies(digit);
                    DtmfEvent[] events = DetectTone(sampleRate, low * lowFactor, high * highFactor, -9, -7, 60);
                    Assert.True(events.Length == 1 && events[0].Digit == digit, $"{digit} at x{lowFactor}/x{highFactor}, {sampleRate} Hz: {events.Length} events");
                }
            }
        }
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(48000)]
    public void FrequencyDeviationOfThreeAndAHalfPercent_IsRejected(int sampleRate)
    {
        foreach (DtmfDigit digit in AllDigits)
        {
            (int low, int high) = DtmfToneGenerator.GetFrequencies(digit);
            foreach ((double lowFactor, double highFactor) in new[] { (0.965, 1.0), (1.035, 1.0), (1.0, 0.965), (1.0, 1.035), (1.035, 1.035), (0.965, 0.965) })
            {
                DtmfEvent[] events = DetectTone(sampleRate, low * lowFactor, high * highFactor, -9, -7, 100);
                Assert.True(events.Length == 0, $"{digit} at x{lowFactor}/x{highFactor}, {sampleRate} Hz detected as {string.Join(",", events.Select(e => e.Digit))}");
            }
        }
    }

    [Theory]
    [InlineData(-9.0, -7.0, true)]   // the generator's own +2 dB
    [InlineData(-5.0, -12.5, true)]  // high 7.5 dB below low
    [InlineData(-5.0, -14.0, false)] // high 9 dB below low: beyond the 8 dB twist
    [InlineData(-12.0, -8.5, true)]  // high 3.5 dB above low
    [InlineData(-12.0, -7.0, false)] // high 5 dB above low: beyond the 4 dB reverse twist
    public void Twist_IsLimited(double lowDbm0, double highDbm0, bool accepted)
    {
        foreach (DtmfDigit digit in AllDigits)
        {
            (int low, int high) = DtmfToneGenerator.GetFrequencies(digit);
            DtmfEvent[] events = DetectTone(8000, low, high, lowDbm0, highDbm0, 80);
            Assert.Equal(accepted ? 1 : 0, events.Length);
        }
    }

    [Fact]
    public void Twist_FollowsTheOptions()
    {
        var options = new DtmfDetectorOptions { MaxTwistDb = 12, MaxReverseTwistDb = 1 };

        Assert.Single(DetectTone(8000, 852, 1477, -5, -16, 80, options));
        Assert.Empty(DetectTone(8000, 852, 1477, -9, -7, 80, options));
    }

    [Fact]
    public void MinimumLevel_IsPerTone()
    {
        Assert.Single(DetectTone(8000, 770, 1336, -29, -28, 80));
        Assert.Empty(DetectTone(8000, 770, 1336, -32, -28, 80));
        Assert.Empty(DetectTone(8000, 770, 1336, -29, -32, 80));
        Assert.Single(DetectTone(8000, 770, 1336, -38, -37, 80, new DtmfDetectorOptions { MinLevelDbm0 = -40 }));
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(48000)]
    public void FortyMillisecondTones_AreAccepted_AndTwentyMillisecondTonesRejected_AtEveryAlignment(int sampleRate)
    {
        for (int offset = 0; offset < 10; offset++)
        {
            Assert.Single(DetectTone(sampleRate, 941, 1477, -9, -7, 40, leadMilliseconds: 50 + offset));
            Assert.Empty(DetectTone(sampleRate, 941, 1477, -9, -7, 20, leadMilliseconds: 50 + offset));
        }
    }

    [Fact]
    public void PauseOfFortyMilliseconds_SeparatesRepeatedDigits()
    {
        double[] signal = Concat(
            Silence(8000, 50),
            DualTone(8000, 770, 1336, -9, -7, 60),
            Silence(8000, 40),
            DualTone(8000, 770, 1336, -9, -7, 60),
            Silence(8000, 100));

        List<DtmfEvent> events = Detect(new DtmfToneDetector(8000), ToPcm(signal), Epoch);

        Assert.Equal([DtmfDigit.Five, DtmfDigit.Five], events.Select(e => e.Digit));
    }

    [Fact]
    public void DropoutOfTenMilliseconds_IsBridged()
    {
        double[] signal = Concat(
            Silence(8000, 50),
            DualTone(8000, 770, 1336, -9, -7, 80),
            Silence(8000, 10),
            DualTone(8000, 770, 1336, -9, -7, 80),
            Silence(8000, 100));

        List<DtmfEvent> events = Detect(new DtmfToneDetector(8000), ToPcm(signal), Epoch);

        DtmfEvent digit = Assert.Single(events);
        Assert.InRange(digit.Duration!.Value.TotalMilliseconds, 150, 180);
    }

    [Fact]
    public void DigitsInNoise_AtFifteenDecibelsSnr_AreDetected()
    {
        var generator = new DtmfToneGenerator(8000, options: new DtmfToneOptions { LowGroupDbm0 = -22, HighGroupDbm0 = -20 });
        foreach (DtmfDigit digit in AllDigits)
        {
            generator.Enqueue(digit, TimeSpan.FromMilliseconds(70));
        }

        short[] tones = new short[800 + (16 * 960) + 800];
        generator.Render(tones.AsSpan(800));
        // The two tones total about -18 dBm0; white noise at -33 dBm0 over the whole 4 kHz band.
        short[] noisy = ToPcm(AddNoise(tones.Select(s => (double)s).ToArray(), -33, seed: 7));

        List<DtmfEvent> events = Detect(new DtmfToneDetector(8000), ThroughG711(noisy, AudioEncoding.Pcmu), Epoch);

        Assert.Equal(AllDigits, events.Select(e => e.Digit));
    }

    [Fact]
    public void ToneHeldAcrossManyBuffers_IsOneDigit_AndFlushReportsAnOpenDigit()
    {
        var detector = new DtmfToneDetector(16000);
        short[] tone = ToPcm(DualTone(16000, 697, 1633, -9, -7, 2000));
        var events = new List<DtmfEvent>();
        for (int offset = 0; offset < tone.Length; offset += 77)
        {
            detector.Process(tone.AsSpan(offset, Math.Min(77, tone.Length - offset)), Epoch + TimeSpan.FromTicks(offset * TimeSpan.TicksPerSecond / 16000), events.Add);
        }

        Assert.Empty(events);
        detector.Flush(events.Add);

        DtmfEvent digit = Assert.Single(events);
        Assert.Equal(DtmfDigit.A, digit.Digit);
        Assert.InRange(digit.Duration!.Value.TotalMilliseconds, 1980, 2000);

        detector.Process(tone.AsSpan(0, 8000), Epoch, events.Add);
        detector.Reset();
        detector.Flush(events.Add);
        Assert.Single(events);
    }

    [Fact]
    public void SyntheticSpeech_ProducesNoFalseDigitsOverSixMinutes()
    {
        short[] speech = ThroughG711(SyntheticAudioCorpus.Speech(8000, seconds: 360, seed: 20261128), AudioEncoding.Pcmu);

        List<DtmfEvent> events = Detect(new DtmfToneDetector(8000), speech, Epoch);

        Assert.True(events.Count == 0, $"False digits: {string.Join(", ", events.Select(e => $"{e.Digit}@{(e.StartedAt - Epoch).TotalSeconds:F2}s"))}");
    }

    [Fact]
    public void SyntheticMusic_ProducesNoFalseDigitsOverFourMinutes()
    {
        short[] music = ThroughG711(SyntheticAudioCorpus.Music(8000, seconds: 240, seed: 3389), AudioEncoding.Pcmu);

        List<DtmfEvent> events = Detect(new DtmfToneDetector(8000), music, Epoch);

        Assert.True(events.Count == 0, $"False digits: {string.Join(", ", events.Select(e => $"{e.Digit}@{(e.StartedAt - Epoch).TotalSeconds:F2}s"))}");
    }

    [Theory]
    [InlineData(16000)]
    [InlineData(48000)]
    public void SyntheticSpeechAndMusic_AtWidebandRates_ProduceNoFalseDigits(int sampleRate)
    {
        short[] speech = SyntheticAudioCorpus.Speech(sampleRate, seconds: 45, seed: sampleRate);
        short[] music = SyntheticAudioCorpus.Music(sampleRate, seconds: 45, seed: sampleRate + 1);

        Assert.Empty(Detect(new DtmfToneDetector(sampleRate), speech, Epoch));
        Assert.Empty(Detect(new DtmfToneDetector(sampleRate), music, Epoch));
    }

    [Fact]
    public void DigitsOverSpeech_AreStillDetected()
    {
        short[] speech = SyntheticAudioCorpus.Speech(8000, seconds: 4, seed: 11);
        var generator = new DtmfToneGenerator(8000, options: new DtmfToneOptions { LowGroupDbm0 = -6, HighGroupDbm0 = -4 });
        foreach (char key in "159#")
        {
            Assert.True(DtmfDigits.TryParse(key, out DtmfDigit digit));
            generator.Enqueue(digit, TimeSpan.FromMilliseconds(120));
        }

        short[] tones = new short[speech.Length];
        generator.Render(tones.AsSpan(8000));
        // Quiet speech underneath (24 dB down) as on a line where the caller keeps talking softly.
        short[] mixed = speech.Zip(tones, (s, t) => (short)Math.Clamp((s / 16) + t, short.MinValue, short.MaxValue)).ToArray();

        List<DtmfEvent> events = Detect(new DtmfToneDetector(8000), ThroughG711(mixed, AudioEncoding.Pcma), Epoch);

        Assert.Equal([DtmfDigit.One, DtmfDigit.Five, DtmfDigit.Nine, DtmfDigit.Pound], events.Select(e => e.Digit));
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneDetector(4000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneDetector(22050));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneDetector(8000, new DtmfDetectorOptions { MinTone = TimeSpan.FromMilliseconds(5) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneDetector(8000, new DtmfDetectorOptions { MaxTwistDb = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfToneDetector(8000, new DtmfDetectorOptions { MinLevelDbm0 = 3 }));
    }

    [Fact]
    public void Process_DoesNotAllocate()
    {
        var generator = new DtmfToneGenerator(48000);
        foreach (DtmfDigit digit in AllDigits)
        {
            generator.Enqueue(digit, TimeSpan.FromMilliseconds(80));
        }

        short[] pcm = new short[48000 * 3];
        generator.Render(pcm);
        int count = 0;
        Action<DtmfEvent> detected = _ => count++;

        // A first full pass on another detector runs every code path once (JIT, type loading), so the
        // measured pass sees only the detector's own steady-state work.
        var warmUp = new DtmfToneDetector(48000);
        for (int offset = 0; offset < pcm.Length; offset += 960)
        {
            warmUp.Process(pcm.AsSpan(offset, 960), Epoch, detected);
        }

        count = 0;
        var detector = new DtmfToneDetector(48000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int offset = 0; offset < pcm.Length; offset += 960)
        {
            detector.Process(pcm.AsSpan(offset, 960), Epoch, detected);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(16, count);
    }

    private static DtmfEvent[] DetectTone(
        int sampleRate,
        double low,
        double high,
        double lowDbm0,
        double highDbm0,
        double milliseconds,
        DtmfDetectorOptions? options = null,
        double leadMilliseconds = 50)
    {
        double[] signal = Concat(
            Silence(sampleRate, leadMilliseconds),
            DualTone(sampleRate, low, high, lowDbm0, highDbm0, milliseconds),
            Silence(sampleRate, 100));
        short[] pcm = sampleRate == 8000 ? ThroughG711(ToPcm(signal), AudioEncoding.Pcmu) : ToPcm(signal);
        return Detect(new DtmfToneDetector(sampleRate, options), pcm, Epoch).ToArray();
    }
}
