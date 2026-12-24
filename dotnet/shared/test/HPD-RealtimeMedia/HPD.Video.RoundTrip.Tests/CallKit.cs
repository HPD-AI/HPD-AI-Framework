#nullable enable

using System.Buffers.Binary;
using System.Net;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Video.Codecs;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>A codec of a section and its packetization mode.</summary>
public enum Wire
{
    Vp8,
    H264Mode0,
    H264Mode1,
}

/// <summary>A path that holds what one transport sends, in buffers of its own, until the test carries it to the other.</summary>
internal sealed class QueuePath : IDatagramPath
{
    private const int Slots = 2048;

    private readonly byte[][] buffers = [.. Enumerable.Range(0, Slots).Select(static _ => new byte[1600])];
    private readonly int[] lengths = new int[Slots];
    private readonly object gate = new();
    private int head;
    private int count;

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = false });

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (count == Slots)
            {
                throw new InvalidOperationException("The test does not carry datagrams fast enough.");
            }

            int at = (head + count) % Slots;
            payload.Span.CopyTo(buffers[at]);
            lengths[at] = payload.Length;
            count++;
        }

        return ValueTask.CompletedTask;
    }

    public bool TryTake(byte[] into, out int length)
    {
        lock (gate)
        {
            if (count == 0)
            {
                length = 0;
                return false;
            }

            length = lengths[head];
            buffers[head].AsSpan(0, length).CopyTo(into);
            head = (head + 1) % Slots;
            count--;
            return true;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>The clear header of an SRTP packet on the wire (RFC 3711 section 3.1).</summary>
internal readonly record struct WirePacket(byte PayloadType, bool Marker, ushort Sequence, uint Timestamp, int Length);

/// <summary>Keys of the two ends of an SRTP loopback (SDES, RFC 4568): what one sends the other receives.</summary>
internal static class SrtpKeys
{
    public static (RtpKeying Left, RtpKeying Right) Pair()
    {
        byte[] first = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139");
        byte[] second = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        byte[] salt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6");
        var options = new SrtpPacketProtectionOptions { ReplayWindowSize = 1024 };
        return (Keying(first, second), Keying(second, first));

        RtpKeying Keying(byte[] outbound, byte[] inbound) => RtpKeying.Sdes(
            new SrtpProtectionMaterial
            {
                Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
                OutboundMasterKey = outbound,
                OutboundMasterSalt = salt,
                InboundMasterKey = inbound,
                InboundMasterSalt = salt,
            },
            options);
    }
}

/// <summary>What a section negotiates.</summary>
internal sealed record Section
{
    public const byte Vp8PayloadType = 96;
    public const byte H264Mode1PayloadType = 97;
    public const byte H264Mode0PayloadType = 100;
    private const byte RtxOffset = 20;

    public required Wire Wire { get; init; }

    public bool Nack { get; init; } = true;

    public bool Rtx { get; init; } = true;

    public bool Orientation { get; init; }

    /// <summary>What the receiving side adds to its fmtp: the limits the sender must keep.</summary>
    public string? ReceiverFmtp { get; init; }

    public byte PayloadType => Wire switch
    {
        Wire.Vp8 => Vp8PayloadType,
        Wire.H264Mode1 => H264Mode1PayloadType,
        _ => H264Mode0PayloadType,
    };

    public byte RtxPayloadType => (byte)(PayloadType + RtxOffset);

    public RtpVideoMediaMap Map(bool sending, RtpVideoMediaMap? previous = null)
    {
        var sender = new RtpVideoMediaMapSide { Codecs = Codecs(null) };
        var receiver = new RtpVideoMediaMapSide { Codecs = Codecs(ReceiverFmtp) };
        RtpVideoMediaMapStatus status = RtpVideoMediaMap.TryCreate(
            sending ? sender : receiver,
            sending ? receiver : sender,
            sending ? RtpVideoNegotiationRole.Offerer : RtpVideoNegotiationRole.Answerer,
            sending ? SdpMediaDirection.SendOnly : SdpMediaDirection.RecvOnly,
            "v",
            1,
            previous,
            out RtpVideoMediaMap? map,
            out string? reason);
        Assert.True(status == RtpVideoMediaMapStatus.Success, reason);
        return map!;
    }

    public RtpTransportParameters Parameters(RtpVideoMediaMap map, RtpSender? sender, RtpReceiver? receiver)
    {
        RtpTransportParameters parameters = map.CreateTransportParameters(sender, receiver);
        return Orientation
            ? parameters with { HeaderExtensions = [new RtpHeaderExtension { Id = 6, Uri = RtpHeaderExtension.VideoOrientationUri }] }
            : parameters;
    }

    private RtpCodecParameters[] Codecs(string? extra)
    {
        List<RtpRtcpFeedback> feedback = [RtpRtcpFeedback.PictureLossIndication];
        if (Nack)
        {
            feedback.Add(RtpRtcpFeedback.Nack);
        }

        string? fmtp = Wire == Wire.Vp8
            ? extra
            : $"profile-level-id=42e01f;packetization-mode={(Wire == Wire.H264Mode1 ? 1 : 0)};level-asymmetry-allowed=1";
        if (Wire != Wire.Vp8 && extra is not null)
        {
            fmtp = extra + $";packetization-mode={(Wire == Wire.H264Mode1 ? 1 : 0)};level-asymmetry-allowed=1";
        }

        var media = new RtpCodecParameters
        {
            PayloadType = PayloadType,
            MimeType = Wire == Wire.Vp8 ? "video/VP8" : "video/H264",
            ClockRate = 90000,
            SdpFmtpLine = fmtp,
            RtcpFeedback = [.. feedback],
        };
        return Rtx
            ? [media, new RtpCodecParameters { PayloadType = RtxPayloadType, MimeType = "video/rtx", ClockRate = 90000, SdpFmtpLine = $"apt={PayloadType}" }]
            : [media];
    }
}

/// <summary>A picture the receiving pipeline delivered.</summary>
internal sealed record Delivered(uint Rtp, int Width, int Height, VideoRotation Rotation, double Psnr, bool Discontinuity, VideoEncoding Encoding);

/// <summary>
/// One video pipeline that sends and one that receives, over two real transports with SRTP and the real codecs, stepped on
/// fake time and joined by paths the test carries, so a run depends on nothing but the test.
/// </summary>
internal sealed class Call : IAsyncDisposable
{
    public const double FrameMilliseconds = 1000.0 / 30;

    private const uint SenderSsrc = 0x1111;
    private const int NoPacketAfterMilliseconds = 100;

    private readonly byte[] datagram = new byte[1600];
    private readonly QueuePath[] paths = [new(), new()];
    private long? sendDue;
    private long? receiveDue;
    private ValueTask<RtpIncomingPacket?> read;
    private readonly Sink sink;
    private VideoFrame source;

    private Call(Section section, RealCodecs real, bool records, int width, int height, VideoDegradationPreference? degradation)
    {
        Section = section;
        Real = real;
        Recording = records ? new RecordingCodecs(real) : null;
        sink = new Sink(this);
        source = TestPattern.Create(width, height);
        (RtpKeying left, RtpKeying right) = SrtpKeys.Pair();
        SenderTransport = Transport(paths[0], left);
        ReceiverTransport = Transport(paths[1], right);
        Sender = SenderTransport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Ssrc = SenderSsrc });
        Receiver = ReceiverTransport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
        read = Receiver.ReadAsync();
        RtpVideoMediaMap sending = section.Map(sending: true);
        RtpVideoMediaMap receiving = section.Map(sending: false);
        SenderTransport.Apply(section.Parameters(sending, Sender, null));
        ReceiverTransport.Apply(section.Parameters(receiving, null, Receiver));
        IVideoCodecFactory codecs = (IVideoCodecFactory?)Recording ?? real;
        Sending = VideoPipeline.Start(new VideoPipelineOptions
        {
            Sender = Sender,
            MediaMap = sending,
            Codecs = codecs,
            Send = new VideoSendOptions { Degradation = degradation },
            TimeProvider = Time,
            Stepped = true,
        });
        Receiving = VideoPipeline.Start(new VideoPipelineOptions
        {
            Receiver = Receiver,
            MediaMap = receiving,
            Codecs = codecs,
            InboundSink = sink,
            TimeProvider = Time,
            Stepped = true,
        });
    }

    public Section Section { get; private set; }

    public RealCodecs Real { get; }

    public RecordingCodecs? Recording { get; }

    public RecordingCodecs Codecs => Recording!;

    public ManualTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));

    public RtpTransport SenderTransport { get; }

    public RtpTransport ReceiverTransport { get; }

    public RtpSender Sender { get; }

    public RtpReceiver Receiver { get; }

    public VideoPipeline Sending { get; }

    public VideoPipeline Receiving { get; }

    public List<Delivered> Delivered { get; } = [];

    public int DeliveredCount { get; private set; }

    /// <summary>Gets or sets which packets of the sender the wire loses.</summary>
    public Func<WirePacket, bool>? Lose { get; set; }

    public int Lost { get; private set; }

    /// <summary>Gets the RTP packets the sender put on the wire, lost ones included.</summary>
    public int PacketsSent { get; private set; }

    /// <summary>Gets the packets of the repair payload type among them.</summary>
    public int RepairsSent { get; private set; }

    public int LongestPacket { get; private set; }

    public VideoRotation Rotation { get; set; }

    public static Call Start(
        Section section,
        bool records = true,
        int width = 640,
        int height = 360,
        VideoDegradationPreference? degradation = null,
        Wire? also = null)
    {
        bool vp8 = section.Wire == Wire.Vp8 || also == Wire.Vp8;
        bool h264 = section.Wire != Wire.Vp8 || also is Wire.H264Mode0 or Wire.H264Mode1;
        return new Call(section, new RealCodecs(vp8, h264), records, width, height, degradation);
    }

    /// <summary>Sets the sender's encoding, as an application does (W3C setParameters).</summary>
    public void Encoding(int? maxBitrate = null, double? scaleDownBy = null)
    {
        RtpSendParameters parameters = Sender.GetParameters();
        Sender.SetParameters(parameters with
        {
            Encodings = [parameters.Encodings[0] with { MaxBitrate = maxBitrate, ScaleResolutionDownBy = scaleDownBy }],
        });
        Pump();
    }

    public void SourceSize(int width, int height) => source = TestPattern.Create(width, height);

    /// <summary>Gets the source picture of frame <paramref name="index"/>, valid until the next is drawn.</summary>
    public VideoFrame Picture(int index) => TestPattern.Draw(source, index);

    /// <summary>Writes source frame <paramref name="index"/> and lets one frame time pass.</summary>
    public void Frame(int index)
    {
        Write(index);
        Run(FrameMilliseconds);
    }

    public void Write(int index)
    {
        VideoFrame drawn = TestPattern.Draw(source, index);

        // No capture time: the pipeline takes the time of the write, which the fake clock sets.
        var frame = new VideoFrame
        {
            Format = drawn.Format,
            Y = drawn.Y,
            U = drawn.U,
            V = drawn.V,
            Rotation = Rotation,
        };
        Assert.True(Sending.OutboundVideo!.TryWrite(frame));
    }

    /// <summary>Takes a renegotiated section: both transports, then both pipelines.</summary>
    public void Renegotiate(Section next)
    {
        Section = next;
        RtpVideoMediaMap sending = next.Map(sending: true, Sending.MediaMap);
        RtpVideoMediaMap receiving = next.Map(sending: false, Receiving.MediaMap);
        SenderTransport.Apply(next.Parameters(sending, Sender, null));
        ReceiverTransport.Apply(next.Parameters(receiving, null, Receiver));
        Sending.Update(sending);
        Receiving.Update(receiving);
        Pump();
    }

    public void Run(double milliseconds)
    {
        const double Tick = FrameMilliseconds / 4;
        for (double left = milliseconds; left > 0.001; left -= Tick)
        {
            Time.Advance(TimeSpan.FromMilliseconds(Math.Min(Tick, left)));
            Pump();
        }
    }

    public void Pump()
    {
        for (int round = 0; ; round++)
        {
            Require(round < 100, "The two sides never come to rest.");
            bool worked = false;
            Settle();
            if (Sending.TakeSendWake() || sendDue <= Time.GetTimestamp())
            {
                sendDue = Sending.Send!.Step();
                worked = true;
            }

            Settle();
            worked |= Carry(0);
            if (Receiving.TakeReceiveWake() || receiveDue <= Time.GetTimestamp())
            {
                receiveDue = Receiving.Receive!.Step();
                worked = true;
            }

            Settle();
            worked |= Carry(1);
            if (!worked)
            {
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Sending.DisposeAsync();
        await Receiving.DisposeAsync();
        await SenderTransport.DisposeAsync();
        await ReceiverTransport.DisposeAsync();
        Real.Dispose();
    }

    private RtpTransport Transport(QueuePath path, RtpKeying keying) => RtpTransport.Create(new RtpTransportOptions
    {
        Path = path,
        ReadPath = false,
        Keying = keying,
        TimeProvider = Time,
        CanonicalName = "hpd-video-roundtrip",

        // RTCP timing is jittered at random (RFC 3550 section 6.3.1), and a run must depend on the test alone. A call that is not
        // recorded has its allocations measured: its reports are far apart, so that they are not what is measured.
        RandomSource = static () => 0.5,
        Rtcp = Recording is null ? new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) } : new RtpRtcpOptions(),
        Congestion = new RtpCongestionOptions { FixedRate = 10_000_000, CircuitBreaker = new RtpCircuitBreakerOptions { DisabledForTesting = true } },
    });

    // xUnit's assertions allocate when they format, and the allocation test goes through here.
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    // The transports send from loops on the thread pool, and tell the sending pipeline its allocation there. Whether the first picture
    // was sent hung on that, and every later one was then a picture off.
    private void Settle()
    {
        long from = Environment.TickCount64;
        while (!SenderTransport.AllocationsDelivered || !SenderTransport.EgressIdle || SenderTransport.FeedbackBuffersOutstanding != 0 ||
            !ReceiverTransport.EgressIdle || ReceiverTransport.FeedbackBuffersOutstanding != 0)
        {
            Require(Environment.TickCount64 - from < 20_000, "A send loop did not go idle.");
            Thread.Yield();
        }
    }

    private bool Carry(int from)
    {
        bool any = false;
        RtpTransport to = from == 0 ? ReceiverTransport : SenderTransport;
        while (paths[from].TryTake(datagram, out int length))
        {
            any = true;

            // RFC 5761: the second octet of RTCP is 192 to 223.
            bool rtcp = datagram[1] is >= 192 and <= 223;
            if (!rtcp && from == 0)
            {
                var packet = new WirePacket(
                    (byte)(datagram[1] & 0x7F),
                    (datagram[1] & 0x80) != 0,
                    BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(2)),
                    BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4)),
                    length);
                PacketsSent++;
                RepairsSent += packet.PayloadType == Section.RtxPayloadType ? 1 : 0;
                LongestPacket = Math.Max(LongestPacket, length);
                if (Lose?.Invoke(packet) == true)
                {
                    Lost++;
                    continue;
                }
            }

            to.ProcessDatagram(datagram, length, null);
            if (from == 1)
            {
                // The sender tells of a request it serves on the thread pool; the step that follows has to know of it.
                for (long started = Environment.TickCount64;
                    Sending.Send!.KeyFrameRequestsReceived < Sender.Statistics.KeyFrameRequestsServed;
                    Thread.Yield())
                {
                    Require(Environment.TickCount64 - started < 20_000, "A request did not reach the sending side.");
                }

                continue;
            }

            Read();
        }

        return any;
    }

    // What the receive loop does. The transport completes a waiting read on the thread pool, so it is waited for. A datagram
    // that gives the receiver no packet (padding, a second copy) leaves the read waiting, which the bound ends.
    private void Read()
    {
        for (long from = Environment.TickCount64; !read.IsCompleted; Thread.Yield())
        {
            if (Environment.TickCount64 - from >= NoPacketAfterMilliseconds)
            {
                ReadsWithoutPacket++;
                return;
            }
        }

        do
        {
            using (RtpIncomingPacket received = read.Result!.Value)
            {
                Receiving.Receive!.OnPacket(received);
            }

            read = Receiver.ReadAsync();
        }
        while (read.IsCompleted);
    }

    /// <summary>Gets the datagrams after which the receiver had no packet.</summary>
    public int ReadsWithoutPacket { get; private set; }

    private void Take(in OwnedVideoFrame frame)
    {
        DeliveredCount++;
        if (Recording is { } recording)
        {
            VideoFrame picture = frame.Frame;
            EncodedRecord sent = recording.ByRtp[picture.RtpTimestamp!.Value];
            Delivered.Add(new Delivered(
                sent.Rtp,
                picture.Format.Width,
                picture.Format.Height,
                picture.Rotation,
                TestPattern.LumaPsnr(sent.InputLuma, sent.InputWidth, sent.InputHeight, picture),
                (picture.Flags & VideoFrameFlags.Discontinuity) != 0,
                sent.Encoding));
        }

        frame.Dispose();
    }

    private sealed class Sink(Call owner) : IOwnedVideoFrameSink
    {
        public bool TryWrite(in OwnedVideoFrame frame)
        {
            owner.Take(frame);
            return true;
        }
    }
}
