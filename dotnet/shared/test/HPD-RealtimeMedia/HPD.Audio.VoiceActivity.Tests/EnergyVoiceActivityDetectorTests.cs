#nullable enable

using HPD.Audio.VoiceActivity;

namespace HPD.Audio.VoiceActivity.Tests;

public sealed class EnergyVoiceActivityDetectorTests
{
    [Fact]
    public void Defaults_read_20_ms_frames_at_16_kHz()
    {
        using var detector = new EnergyVoiceActivityDetector();

        Assert.Equal(16_000, detector.SampleRate);
        Assert.Equal(320, detector.FrameSize);
    }

    [Fact]
    public void Digital_silence_scores_zero()
    {
        using var detector = new EnergyVoiceActivityDetector();

        for (int frame = 0; frame < 10; frame++)
        {
            Assert.True(detector.Detect(new float[320]) < 0.01f);
        }
    }

    [Fact]
    public void Speech_level_sound_over_quiet_noise_scores_high_and_the_noise_low()
    {
        using var detector = new EnergyVoiceActivityDetector();
        var random = new Random(7);

        float noise = 0;
        for (int frame = 0; frame < 50; frame++)
        {
            noise = detector.Detect(Noise(random, 320, -65));
        }

        float tone = detector.Detect(Tone(320, 300, -20, frame: 0));

        Assert.True(noise < 0.1f, $"noise scored {noise}");
        Assert.True(tone > 0.9f, $"tone scored {tone}");
    }

    [Fact]
    public void Sound_below_the_minimum_speech_level_scores_low_even_after_silence()
    {
        using var detector = new EnergyVoiceActivityDetector();
        for (int frame = 0; frame < 20; frame++)
        {
            detector.Detect(new float[320]);
        }

        float quiet = detector.Detect(Tone(320, 300, -60, frame: 0));

        Assert.True(quiet < 0.05f, $"quiet tone scored {quiet}");
    }

    [Fact]
    public void Steady_loud_noise_is_absorbed_into_the_noise_floor()
    {
        using var detector = new EnergyVoiceActivityDetector();
        var random = new Random(11);

        float first = detector.Detect(Noise(random, 320, -30));
        float last = first;
        for (int frame = 0; frame < 500; frame++)
        {
            last = detector.Detect(Noise(random, 320, -30));
        }

        Assert.True(first > 0.9f, $"the first noise frame scored {first}");
        Assert.True(last < 0.1f, $"after 10 s the noise scored {last}");
        Assert.InRange(detector.NoiseFloorDbfs, -32, -28);

        detector.Reset();
        Assert.Equal(-60, detector.NoiseFloorDbfs);
    }

    [Fact]
    public void Wrong_frame_lengths_and_settings_are_refused()
    {
        using var detector = new EnergyVoiceActivityDetector();

        Assert.Throws<ArgumentException>(() => detector.Detect(new float[319]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnergyVoiceActivityDetector(new EnergyVoiceActivityOptions { SampleRate = 4_000 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnergyVoiceActivityDetector(new EnergyVoiceActivityOptions { FrameDuration = TimeSpan.FromMilliseconds(5) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnergyVoiceActivityDetector(new EnergyVoiceActivityOptions { SampleRate = 44_100, FrameDuration = TimeSpan.FromTicks(100_001) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnergyVoiceActivityDetector(new EnergyVoiceActivityOptions { SpeechMarginDecibels = 0 }));
    }

    internal static float[] Tone(int length, double frequency, double peakDbfs, int frame, int sampleRate = 16_000)
    {
        double amplitude = Math.Pow(10, peakDbfs / 20);
        var samples = new float[length];
        for (int index = 0; index < length; index++)
        {
            samples[index] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * ((frame * length) + index) / sampleRate));
        }

        return samples;
    }

    internal static float[] Noise(Random random, int length, double rmsDbfs)
    {
        // Uniform noise on [-a, a] has an RMS of a / sqrt(3).
        double amplitude = Math.Pow(10, rmsDbfs / 20) * Math.Sqrt(3);
        var samples = new float[length];
        for (int index = 0; index < length; index++)
        {
            samples[index] = (float)(amplitude * ((random.NextDouble() * 2) - 1));
        }

        return samples;
    }
}
