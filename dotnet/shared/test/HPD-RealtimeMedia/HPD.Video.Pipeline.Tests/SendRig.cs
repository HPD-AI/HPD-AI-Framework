#nullable enable

using System.Buffers.Binary;
using HPD.Buffers;
using HPD.Media.Rtp.Video;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Tests.Shared;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Pipeline.Tests;

internal sealed record RigOptions
{
    public VideoEncoding Encoding { get; init; } = VideoEncoding.Vp8;

    public H264PacketizationMode Mode { get; init; } = H264PacketizationMode.NonInterleaved;

    public VideoSendOptions Send { get; init; } = new();

    public long FixedRate { get; init; } = 50_000_000;

    public int VideoQueueBytes { get; init; } = 4 * 1024 * 1024;

    public bool Orientation { get; init; } = true;

    /// <summary>Whether the peer takes the dependency descriptor, which needs two-byte elements.</summary>
    public bool Descriptor { get; init; }

    public string? PeerFmtp { get; init; }

    public int MaxPacketSize { get; init; } = 1200;

    public bool Audio { get; init; }

    /// <summary>The number of encodings of the video sender.</summary>
    public int Encodings { get; init; } = 1;

    /// <summary>The codec of the audio sender; Opus by default.</summary>
    public RtpCodecParameters AudioCodec { get; init; } = new() { PayloadType = 111, MimeType = "audio/opus", ClockRate = 48000, Channels = 2 };

    public Action<int>? BeforePacket { get; init; }

    /// <summary>Whether each of several sizes is kept from going quiet.</summary>
    public bool KeepSizesAlive { get; init; }

    /// <summary>Where the half's pictures come from, instead of the array pool.</summary>
    public IByteBufferPool? PictureBuffers { get; init; }

    /// <summary>Another codec factory than the recording one.</summary>
    public IVideoCodecFactory? Factory { get; init; }

    /// <summary>Where the half logs.</summary>
    public ILogger? Logger { get; init; }
}

/// <summary>One packet on the wire.</summary>
internal sealed record WirePacket(uint Ssrc, ushort Sequence, uint Timestamp, bool Marker, byte[] Payload, int? Rotation, byte[]? PlayoutDelay, byte[]? Descriptor = null, int Length = 0);

/// <summary>A frame as it left: the packets of one timestamp.</summary>
internal sealed record WireFrame(uint Timestamp, List<WirePacket> Packets, TimeSpan At)
{
    public bool Marked => Packets[^1].Marker;
}

/// <summary>
/// The send half in stepped mode on fake time, over the real sender, pacer and send loop of a transport without keys.
/// </summary>
internal sealed class SendRig : IAsyncDisposable
{
    public const uint Ssrc = 0x31313131;
    private const uint AudioSsrc = 0x41414141;
    private const uint Peer = 0xA1;
    private const byte VideoPayloadType = 96;

    private readonly RigOptions options;
    private int read;
    private int woken;
    private long? next;
    private byte firSequence;
    private byte[] picture = [];

    private SendRig(RigOptions options) => this.options = options;

    public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));

    public RecordingPath Path { get; } = new();

    public RtpTransport Transport { get; private set; } = null!;

    public RtpSender Sender { get; private set; } = null!;

    public RtpSender? Audio { get; private set; }

    public VideoSendHalf Half { get; private set; } = null!;

    public SendTestCodecs Codecs { get; } = new();

    public List<WirePacket> Packets { get; } = [];

    public List<WireFrame> Frames { get; } = [];

    /// <summary>Gets what <see cref="VideoSendHalf.IsSendPaused"/> was each time the half said that it may have changed.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<bool> PausesTold { get; } = new();

    public Action<WirePacket>? Received { get; set; }

    public TimeSpan Now => TimeSpan.FromTicks(Time.GetTimestamp());

    public static RtpCodecParameters VideoCodec(RigOptions options, string? fmtp) => new()
    {
        PayloadType = VideoPayloadType,
        MimeType = options.Encoding == VideoEncoding.Vp8 ? "video/VP8" : "video/H264",
        ClockRate = 90_000,
        SdpFmtpLine = options.Encoding == VideoEncoding.Vp8
            ? fmtp
            : $"profile-level-id=42e01f;packetization-mode={(int)options.Mode}{(fmtp is null ? "" : ";" + fmtp)}",
        RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.FullIntraRequest],
    };

    public static RtpVideoMediaMap Map(RigOptions options, SdpMediaDirection direction = SdpMediaDirection.SendRecv)
    {
        RtpVideoMediaMapStatus status = RtpVideoMediaMap.TryCreate(
            new RtpVideoMediaMapSide { Codecs = [VideoCodec(options, null)] },
            new RtpVideoMediaMapSide { Codecs = [VideoCodec(options, options.PeerFmtp)] },
            RtpVideoNegotiationRole.Offerer,
            direction,
            "1",
            1,
            null,
            out RtpVideoMediaMap? map,
            out string? reason);
        Assert.True(status == RtpVideoMediaMapStatus.Success, reason);
        return map!;
    }

    public static async Task<SendRig> CreateAsync(RigOptions? options = null)
    {
        var rig = new SendRig(options ?? new RigOptions());
        options = rig.options;
        rig.Transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = rig.Path,
            ReadPath = false,
            Keying = RtpKeying.None,
            TimeProvider = rig.Time,
            CanonicalName = "hpd-video-test",
            MaxPacketSize = options.MaxPacketSize,
            Congestion = new RtpCongestionOptions { FixedRate = options.FixedRate, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } },
            Pacer = new RtpPacerOptions { VideoQueueBytes = options.VideoQueueBytes },
        });
        rig.Sender = rig.Transport.AddSender(new RtpSenderInit
        {
            Kind = RtpMediaKind.Video,
            Ssrc = Ssrc,
            Encodings = options.Encodings == 1 ? [new()] : [.. Enumerable.Range(0, options.Encodings).Select(static i => new RtpEncodingParameters { Rid = "r" + i })],
        });
        if (options.Audio)
        {
            rig.Audio = rig.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = AudioSsrc });
        }

        rig.Apply(options.Orientation, rtx: false, mid: "1");
        Func<EncodedVideoFormat, IRtpVideoPacketizer>? packetizers = options.BeforePacket is not { } before ? null : format =>
            new HookedPacketizer(
                format.Encoding == VideoEncoding.Vp8 ? new Vp8RtpPacketizer(0) : new H264RtpPacketizer(format.H264!.Value.Mode),
                before);
        rig.Half = new VideoSendHalf(rig.Sender, Map(options), options.Factory ?? rig.Codecs, options.Send, rig.Time, options.Logger ?? NullLogger.Instance, VideoPipelineMetrics.Get(null), () => Volatile.Write(ref rig.woken, 1), true, packetizers, pausedChanged: () => rig.PausesTold.Enqueue(rig.Half.IsSendPaused), keepSizesAlive: options.KeepSizesAlive, pictureBuffers: options.PictureBuffers);
        await rig.RunAsync(50);
        return rig;
    }

    public void Apply(bool orientation, bool rtx, string mid)
    {
        List<RtpHeaderExtension> extensions =
        [
            new() { Id = 4, Uri = RtpHeaderExtension.MidUri },
            new() { Id = 7, Uri = RtpHeaderExtension.PlayoutDelayUri },
        ];
        if (orientation)
        {
            extensions.Add(new RtpHeaderExtension { Id = 6, Uri = RtpHeaderExtension.VideoOrientationUri });
        }

        if (options.Descriptor)
        {
            extensions.Add(new RtpHeaderExtension { Id = 9, Uri = RtpHeaderExtension.DependencyDescriptorUri });
        }

        List<RtpSenderParameters> senders =
        [
            new() { Sender = Sender, Codec = VideoCodec(options, null), Mid = mid, Rtx = rtx ? new RtpRtxParameters(97) : null },
        ];
        if (Audio is not null)
        {
            senders.Add(new RtpSenderParameters { Sender = Audio, Codec = options.AudioCodec, Mid = "0" });
        }

        Transport.Apply(new RtpTransportParameters { HeaderExtensions = extensions, AllowMixedHeaderExtensions = options.Descriptor, Senders = senders });
    }

    public void Encoding(Func<RtpEncodingParameters, RtpEncodingParameters> change)
    {
        RtpSendParameters parameters = Sender.GetParameters();
        Sender.SetParameters(parameters with { Encodings = [change(parameters.Encodings[0])] });
    }

    public void MaxBitrate(int bits) => Encoding(e => e with { MaxBitrate = bits });

    public void Active(bool active) => Encoding(e => e with { Active = active });

    /// <summary>Lets the clock run, stepping the half when it asked to be called or was woken.</summary>
    public async Task RunAsync(double milliseconds, double tick = 5)
    {
        for (double left = milliseconds; left > 0; left -= tick)
        {
            Time.Advance(TimeSpan.FromMilliseconds(Math.Min(tick, left)));
            await PumpAsync();
        }
    }

    public async Task PumpAsync()
    {
        await IdleAsync();
        for (int i = 0; i < 5; i++)
        {
            if (Interlocked.Exchange(ref woken, 0) == 0 && !(next <= Time.GetTimestamp()))
            {
                break;
            }

            next = Half.Step();
            await IdleAsync();
        }

        Drain();
    }

    /// <summary>Like <see cref="PumpAsync"/> without the reading of what was sent, and without allocating.</summary>
    public void PumpQuietly(double milliseconds)
    {
        Time.Advance(TimeSpan.FromTicks((long)(milliseconds * TimeSpan.TicksPerMillisecond)));
        SpinUntilIdle();
        for (int i = 0; i < 5; i++)
        {
            if (Interlocked.Exchange(ref woken, 0) == 0 && !(next <= Time.GetTimestamp()))
            {
                break;
            }

            next = Half.Step();
            SpinUntilIdle();
        }
    }

    private void SpinUntilIdle()
    {
        long started = Environment.TickCount64;
        while (!Transport.EgressIdle || !Transport.AllocationsDelivered || !Sender.KeyFrameRequestsDelivered)
        {
            if (Environment.TickCount64 - started > 20_000)
            {
                throw new TimeoutException("The send loop did not go idle.");
            }

            Thread.Yield();
        }
    }

    public async Task IdleAsync()
    {
        long started = Environment.TickCount64;
        // A held key frame request is served by a timer of the fake clock but reaches the half on a pool thread: the clock does not move on before.
        for (int spins = 0; !Transport.EgressIdle || !Transport.AllocationsDelivered || !Sender.KeyFrameRequestsDelivered; spins++)
        {
            Assert.True(Environment.TickCount64 - started < 20_000, "The send loop did not go idle.");
            if (spins > 100)
            {
                await Task.Yield();
            }
            else
            {
                Thread.SpinWait(20);
            }
        }
    }

    /// <summary>Writes a frame of one grey level and lets the half act on it.</summary>
    public async Task WriteAsync(
        int width = 640,
        int height = 360,
        TimeSpan? capture = null,
        VideoRotation rotation = VideoRotation.None,
        byte level = 128,
        VideoPixelFormat format = VideoPixelFormat.I420)
    {
        Assert.True(Write(width, height, capture, rotation, level, format));
        await PumpAsync();
    }

    public bool Write(
        int width = 640,
        int height = 360,
        TimeSpan? capture = null,
        VideoRotation rotation = VideoRotation.None,
        byte level = 128,
        VideoPixelFormat format = VideoPixelFormat.I420)
    {
        var shape = new VideoFrameFormat { PixelFormat = format, Width = width, Height = height };
        if (picture.Length < shape.ByteLength)
        {
            picture = new byte[shape.ByteLength];
        }

        picture.AsSpan().Fill(level);
        VideoFrame frame = VideoFrame.CreateContiguous(shape, picture);
        return Half.TryWrite(new VideoFrame
        {
            Format = shape,
            Y = frame.Y,
            U = frame.U,
            V = frame.V,
            Rotation = rotation,
            CaptureTime = capture,
        });
    }

    /// <summary>A source at <paramref name="rate"/> frames a second for a while.</summary>
    public async Task SourceAsync(double seconds, int width = 640, int height = 360, double rate = 30)
    {
        for (int i = 0; i < (int)Math.Round(seconds * rate); i++)
        {
            await WriteAsync(width, height);
            await RunAsync(1000 / rate);
        }
    }

    public async Task PliAsync() => await RequestAsync(Rtcp(0x81, Peer, Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault()));

    /// <summary>A PLI that reaches the half, which is not stepped for it yet.</summary>
    public async Task PliWithoutStepAsync()
    {
        long had = Half.KeyFrameRequestsReceived;
        Inject(Rtcp(0x81, Peer, Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault()));
        long started = Environment.TickCount64;
        while (Half.KeyFrameRequestsReceived == had)
        {
            Assert.True(Environment.TickCount64 - started < 20_000, "The request did not reach the half.");
            await Task.Yield();
        }
    }

    public async Task FirAsync()
    {
        byte[] fir = new byte[20];
        fir[0] = 0x84;
        fir[1] = 206;
        BinaryPrimitives.WriteUInt16BigEndian(fir.AsSpan(2), 4);
        BinaryPrimitives.WriteUInt32BigEndian(fir.AsSpan(4), Peer);
        BinaryPrimitives.WriteUInt32BigEndian(fir.AsSpan(12), Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        fir[16] = ++firSequence;
        await RequestAsync(fir);
    }

    public async Task NackAsync(ushort sequence)
    {
        byte[] nack = new byte[16];
        nack[0] = 0x81;
        nack[1] = 205;
        BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(2), 3);
        BinaryPrimitives.WriteUInt32BigEndian(nack.AsSpan(4), Peer);
        BinaryPrimitives.WriteUInt32BigEndian(nack.AsSpan(8), Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(12), sequence);
        Inject(nack);
        await RunAsync(20);
    }

    public IEnumerable<WireFrame> FramesSince(int count) => Frames.Skip(count);

    public bool IsKeyFrame(WireFrame frame) => Codecs.Inputs.Single(input => input.RtpTimestamp == frame.Timestamp).KeyFrame;

    public int KeyFramesSent => Frames.Count(IsKeyFrame);

    public async ValueTask DisposeAsync()
    {
        Half.Stop();
        Half.Close();
        await Transport.DisposeAsync();
    }

    private static byte[] Rtcp(byte first, uint sender, uint media)
    {
        byte[] packet = new byte[12];
        packet[0] = first;
        packet[1] = 206;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), sender);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), media);
        return packet;
    }

    private async Task RequestAsync(byte[] feedback)
    {
        long served = Sender.GetStatistics(0).KeyFrameRequestsServed;
        long had = Half.KeyFrameRequestsReceived;
        Inject(feedback);
        if (Sender.GetStatistics(0).KeyFrameRequestsServed > served)
        {
            long started = Environment.TickCount64;
            while (Half.KeyFrameRequestsReceived == had)
            {
                Assert.True(Environment.TickCount64 - started < 20_000, "The request did not reach the half.");
                await Task.Yield();
            }
        }

        await PumpAsync();
    }

    private void Inject(byte[] feedback)
    {
        // A compound packet starts with a report (RFC 3550 section 6.1): an empty receiver report.
        byte[] datagram = new byte[8 + feedback.Length];
        datagram[0] = 0x80;
        datagram[1] = 201;
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(4), Peer);
        feedback.CopyTo(datagram, 8);
        Transport.ProcessDatagram(datagram, datagram.Length, null);
    }

    private void Drain()
    {
        for (; read < Path.Count; read++)
        {
            byte[] datagram = Path[read];
            if ((datagram[1] & 0x7F) is >= 64 and <= 95 || (datagram[1] & 0x7F) != VideoPayloadType || (datagram[0] & 0x20) != 0)
            {
                continue;
            }

            WirePacket packet = Parse(datagram);
            Packets.Add(packet);
            WireFrame? last = Frames.Count > 0 ? Frames[^1] : null;
            if (last is null || last.Timestamp != packet.Timestamp || last.Packets[0].Ssrc != packet.Ssrc)
            {
                Frames.Add(last = new WireFrame(packet.Timestamp, [], Now));
            }

            last.Packets.Add(packet);
            Received?.Invoke(packet);
        }
    }

    private static WirePacket Parse(byte[] datagram)
    {
        int at = 12;
        int? rotation = null;
        byte[]? delay = null;
        byte[]? descriptor = null;
        if ((datagram[0] & 0x10) != 0)
        {
            bool twoByte = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(at)) == 0x1000;
            int end = at + 4 + (BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(at + 2)) * 4);
            for (int i = at + 4; i < end;)
            {
                if (datagram[i] == 0)
                {
                    i++;
                    continue;
                }

                int id = twoByte ? datagram[i] : datagram[i] >> 4;
                int length = twoByte ? datagram[i + 1] : (datagram[i] & 0x0F) + 1;
                i += twoByte ? 2 : 1;
                if (id == 6)
                {
                    rotation = (datagram[i] & 3) * 90;
                }
                else if (id == 7)
                {
                    delay = datagram.AsSpan(i, length).ToArray();
                }
                else if (id == 9)
                {
                    descriptor = datagram.AsSpan(i, length).ToArray();
                }

                i += length;
            }

            at = end;
        }

        return new WirePacket(
            BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(8)),
            BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2)),
            BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4)),
            (datagram[1] & 0x80) != 0,
            datagram.AsSpan(at).ToArray(),
            rotation,
            delay,
            descriptor,
            datagram.Length);
    }
}

/// <summary>The receiving parts over what left the sender: every frame is checked by the checking decoder.</summary>
internal sealed class SendPeer(SendRig rig, VideoEncoding encoding, H264PacketizationMode mode)
{
    private readonly CheckingDecoder decoder = new(encoding, rig.Codecs.Frames);
    private readonly List<uint> ended = [];
    private VideoFrameAssembler? assembler;
    private uint ssrc;
    private long highest;

    public int LastId => decoder.LastId;

    public int Count => decoder.Count;

    public VideoFrameAssembler? Assembler => assembler;

    public void Receive(WirePacket packet)
    {
        if (assembler is null || packet.Ssrc != ssrc)
        {
            if (ended.Contains(packet.Ssrc))
            {
                return;
            }

            // Another SSRC is another stream: the receiver starts again.
            if (assembler is not null)
            {
                ended.Add(ssrc);
            }

            ssrc = packet.Ssrc;
            highest = packet.Sequence;
            assembler = new VideoFrameAssembler(TestSender.Format(new StreamShape { Encoding = encoding, Mode = mode }));
        }

        long sequence = highest + (short)(packet.Sequence - (ushort)highest);
        highest = Math.Max(highest, sequence);
        assembler.Insert(new VideoRtpPacket
        {
            SequenceNumber = sequence,
            Timestamp = packet.Timestamp,
            Marker = packet.Marker,
            Payload = packet.Payload,
            Arrival = DateTimeOffset.UnixEpoch + rig.Now,
        });
        while (assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame))
        {
            decoder.Decode(frame);
            assembler.Tracker.Decoded(frame);
            assembler.Recycle(frame);
        }
    }
}
