#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using HPD.Calls.Rtp;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Microsoft.Extensions.Logging;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Real audio over the room's transceivers: an audio pipeline per transceiver (Opus through libopus), a tone source, and the SNR
/// measure of the WebRTC peer connection and phone bridge tests (median of ten least-squares block fits).
/// </summary>
internal static class InteropAudio
{
    public const int SampleRate = 48000;

    public static readonly IAudioCodecFactory Codecs = RtpAudioCodec.Combine(RealtimeMediaDefaults.Codecs);

    /// <summary>Starts an audio pipeline on a negotiated transceiver: sending for a published track, receiving into <paramref name="sink"/> for a subscribed one.</summary>
    public static AudioPipeline StartPipeline(
        WebRtcTransceiver transceiver, IAudioFrameViewSink? sink, HPD.Media.RtpTransport.RtpCaptureTimeline? timeline = null)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation ?? throw new InvalidOperationException($"m-line {transceiver.Mid} is not negotiated.");
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(
            RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
            RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
            negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
            negotiated.Direction,
            transceiver.Mid,
            negotiated.Generation,
            null,
            out RtpAudioMediaMap? map));
        return AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = transceiver.Sender,
            Receivers = [transceiver.Receiver],
            MediaMap = map!,
            Codecs = Codecs,
            InboundAudioSink = sink,
            CaptureTimeline = timeline,
            JitterBuffer = new RtpJitterBufferOptions()
        });
    }

    /// <summary>Writes a tone of <paramref name="frames"/> 20 ms frames, paced in real time, or less if it is stopped.</summary>
    public static async Task StreamToneAsync(IAudioSink sink, double frequency, int frames, CancellationToken stop = default)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames && !stop.IsCancellationRequested; frame++)
        {
            await timer.WaitForNextTickAsync();
            byte[] pcm = new byte[samples * format.ChannelCount * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            Assert.True(sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }));
        }
    }

    /// <summary>The median SNR of a tone over ten blocks of the loud stretch of a capture.</summary>
    public static double Snr(short[] samples, double frequency) => Snr(samples, frequency, SampleRate);

    /// <summary>The median SNR of a tone over ten blocks of the loud stretch of a capture at <paramref name="sampleRate"/>.</summary>
    public static double Snr(short[] samples, double frequency, int sampleRate)
    {
        int first = Array.FindIndex(samples, s => Math.Abs((int)s) > 2000);
        Assert.True(first >= 0, "No audio arrived.");
        int start = first + (sampleRate / 5);
        int end = Array.FindLastIndex(samples, s => Math.Abs((int)s) > 2000) - (sampleRate / 10);
        Assert.True(end - start > sampleRate / 2, $"Only {end - start} loud samples arrived.");
        int block = (end - start) / 10;
        double[] snrs = new double[10];
        for (int i = 0; i < snrs.Length; i++)
        {
            snrs[i] = BlockSnr(samples.AsSpan(start + (i * block), block), frequency, sampleRate);
        }

        Array.Sort(snrs);
        return (snrs[4] + snrs[5]) / 2;
    }

    /// <summary>
    /// How long a continuous tone's capture was disturbed: the loud stretch is cut into 100 ms windows, and the windows
    /// whose SNR is under 20 dB (a gap, concealment, a jump) are counted.
    /// </summary>
    public static TimeSpan DisturbedTime(short[] samples, double frequency)
    {
        int first = Array.FindIndex(samples, s => Math.Abs((int)s) > 2000);
        int last = Array.FindLastIndex(samples, s => Math.Abs((int)s) > 2000);
        Assert.True(first >= 0, "No audio arrived.");
        int window = SampleRate / 10;
        int disturbed = 0;
        for (int start = first; start + window <= last; start += window)
        {
            if (BlockSnr(samples.AsSpan(start, window), frequency, SampleRate) < 20)
            {
                disturbed++;
            }
        }

        return TimeSpan.FromMilliseconds(disturbed * 100);
    }

    private static double BlockSnr(ReadOnlySpan<short> steady, double frequency, int sampleRate)
    {
        double ss = 0, cc = 0, sc = 0, xs = 0, xc = 0;
        for (int i = 0; i < steady.Length; i++)
        {
            double s = Math.Sin(2 * Math.PI * frequency * i / sampleRate);
            double c = Math.Cos(2 * Math.PI * frequency * i / sampleRate);
            ss += s * s;
            cc += c * c;
            sc += s * c;
            xs += steady[i] * s;
            xc += steady[i] * c;
        }

        double det = (ss * cc) - (sc * sc);
        double a = ((xs * cc) - (xc * sc)) / det;
        double b = ((xc * ss) - (xs * sc)) / det;
        double signal = 0, noise = 0;
        for (int i = 0; i < steady.Length; i++)
        {
            double fit = (a * Math.Sin(2 * Math.PI * frequency * i / sampleRate)) + (b * Math.Cos(2 * Math.PI * frequency * i / sampleRate));
            signal += fit * fit;
            noise += (steady[i] - fit) * (steady[i] - fit);
        }

        return 10 * Math.Log10(signal / Math.Max(noise, 1e-9));
    }
}

/// <summary>Keeps the first channel of decoded frames, and when each loud frame arrived.</summary>
internal sealed class PcmCapture : IAudioFrameViewSink
{
    private const int Loud = 2000;
    private readonly List<short> samples = [];
    private readonly List<long> loudFrames = [];

    public short[] Samples()
    {
        lock (samples)
        {
            return [.. samples];
        }
    }

    /// <summary>Forgets what was captured, so the next measurement starts clean.</summary>
    public void Clear()
    {
        lock (samples)
        {
            samples.Clear();
            loudFrames.Clear();
        }
    }

    /// <summary>Gets the time from <paramref name="since"/> (a <see cref="System.Diagnostics.Stopwatch"/> timestamp) to the first loud frame after it, or null.</summary>
    public TimeSpan? FirstLoudAfter(long since)
    {
        lock (samples)
        {
            foreach (long at in loudFrames)
            {
                if (at >= since)
                {
                    return System.Diagnostics.Stopwatch.GetElapsedTime(since, at);
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Gets the longest time between two consecutive loud frames that arrived from <paramref name="since"/> on (a
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp): how long a continuous tone, once heard, was not heard.
    /// Null when fewer than two loud frames arrived.
    /// </summary>
    public TimeSpan? LongestSilence(long since)
    {
        lock (samples)
        {
            long previous = -1;
            long longest = 0;
            foreach (long at in loudFrames)
            {
                if (at < since)
                {
                    continue;
                }

                if (previous >= 0)
                {
                    longest = Math.Max(longest, at - previous);
                }

                previous = at;
            }

            return previous >= 0 && longest > 0 ? System.Diagnostics.Stopwatch.GetElapsedTime(0, longest) : null;
        }
    }

    public bool TryWrite(in AudioFrameView frame)
    {
        Assert.Equal(InteropAudio.SampleRate, frame.Format.SampleRate);
        int stride = frame.Format.ChannelCount * 2;
        ReadOnlySpan<byte> data = frame.Data;
        lock (samples)
        {
            bool loud = false;
            for (int offset = 0; offset + 1 < data.Length; offset += stride)
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(data[offset..]);
                samples.Add(sample);
                loud |= Math.Abs((int)sample) > Loud;
            }

            if (loud)
            {
                loudFrames.Add(System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }

        return true;
    }
}

/// <summary>A logger factory that records event ids (and writes lines to the test output), to see which protocol steps ran.</summary>
internal sealed class EventCapture(Action<string>? write = null) : ILoggerFactory
{
    private readonly Action<string>? write = write;
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

    public ConcurrentQueue<(string Category, EventId Event, string Message)> Entries { get; } = new();

    public int Count(int eventId) => Entries.Count(e => e.Event.Id == eventId);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(EventCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, exception);
            owner.Entries.Enqueue((category, eventId, message));
            try
            {
                owner.write?.Invoke($"+{owner.clock.ElapsedMilliseconds} ms [{logLevel}] {eventId.Id} {category}: {message}");
            }
            catch (InvalidOperationException)
            {
                // The test that owned the output has ended.
            }
        }
    }
}
