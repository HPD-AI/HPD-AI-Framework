#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>Tones and measurements for the call tests.</summary>
internal static class TestAudio
{
    /// <summary>A tone at -10 dBFS.</summary>
    public const double Amplitude = 0.316 * 32767;

    public static short[] Tone(int samples, double frequency = 1000, int rate = 8000, double amplitude = Amplitude, int offset = 0)
    {
        var tone = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            tone[i] = (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * frequency * (i + offset) / rate));
        }

        return tone;
    }

    public static double Rms(ReadOnlySpan<short> samples)
    {
        double sum = 0;
        foreach (short sample in samples)
        {
            sum += (double)sample * sample;
        }

        return Math.Sqrt(sum / samples.Length);
    }

    public static double LevelDb(ReadOnlySpan<short> samples) => 20 * Math.Log10(Rms(samples) / 32768.0);

    /// <summary>The ratio of a least-squares fitted sine at <paramref name="frequency"/> to the rest, in dB.</summary>
    public static double SnrDb(ReadOnlySpan<short> samples, double frequency, int rate)
    {
        double ss = 0, cc = 0, sc = 0, xs = 0, xc = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = Math.Sin(2 * Math.PI * frequency * i / rate);
            double c = Math.Cos(2 * Math.PI * frequency * i / rate);
            ss += s * s;
            cc += c * c;
            sc += s * c;
            xs += samples[i] * s;
            xc += samples[i] * c;
        }

        double det = (ss * cc) - (sc * sc);
        double a = ((xs * cc) - (xc * sc)) / det;
        double b = ((xc * ss) - (xs * sc)) / det;
        double signal = 0, noise = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double fit = (a * Math.Sin(2 * Math.PI * frequency * i / rate)) + (b * Math.Cos(2 * Math.PI * frequency * i / rate));
            signal += fit * fit;
            noise += (samples[i] - fit) * (samples[i] - fit);
        }

        return 10 * Math.Log10(signal / Math.Max(noise, 1e-9));
    }

    public static AudioFrame Frame(short[] samples, int rate = 8000) => new()
    {
        Data = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray(),
        Format = new AudioFormat { SampleRate = rate, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 },
        SamplesPerChannel = samples.Length
    };

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null, string? message = null)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(clock.Elapsed < limit, message ?? "The condition was not met in time.");
            await Task.Delay(5);
        }
    }

    public static double Milliseconds(long stopwatchTicks) => stopwatchTicks * 1000.0 / Stopwatch.Frequency;
}

/// <summary>Collects inbound frame views: samples, frame sizes, recovery kinds, and flags.</summary>
internal sealed class CollectingSink(int capacitySamples = 48000 * 60) : IAudioFrameViewSink
{
    private readonly object gate = new();
    private readonly short[] samples = new short[capacitySamples];
    private readonly List<(int Samples, int Rate, AudioRecoveryKind Recovery, AudioFrameFlags Flags, int Offset)> frames = [];
    private int count;

    public int Frames { get { lock (gate) { return frames.Count; } } }

    public int SampleCount { get { lock (gate) { return count; } } }

    public bool TryWrite(in AudioFrameView frame)
    {
        ReadOnlySpan<short> data = MemoryMarshal.Cast<byte, short>(frame.Data);
        lock (gate)
        {
            frames.Add((frame.SamplesPerChannel, frame.Format.SampleRate, frame.RecoveryKind, frame.Flags, count));
            int n = Math.Min(data.Length, samples.Length - count);
            data[..n].CopyTo(samples.AsSpan(count));
            count += n;
        }

        return true;
    }

    public short[] Samples() { lock (gate) { return samples.AsSpan(0, count).ToArray(); } }

    public (int Samples, int Rate, AudioRecoveryKind Recovery, AudioFrameFlags Flags, int Offset)[] FrameList() { lock (gate) { return [.. frames]; } }
}
