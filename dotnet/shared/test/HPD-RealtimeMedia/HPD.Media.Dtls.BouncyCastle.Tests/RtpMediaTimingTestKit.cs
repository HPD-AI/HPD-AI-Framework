#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealtimeTimingCollection
{
    public const string Name = "Real-time media timing";
}

/// <summary>A plain-RTP session pair on loopback UDP, with optional impairment and recording on each side.</summary>
internal sealed class PlainRtpPair : IAsyncDisposable
{
    private readonly IDatagramPath[] paths;

    private PlainRtpPair(MediaSession offerer, MediaSession answerer, IDatagramPath[] paths)
    {
        Offerer = offerer;
        Answerer = answerer;
        this.paths = paths;
    }

    public MediaSession Offerer { get; }

    public MediaSession Answerer { get; }

    /// <param name="codec">The codec both sides negotiate.</param>
    /// <param name="offerer">Adjusts the offerer's options; it gets the path and media map.</param>
    /// <param name="answerer">Adjusts the answerer's options.</param>
    /// <param name="wrapOffererPath">Wraps the offerer's UDP path, for example to impair what it sends.</param>
    /// <param name="wrapAnswererPath">Wraps the answerer's UDP path, for example to record what it receives.</param>
    public static async Task<PlainRtpPair> StartAsync(
        RtpAudioCodec codec,
        Func<MediaSessionOptions, MediaSessionOptions>? offerer = null,
        Func<MediaSessionOptions, MediaSessionOptions>? answerer = null,
        Func<IDatagramPath, IDatagramPath>? wrapOffererPath = null,
        Func<IDatagramPath, IDatagramPath>? wrapAnswererPath = null)
    {
        var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        IDatagramPath leftPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!);
        IDatagramPath rightPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!);
        leftPath = wrapOffererPath?.Invoke(leftPath) ?? leftPath;
        rightPath = wrapAnswererPath?.Invoke(rightPath) ?? rightPath;

        var audio = new SdpMediaOfferOptions
        {
            Kind = SdpMediaKind.Audio,
            Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap, Fmtp = codec.FmtpParameters } }
        };
        SdpMediaSection section = SdpMediaNegotiator.CreateOffer(audio, "RTP/AVP");
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(section), RtpAudioMediaMapSide.FromSdp(section), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, section.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map));

        MediaSessionOptions Options(IDatagramPath path) => new()
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = map!,
            Codecs = RtpAudioCodec.Combine([codec]),
            RtcpInterval = TimeSpan.FromMilliseconds(200)
        };

        MediaSessionOptions offererOptions = offerer?.Invoke(Options(leftPath)) ?? Options(leftPath);
        MediaSessionOptions answererOptions = answerer?.Invoke(Options(rightPath)) ?? Options(rightPath);
        MediaSession first = await MediaSession.StartAsync(offererOptions).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        MediaSession second = await MediaSession.StartAsync(answererOptions).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        return new PlainRtpPair(first, second, [leftPath, rightPath]);
    }

    /// <summary>Copies session options, changing what <paramref name="jitterBuffer"/>, <paramref name="scheduling"/>, and <paramref name="inboundSink"/> say.</summary>
    public static MediaSessionOptions With(
        MediaSessionOptions options,
        RtpJitterBufferOptions? jitterBuffer = null,
        AudioSendScheduling? scheduling = null,
        IAudioFrameViewSink? inboundSink = null,
        TimeSpan? rtcpInterval = null) => new()
    {
        Path = options.Path,
        Keying = options.Keying,
        MediaMap = options.MediaMap,
        Codecs = options.Codecs,
        SendPayloadType = options.SendPayloadType,
        LocalSsrc = options.LocalSsrc,
        InboundFrameCapacity = options.InboundFrameCapacity,
        InboundAudioSink = inboundSink ?? options.InboundAudioSink,
        EarlyMediaCapacity = options.EarlyMediaCapacity,
        RtcpInterval = rtcpInterval ?? options.RtcpInterval,
        JitterBuffer = jitterBuffer ?? options.JitterBuffer,
        Scheduling = scheduling ?? options.Scheduling
    };

    public async ValueTask DisposeAsync()
    {
        await Offerer.DisposeAsync();
        await Answerer.DisposeAsync();
        foreach (IDatagramPath path in paths)
        {
            await path.DisposeAsync();
        }
    }
}

/// <summary>Builds 20 ms PCM frames of a tone, continuing its phase from frame to frame.</summary>
internal static class Tone
{
    public static AudioFrame Frame(AudioFormat format, double frequency, int index, double amplitude = 10000, bool harmonics = false)
    {
        int samples = format.SampleRate / 50;
        byte[] pcm = new byte[samples * format.ChannelCount * 2];
        for (int i = 0; i < samples; i++)
        {
            double t = ((index * samples) + i) / (double)format.SampleRate;
            double value = Math.Sin(2 * Math.PI * frequency * t);
            if (harmonics)
            {
                // A voiced-speech-like spectrum: a fundamental with decaying overtones.
                value = (0.5 * value) + (0.25 * Math.Sin(2 * Math.PI * 2 * frequency * t)) + (0.15 * Math.Sin(2 * Math.PI * 3 * frequency * t)) + (0.1 * Math.Sin(2 * Math.PI * 5 * frequency * t));
            }

            short sample = (short)(value * amplitude);
            for (int channel = 0; channel < format.ChannelCount; channel++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), sample);
            }
        }

        return new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples };
    }

    /// <summary>Writes frames on a real-time 20 ms clock, as a capture device would.</summary>
    public static async Task StreamAsync(IAudioSink sink, double frequency, int frames, bool harmonics = false)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < frames; i++)
        {
            await timer.WaitForNextTickAsync();
            Assert.True(sink.TryWrite(Frame(sink.PreferredFormat!.Value, frequency, i, harmonics: harmonics)));
        }
    }
}

/// <summary>Collects every decoded frame the session writes, with its samples (first channel), recovery kind, and flags.</summary>
internal sealed class CollectingFrameSink : IAudioFrameViewSink
{
    private readonly object gate = new();
    private readonly List<short> samples = [];
    private readonly List<(int Start, int Length, AudioRecoveryKind Recovery, AudioFrameFlags Flags)> frames = [];

    public int FrameCount
    {
        get
        {
            lock (gate)
            {
                return frames.Count;
            }
        }
    }

    public (short[] Samples, (int Start, int Length, AudioRecoveryKind Recovery, AudioFrameFlags Flags)[] Frames) Snapshot()
    {
        lock (gate)
        {
            return ([.. samples], [.. frames]);
        }
    }

    public bool TryWrite(in AudioFrameView frame)
    {
        lock (gate)
        {
            frames.Add((samples.Count, frame.SamplesPerChannel, frame.RecoveryKind, frame.Flags));
            int stride = frame.Format.ChannelCount * 2;
            for (int offset = 0; offset < frame.Data.Length; offset += stride)
            {
                samples.Add(BinaryPrimitives.ReadInt16LittleEndian(frame.Data[offset..]));
            }
        }

        return true;
    }
}

/// <summary>Drops a share of the RTP packets it sends and delays the rest by a random amount; RTCP passes untouched.</summary>
internal sealed class ImpairedPath(IDatagramPath inner, int seed, TimeSpan maxDelay, double lossRate) : IDatagramPath
{
    private readonly Random random = new(seed);
    private int droppedRtp;
    private int sentRtp;

    public int DroppedRtp => Volatile.Read(ref droppedRtp);

    public int SentRtp => Volatile.Read(ref sentRtp);

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State => inner.State;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        inner.ReadStateChangeAsync(cancellationToken);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        inner.ReceiveAsync(destination, cancellationToken);

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ReadOnlySpan<byte> datagram = payload.Span;
        if (datagram.Length > 1 && (datagram[1] & 0x7F) is >= 64 and <= 95)
        {
            return inner.SendAsync(payload, cancellationToken);
        }

        double draw;
        double delay;
        lock (random)
        {
            draw = random.NextDouble();
            delay = random.NextDouble() * maxDelay.TotalMilliseconds;
        }

        Interlocked.Increment(ref sentRtp);
        if (draw < lossRate)
        {
            Interlocked.Increment(ref droppedRtp);
            return ValueTask.CompletedTask;
        }

        byte[] copy = payload.ToArray();
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delay));
            try
            {
                await inner.SendAsync(copy);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
            {
            }
        });
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>Records the arrival time and header of every RTP packet, and every RTCP Sender Report, the path receives.</summary>
internal sealed class RecordingPath(IDatagramPath inner) : IDatagramPath
{
    private readonly object gate = new();
    private readonly List<(long Ticks, ushort Sequence, uint Timestamp, bool Marker)> rtp = [];
    private readonly List<(long Ticks, ulong Ntp, uint RtpTimestamp)> senderReports = [];

    public int RtpCount
    {
        get
        {
            lock (gate)
            {
                return rtp.Count;
            }
        }
    }

    public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

    public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

    public PathState State => inner.State;

    public (long Ticks, ushort Sequence, uint Timestamp, bool Marker)[] Rtp()
    {
        lock (gate)
        {
            return [.. rtp];
        }
    }

    public (long Ticks, ulong Ntp, uint RtpTimestamp)[] SenderReports()
    {
        lock (gate)
        {
            return [.. senderReports];
        }
    }

    public async Task WaitForRtpAsync(int count, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (RtpCount < count)
        {
            Assert.True(clock.Elapsed < timeout, $"Received {RtpCount} of {count} RTP packets.");
            await Task.Delay(10);
        }
    }

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        inner.ReadStateChangeAsync(cancellationToken);

    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken);
        long now = Stopwatch.GetTimestamp();
        if (result.HasDatagram && result.BytesWritten >= 12)
        {
            ReadOnlySpan<byte> datagram = destination.Span[..result.BytesWritten];
            int type = datagram[1] & 0x7F;
            lock (gate)
            {
                if (type is >= 64 and <= 95)
                {
                    // An SR leads its compound packet: packet type 200, then the NTP and RTP timestamps.
                    if (datagram[1] == 200 && datagram.Length >= 20)
                    {
                        senderReports.Add((now, BinaryPrimitives.ReadUInt64BigEndian(datagram[8..]), BinaryPrimitives.ReadUInt32BigEndian(datagram[16..])));
                    }
                }
                else
                {
                    rtp.Add((now, BinaryPrimitives.ReadUInt16BigEndian(datagram[2..]), BinaryPrimitives.ReadUInt32BigEndian(datagram[4..]), (datagram[1] & 0x80) != 0));
                }
            }
        }

        return result;
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        inner.SendAsync(payload, cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>Counts frames and drops them.</summary>
internal sealed class CountingFrameSink : IAudioFrameViewSink
{
    private long frames;

    public long Frames => Interlocked.Read(ref frames);

    public bool TryWrite(in AudioFrameView frame)
    {
        Interlocked.Increment(ref frames);
        return true;
    }
}
