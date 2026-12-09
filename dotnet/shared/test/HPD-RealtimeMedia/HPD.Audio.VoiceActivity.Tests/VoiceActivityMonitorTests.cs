#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.VoiceActivity;

namespace HPD.Audio.VoiceActivity.Tests;

public sealed class VoiceActivityMonitorTests
{
    [Fact]
    public void Stereo_48_kHz_frames_are_mixed_resampled_and_endpointed()
    {
        using var monitor = new VoiceActivityMonitor(new EnergyVoiceActivityDetector());
        var events = new List<VoiceActivityEvent>();

        for (int frame = 0; frame < 25; frame++)
        {
            monitor.Write(Pcm16Frame(48_000, 2, 960, 0), events);
        }

        for (int frame = 0; frame < 25; frame++)
        {
            monitor.Write(Pcm16Frame(48_000, 2, 960, 0.3, frame), events);
        }

        for (int frame = 0; frame < 75; frame++)
        {
            monitor.Write(Pcm16Frame(48_000, 2, 960, 0), events);
        }

        Assert.Equal(
            [
                VoiceActivityEventKind.SpeechStarted,
                VoiceActivityEventKind.SpeechStopped,
                VoiceActivityEventKind.EndOfTurnCheck,
                VoiceActivityEventKind.SilenceTimeout,
            ],
            events.Select(e => e.Kind));
        Assert.InRange(events[0].Position, TimeSpan.FromMilliseconds(480), TimeSpan.FromMilliseconds(520));
        Assert.InRange(events[1].Position, TimeSpan.FromMilliseconds(980), TimeSpan.FromMilliseconds(1040));
        Assert.Equal(TimeSpan.FromMilliseconds(2500), monitor.Endpointer.Position);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), monitor.RecentAudioDuration);
    }

    [Fact]
    public void Recent_audio_keeps_the_last_history_duration_in_order()
    {
        using var monitor = new VoiceActivityMonitor(new EnergyVoiceActivityDetector(), historyDuration: TimeSpan.FromMilliseconds(100));
        var events = new List<VoiceActivityEvent>();
        float[] ramp = Enumerable.Range(0, 5_000).Select(static i => i / 10_000f).ToArray();

        // Uneven chunks wrap the ring buffer at different offsets.
        int written = 0;
        foreach (int chunk in new[] { 7, 333, 1_000, 1_599, 61, 2_000 })
        {
            monitor.Write(ramp.AsSpan(written, chunk), events);
            written += chunk;
        }

        Assert.Equal(TimeSpan.FromMilliseconds(100), monitor.RecentAudioDuration);
        Assert.Equal(ramp[^1_600..], monitor.GetRecentAudio(TimeSpan.FromSeconds(1)));
        Assert.Equal(ramp[^10..], monitor.GetRecentAudio(TimeSpan.FromTicks(10 * TimeSpan.TicksPerSecond / 16_000)));

        monitor.Reset();
        Assert.Empty(monitor.GetRecentAudio(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Chunking_does_not_change_the_events()
    {
        float[] audio = new float[16_000 * 3];
        EnergyVoiceActivityDetectorTests.Tone(16_000, 300, -15, 0).CopyTo(audio, 8_000);

        var whole = new List<VoiceActivityEvent>();
        using (var monitor = new VoiceActivityMonitor(new EnergyVoiceActivityDetector()))
        {
            monitor.Write(audio, whole);
        }

        var pieces = new List<VoiceActivityEvent>();
        using (var monitor = new VoiceActivityMonitor(new EnergyVoiceActivityDetector()))
        {
            for (int offset = 0; offset < audio.Length; offset += 77)
            {
                monitor.Write(audio.AsSpan(offset, Math.Min(77, audio.Length - offset)), pieces);
            }
        }

        Assert.NotEmpty(whole);
        Assert.Equal(whole, pieces);
    }

    [Fact]
    public void Detectors_not_at_16_kHz_and_unsupported_frames_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new VoiceActivityMonitor(new EnergyVoiceActivityDetector(new EnergyVoiceActivityOptions { SampleRate = 8_000 })));

        using var monitor = new VoiceActivityMonitor(new EnergyVoiceActivityDetector());
        var events = new List<VoiceActivityEvent>();
        Assert.Throws<ArgumentException>(() => monitor.Write(Pcm16Frame(11_025, 1, 220, 0), events));
        Assert.Throws<ArgumentException>(() => monitor.Write(Pcm16Frame(16_000, 3, 320, 0), events));

        AudioFrame shortData = Pcm16Frame(16_000, 1, 320, 0) with { SamplesPerChannel = 400 };
        Assert.Throws<ArgumentException>(() => monitor.Write(shortData, events));
    }

    private static AudioFrame Pcm16Frame(int sampleRate, int channels, int samplesPerChannel, double amplitude, int frame = 0)
    {
        var data = new byte[samplesPerChannel * channels * 2];
        for (int index = 0; index < samplesPerChannel; index++)
        {
            double t = ((double)(frame * samplesPerChannel) + index) / sampleRate;
            short sample = (short)Math.Round(amplitude * 32767 * Math.Sin(2 * Math.PI * 300 * t));
            for (int channel = 0; channel < channels; channel++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(((index * channels) + channel) * 2), sample);
            }
        }

        return new AudioFrame
        {
            Data = data,
            Format = new AudioFormat { SampleRate = sampleRate, ChannelCount = channels, SampleFormat = AudioSampleFormat.Pcm16 },
            SamplesPerChannel = samplesPerChannel,
        };
    }
}
