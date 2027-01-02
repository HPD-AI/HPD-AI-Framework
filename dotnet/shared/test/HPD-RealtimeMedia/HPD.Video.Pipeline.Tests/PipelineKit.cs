#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Pipeline.Tests;

/// <summary>A path that takes what the transport sends and receives nothing: the tests feed datagrams themselves.</summary>
internal sealed class SilentPath : IDatagramPath
{
    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return default;
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A decoder that does what a test says, and writes a small pooled picture for every frame it takes.</summary>
internal sealed class FakeDecoder : IVideoDecoder
{
    private readonly RecyclingVideoFramePool pool = new();

    /// <summary>Gets or sets what each frame meets: the frame's bytes, whether it is a keyframe and its width.</summary>
    public Func<ReadOnlyMemory<byte>, bool, int, VideoCodecStatus>? OnDecode { get; set; }

    public VideoFrameFormat Picture { get; set; } = new() { PixelFormat = VideoPixelFormat.I420, Width = 32, Height = 16 };

    public int Calls;

    public bool Disposed { get; private set; }

    public VideoDecoderInfo Info { get; } = new() { Encoding = VideoEncoding.Vp8, Implementation = "test" };

    public VideoCodecStatus Decode(in EncodedVideoFrame frame, IOwnedVideoFrameSink sink)
    {
        Interlocked.Increment(ref Calls);
        VideoCodecStatus status = OnDecode?.Invoke(frame.Data, frame.IsKeyFrame, frame.Width) ?? VideoCodecStatus.Success;
        if (status != VideoCodecStatus.Success)
        {
            return status;
        }

        OwnedVideoFrame picture = pool.Rent(Picture);
        if (!sink.TryWrite(picture))
        {
            picture.Dispose();
            return VideoCodecStatus.SinkBackpressure;
        }

        return VideoCodecStatus.Success;
    }

    public VideoCodecStatus Decode(in EncodedVideoFrame frame, IVideoFrameSink sink) => throw new NotSupportedException();

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeCodecs(FakeDecoder decoder) : IVideoCodecFactory
{
    public bool Refuses { get; set; }

    public int Created;

    public IReadOnlyList<VideoCodecCapability> Capabilities { get; } = [];

    public bool TryCreateEncoder(in EncodedVideoFormat format, in VideoEncoderConfiguration configuration, [NotNullWhen(true)] out IVideoEncoder? encoder, [NotNullWhen(false)] out string? reason) =>
        throw new NotSupportedException();

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? created, [NotNullWhen(false)] out string? reason)
    {
        Created++;
        created = Refuses ? null : decoder;
        reason = Refuses ? "no such decoder" : null;
        return !Refuses;
    }
}

/// <summary>What was delivered, and when.</summary>
internal sealed class RecordingSink(TimeProvider time) : IOwnedVideoFrameSink
{
    private readonly object gate = new();

    public List<(TimeSpan At, uint Rtp, VideoFrame Frame)> Frames { get; } = [];

    /// <summary>Gets or sets whether frames are remembered; an allocation measurement turns it off.</summary>
    public bool Records { get; set; } = true;

    public Func<bool>? OnWrite { get; set; }

    public int Count;

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        bool take = OnWrite?.Invoke() ?? true;
        if (!take)
        {
            return false;
        }

        if (Records)
        {
            lock (gate)
            {
                Frames.Add((time.GetElapsedTime(0), frame.Frame.RtpTimestamp!.Value, frame.Frame));
            }
        }

        Interlocked.Increment(ref Count);
        frame.Dispose();
        return true;
    }
}

internal sealed class LogRecorder : ILoggerFactory, ILogger
{
    public ConcurrentQueue<(int Id, string Message)> Entries { get; } = new();

    public int Count(int id) => Entries.Count(entry => entry.Id == id);

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((eventId.Id, formatter(state, exception)));

    public void Dispose()
    {
    }
}

internal static class Maps
{
    public const byte Vp8PayloadType = 96;
    public const byte H264PayloadType = 97;
    public const uint Ssrc = 0x22222222;

    public static RtpCodecParameters Vp8(byte payloadType = Vp8PayloadType, bool pli = true) => new()
    {
        PayloadType = payloadType,
        MimeType = "video/VP8",
        ClockRate = 90000,
        RtcpFeedback = pli ? [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication] : [RtpRtcpFeedback.Nack],
    };

    public static RtpCodecParameters H264(int mode) => new()
    {
        PayloadType = H264PayloadType,
        MimeType = "video/H264",
        ClockRate = 90000,
        SdpFmtpLine = $"profile-level-id=42e01f;packetization-mode={mode}",
        RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication],
    };

    public static RtpVideoMediaMap Create(
        IReadOnlyList<RtpCodecParameters> codecs,
        SdpMediaDirection direction = SdpMediaDirection.RecvOnly,
        RtpVideoMediaMap? previous = null)
    {
        var side = new RtpVideoMediaMapSide { Codecs = codecs };
        Assert.Equal(
            RtpVideoMediaMapStatus.Success,
            RtpVideoMediaMap.TryCreate(side, side, RtpVideoNegotiationRole.Answerer, direction, "v", 1, previous, out RtpVideoMediaMap? map, out _));
        return map!;
    }
}

/// <summary>
/// A real transport and receiver with a stepped pipeline on fake time. <see cref="Deliver"/> is the receive loop, and
/// <see cref="RunUntil"/> the decode thread: it steps only when woken or due, as the thread does.
/// </summary>
internal sealed class PipelineKit : IDisposable
{
    public const int OrientationId = 6;
    public const int PlayoutDelayId = 7;
    public const int DescriptorId = 9;

    private readonly byte[] datagram = new byte[1600];
    private long due = long.MaxValue;
    private long busyUntil;
    private long reportedAt = long.MinValue;
    private bool woken;

    private PipelineKit(RtpTransport transport, RtpReceiver receiver, ManualTimeProvider time)
    {
        Transport = transport;
        Receiver = receiver;
        Time = time;
        Codecs = new FakeCodecs(Decoder);
        Sink = new RecordingSink(time);
    }

    public ManualTimeProvider Time { get; }

    /// <summary>Gets the call's inbound timeline, for a kit made with one; the call connected when the kit was made.</summary>
    public RtpCaptureTimeline? Timeline { get; private set; }

    /// <summary>A sender report of the peer arrives now, with its CNAME (RFC 3550 sections 6.4.1 and 6.5.1).</summary>
    public void SenderReport(double senderSeconds, uint rtpTimestamp, uint ssrc = Maps.Ssrc)
    {
        byte[] compound = new byte[44];
        compound[0] = 0x80;
        compound[1] = 200;
        BinaryPrimitives.WriteUInt16BigEndian(compound.AsSpan(2), 6);
        BinaryPrimitives.WriteUInt32BigEndian(compound.AsSpan(4), ssrc);
        BinaryPrimitives.WriteUInt64BigEndian(compound.AsSpan(8), (ulong)(senderSeconds * 4_294_967_296d));
        BinaryPrimitives.WriteUInt32BigEndian(compound.AsSpan(16), rtpTimestamp);
        compound[28] = 0x81;
        compound[29] = 202;
        BinaryPrimitives.WriteUInt16BigEndian(compound.AsSpan(30), 3);
        BinaryPrimitives.WriteUInt32BigEndian(compound.AsSpan(32), ssrc);
        compound[36] = 1;
        compound[37] = 4;
        "peer"u8.CopyTo(compound.AsSpan(38));
        Transport.ProcessDatagram(compound, compound.Length, null);
        DrainRtcp();
    }

    public RtpTransport Transport { get; }

    public RtpReceiver Receiver { get; }

    public VideoPipeline Pipeline { get; private set; } = null!;

    public FakeDecoder Decoder { get; } = new();

    public FakeCodecs Codecs { get; }

    public RecordingSink Sink { get; }

    public LogRecorder Logs { get; } = new();

    /// <summary>Gets or sets how long each decode takes: the thread does nothing else meanwhile.</summary>
    public TimeSpan DecodeTime { get; set; }

    /// <summary>Gets or sets the round trip the transport is told of; zero tells it nothing.</summary>
    public TimeSpan RoundTrip { get; set; }

    /// <summary>Gets the time in milliseconds since the start.</summary>
    public double Now => Time.GetTimestamp() / (double)TimeSpan.TicksPerMillisecond;

    public long PictureLossIndications => Receiver.Statistics.PictureLossIndicationsSent;

    public static PipelineKit Create(
        IReadOnlyList<RtpCodecParameters>? codecs = null,
        VideoPlayout? playout = null,
        double roundTrip = 0,
        Action<PipelineKit>? configure = null,
        Func<double>? random = null,
        bool timeline = false)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        RtpVideoMediaMap map = Maps.Create(codecs ?? [Maps.Vp8()]);
        RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new SilentPath(),
            ReadPath = false,
            Keying = RtpKeying.None,
            TimeProvider = time,
            CanonicalName = "hpd-video-test",
            RandomSource = random ?? (static () => 0.5),
        });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
        transport.Apply(map.CreateTransportParameters(null, receiver) with
        {
            HeaderExtensions =
            [
                new RtpHeaderExtension { Id = OrientationId, Uri = RtpHeaderExtension.VideoOrientationUri },
                new RtpHeaderExtension { Id = PlayoutDelayId, Uri = RtpHeaderExtension.PlayoutDelayUri },
                new RtpHeaderExtension { Id = DescriptorId, Uri = RtpHeaderExtension.DependencyDescriptorUri },
            ],
            AllowMixedHeaderExtensions = true,
        });
        var kit = new PipelineKit(transport, receiver, time) { RoundTrip = TimeSpan.FromMilliseconds(roundTrip) };
        configure?.Invoke(kit);
        kit.Timeline = timeline ? new RtpCaptureTimeline(time) : null;
        kit.Timeline?.Connected();
        kit.Pipeline = VideoPipeline.Start(new VideoPipelineOptions
        {
            CaptureTimeline = kit.Timeline,
            Receiver = receiver,
            MediaMap = map,
            Codecs = kit.Codecs,
            InboundSink = kit.Sink,
            Playout = playout ?? VideoPlayout.Immediate,
            TimeProvider = time,
            LoggerFactory = kit.Logs,
            Stepped = true,
        });
        kit.ReportRoundTrip();
        return kit;
    }

    /// <summary>Lets the decode thread do what is due until a time, and moves the clock there.</summary>
    public void RunUntil(double milliseconds) =>
        RunUntilTimestamp((long)Math.Round(milliseconds * TimeSpan.TicksPerMillisecond));

    private void RunUntilTimestamp(long target)
    {
        target = Math.Max(target, Time.GetTimestamp());
        long last = -1;
        int again = 0;
        while (true)
        {
            long now = Time.GetTimestamp();
            woken |= Pipeline.TakeReceiveWake();
            long at = Math.Max(woken ? now : due, busyUntil);
            if (at > target)
            {
                break;
            }

            // A deadline that stays in the past would spin the decode thread.
            again = at == last ? again + 1 : 0;
            last = at;
            if (again == 1000)
            {
                Assert.Fail($"The decode thread spins at {Now} ms.");
            }

            MoveTo(at);
            woken = false;
            int calls = Decoder.Calls;
            due = Pipeline.Receive!.Step() ?? long.MaxValue;
            DrainRtcp();
            if (Decoder.Calls != calls)
            {
                busyUntil = Time.GetTimestamp() + DecodeTime.Ticks;
            }
        }

        MoveTo(target);
    }

    /// <summary>One packet arrives at a time, which is not before now.</summary>
    public void Deliver(
        double at,
        long sequence,
        uint timestamp,
        bool marker,
        ReadOnlySpan<byte> payload,
        uint ssrc = Maps.Ssrc,
        byte payloadType = Maps.Vp8PayloadType,
        byte? orientation = null,
        (int Min, int Max)? playoutDelay = null,
        ReadOnlySpan<byte> descriptor = default)
    {
        RunUntil(at);
        Arrive(sequence, timestamp, marker, payload, ssrc, payloadType, orientation, playoutDelay, descriptor);
        RunUntilTimestamp(Time.GetTimestamp());
    }

    /// <summary>One packet arrives now, and the decode thread does not get to run: it may be in a decoder's call.</summary>
    public void Arrive(
        long sequence,
        uint timestamp,
        bool marker,
        ReadOnlySpan<byte> payload,
        uint ssrc = Maps.Ssrc,
        byte payloadType = Maps.Vp8PayloadType,
        byte? orientation = null,
        (int Min, int Max)? playoutDelay = null,
        ReadOnlySpan<byte> descriptor = default)
    {
        int length = Write(datagram, sequence, timestamp, marker, payload, ssrc, payloadType, orientation, playoutDelay, descriptor);
        Transport.ProcessDatagram(datagram, length, null);
        DrainRtcp();
        ValueTask<RtpIncomingPacket?> read = Receiver.ReadAsync();
        Assert.True(read.IsCompleted, "The receiver did not take the packet.");
        using RtpIncomingPacket packet = read.Result!.Value;
        Pipeline.Receive!.OnPacket(packet);
    }

    /// <summary>Writes one RTP packet into a datagram and returns its length.</summary>
    public static int Write(
        byte[] datagram,
        long sequence,
        uint timestamp,
        bool marker,
        ReadOnlySpan<byte> payload,
        uint ssrc,
        byte payloadType,
        byte? orientation,
        (int Min, int Max)? playoutDelay,
        ReadOnlySpan<byte> descriptor = default)
    {
        Span<byte> packet = datagram;
        bool extended = orientation is not null || playoutDelay is not null || !descriptor.IsEmpty;
        packet[0] = (byte)(extended ? 0x90 : 0x80);
        packet[1] = (byte)(payloadType | (marker ? 0x80 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(packet[2..], (ushort)sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet[4..], timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet[8..], ssrc);
        int at = 12;
        if (!descriptor.IsEmpty)
        {
            // RFC 8285 section 4.3, the two-byte form, which alone holds more than 16 bytes.
            int words = (2 + descriptor.Length + 3) / 4;
            BinaryPrimitives.WriteUInt16BigEndian(packet[at..], 0x1000);
            BinaryPrimitives.WriteUInt16BigEndian(packet[(at + 2)..], (ushort)words);
            packet.Slice(at + 4, words * 4).Clear();
            packet[at + 4] = DescriptorId;
            packet[at + 5] = (byte)descriptor.Length;
            descriptor.CopyTo(packet[(at + 6)..]);
            at += 4 + (words * 4);
        }
        else if (extended)
        {
            // RFC 8285 section 4.2, the one-byte form, padded to words.
            Span<byte> elements = stackalloc byte[8];
            elements.Clear();
            int used = 0;
            if (orientation is { } value)
            {
                elements[used++] = OrientationId << 4;
                elements[used++] = value;
            }

            if (playoutDelay is { } delay)
            {
                int bounds = ((delay.Min / 10) << 12) | (delay.Max / 10);
                elements[used++] = (PlayoutDelayId << 4) | 2;
                elements[used++] = (byte)(bounds >> 16);
                elements[used++] = (byte)(bounds >> 8);
                elements[used++] = (byte)bounds;
            }

            int words = (used + 3) / 4;
            BinaryPrimitives.WriteUInt16BigEndian(packet[at..], 0xBEDE);
            BinaryPrimitives.WriteUInt16BigEndian(packet[(at + 2)..], (ushort)words);
            elements[..(words * 4)].CopyTo(packet[(at + 4)..]);
            at += 4 + (words * 4);
        }

        payload.CopyTo(packet[at..]);
        return at + payload.Length;
    }

    private void MoveTo(long timestamp)
    {
        if (timestamp > Time.GetTimestamp())
        {
            Time.Advance(TimeSpan.FromTicks(timestamp - Time.GetTimestamp()));
        }

        ReportRoundTrip();
        DrainRtcp();
    }

    // The transport sends its feedback from a loop on the thread pool, which fake time outruns: the buffers for it would run
    // out, and requests be refused, only because the test is fast. So the test waits until each is sent and the loop is idle:
    // a loop still at work reads a clock that has moved on, and the run would depend on more than its seed.
    private void DrainRtcp()
    {
        // Yielding, not sleeping: there are thousands of these in a run.
        for (long from = Environment.TickCount64; !Transport.EgressIdle || !Transport.AllocationsDelivered || Transport.FeedbackBuffersOutstanding != 0; Thread.Yield())
        {
            Assert.True(Environment.TickCount64 - from < 10_000, "Feedback was not sent.");
        }
    }

    // A measurement counts for ten seconds (RtpTransport.ReportIceRoundTrip).
    private void ReportRoundTrip()
    {
        if (RoundTrip > TimeSpan.Zero && (reportedAt == long.MinValue || Time.GetTimestamp() - reportedAt >= TimeSpan.TicksPerSecond * 5))
        {
            reportedAt = Time.GetTimestamp();
            Transport.ReportIceRoundTrip(RoundTrip);
        }
    }

    public void Dispose()
    {
        Pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
