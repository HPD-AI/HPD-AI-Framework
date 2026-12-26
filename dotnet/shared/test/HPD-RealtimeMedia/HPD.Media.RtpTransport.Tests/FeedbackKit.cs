#nullable enable

using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtcp.Twcc;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>Records what the transport tells the congestion controller (design sections 3.3 and 3.10).</summary>
internal sealed class RecordingSink : ICongestionFeedbackSink
{
    private readonly object gate = new();

    public List<SentPacket> Sent { get; } = [];

    public List<long> NotSent { get; } = [];

    public List<(FeedbackObservation[] Observations, ObservationMatching Matching, long Ticks)> Feedback { get; } = [];

    public List<LossObservation> Losses { get; } = [];

    public List<ReportBlockObservation> Blocks { get; } = [];

    public List<long> RemoteLimits { get; } = [];

    public List<TimeSpan> RoundTrips { get; } = [];

    public List<(long Ticks, int Size)> RtcpReceived { get; } = [];

    public void OnPacketSent(in SentPacket packet)
    {
        lock (gate)
        {
            Sent.Add(packet);
        }
    }

    public void OnPacketNotSent(long transportSequence)
    {
        lock (gate)
        {
            NotSent.Add(transportSequence);
        }
    }

    public void OnCongestionFeedback(ReadOnlySpan<FeedbackObservation> observations, ObservationMatching matching, long feedbackTicks)
    {
        lock (gate)
        {
            Feedback.Add((observations.ToArray(), matching, feedbackTicks));
        }
    }

    public void OnLossReport(in LossObservation report)
    {
        lock (gate)
        {
            Losses.Add(report);
        }
    }

    public void OnReportBlock(in ReportBlockObservation block)
    {
        lock (gate)
        {
            Blocks.Add(block);
        }
    }

    public void OnRemoteBitrateLimit(long bitsPerSecond)
    {
        lock (gate)
        {
            RemoteLimits.Add(bitsPerSecond);
        }
    }

    public void OnRoundTripTime(TimeSpan roundTrip)
    {
        lock (gate)
        {
            RoundTrips.Add(roundTrip);
        }
    }

    public void OnRtcpReceived(long ticks, int sizeBytes)
    {
        lock (gate)
        {
            RtcpReceived.Add((ticks, sizeBytes));
        }
    }

    public SentPacket[] SentSnapshot()
    {
        lock (gate)
        {
            return [.. Sent];
        }
    }

    public FeedbackObservation[] AllObservations()
    {
        lock (gate)
        {
            return [.. Feedback.SelectMany(static f => f.Observations)];
        }
    }
}

/// <summary>One transport with transport-cc (or another mechanism) negotiated, on fake time, with plain RTP so every packet can be read.</summary>
internal sealed class FeedbackKit : IAsyncDisposable
{
    public const int AudioLevelId = 1;
    public const int SequenceId = 3;
    public const int MidId = 4;
    public const int AbsoluteSendTimeId = 5;
    public const int SequenceV2Id = 6;

    public required ManualTimeProvider Time { get; init; }

    public required FakePath Path { get; init; }

    public required RtpTransport Transport { get; init; }

    public required RtpSender Sender { get; init; }

    public required RtpReceiver Receiver { get; init; }

    public required RecordingSink Sink { get; init; }

    public bool SinkAttached { get; init; }

    public static RtpHeaderExtension[] Extensions(bool v1 = true, bool v2 = false, bool absoluteSendTime = false, RtpHeaderExtensionDirection direction = RtpHeaderExtensionDirection.SendReceive)
    {
        var list = new List<RtpHeaderExtension>
        {
            new() { Id = AudioLevelId, Uri = RtpHeaderExtension.AudioLevelUri },
            new() { Id = MidId, Uri = RtpHeaderExtension.MidUri }
        };
        if (v1)
        {
            list.Add(new RtpHeaderExtension { Id = SequenceId, Uri = RtpHeaderExtension.TransportSequenceNumberUri, Direction = direction });
        }

        if (v2)
        {
            list.Add(new RtpHeaderExtension { Id = SequenceV2Id, Uri = RtpHeaderExtension.TransportSequenceNumberV2Uri, Direction = direction });
        }

        if (absoluteSendTime)
        {
            list.Add(new RtpHeaderExtension { Id = AbsoluteSendTimeId, Uri = RtpHeaderExtension.AbsoluteSendTimeUri });
        }

        return [.. list];
    }

    public static RtpCodecParameters Opus(params RtpRtcpFeedback[] feedback) => new()
    {
        PayloadType = 111,
        MimeType = "audio/opus",
        ClockRate = 48000,
        Channels = 2,
        RtcpFeedback = feedback
    };

    public static RtpTransportParameters Parameters(
        RtpSender sender,
        RtpReceiver receiver,
        RtpRtcpFeedback[] feedback,
        RtpHeaderExtension[] extensions,
        bool reducedSize = false,
        uint peerSsrc = Wire.PeerSsrc) => new()
    {
        HeaderExtensions = extensions,
        ReducedSizeRtcp = reducedSize,
        Senders = [new RtpSenderParameters { Sender = sender, Codec = Opus(feedback), Mid = "0" }],
        Receivers = [new RtpReceiverParameters { Receiver = receiver, Codecs = [Opus(feedback)], Mid = "0", RemoteSources = [new RtpRemoteSource(peerSsrc)] }]
    };

    public static FeedbackKit Create(
        RtpRtcpFeedback[]? feedback = null,
        RtpHeaderExtension[]? extensions = null,
        bool reducedSize = false,
        ManualTimeProvider? time = null,
        RtpKeying? keying = null,
        uint localSsrc = Wire.LocalSsrc,
        uint peerSsrc = Wire.PeerSsrc,
        FakePath? path = null,
        bool attachSink = true,
        int sessionBandwidth = 1_000_000,
        TimeSpan? rtcpInterval = null,
        Func<double>? random = null,
        IMeterFactory? meterFactory = null)
    {
        time ??= new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        path ??= new FakePath();
        RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = keying ?? RtpKeying.None,
            TimeProvider = time,
            CanonicalName = "hpd-feedback",
            Rtcp = new RtpRtcpOptions { Interval = rtcpInterval ?? TimeSpan.FromSeconds(5), SessionBandwidth = sessionBandwidth },
            RandomSource = random ?? (static () => 0.5),
            MeterFactory = meterFactory
        });
        path.SenderIdle = () => transport.EgressIdle;
        var sink = new RecordingSink();
        if (attachSink)
        {
            transport.CongestionSink = sink;
        }

        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = localSsrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(Parameters(sender, receiver, feedback ?? [RtpRtcpFeedback.TransportCc], extensions ?? Extensions(), reducedSize, peerSsrc));
        return new FeedbackKit { Time = time, Path = path, Transport = transport, Sender = sender, Receiver = receiver, Sink = sink, SinkAttached = attachSink };
    }

    /// <summary>Sends one audio packet and waits until the egress loop put it on the path.</summary>
    public async Task SendAsync(uint timestamp, int payloadLength = 20)
    {
        int before = Path.SentCount;
        int reported = Sink.SentSnapshot().Length;
        Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[payloadLength], Timestamp = timestamp });
        await Path.WaitForSentAsync(before + 1);
        if (SinkAttached)
        {
            // The egress loop tells the sink after the path took the packet.
            await SequencerTests.WaitUntilAsync(() => Sink.SentSnapshot().Length > reported);
        }
    }

    /// <summary>Delivers one RTP packet of the peer that carries a transport-wide sequence number (draft-01) as one-byte element 3.</summary>
    public void ReceivePacket(ushort rtpSequence, ushort transportSequence, uint? ssrc = null, int id = SequenceId)
    {
        byte[] extension = Wire.OneByteExtension((id, [(byte)(transportSequence >> 8), (byte)transportSequence]));
        byte[] packet = Wire.Rtp(ssrc ?? Wire.PeerSsrc, rtpSequence, rtpSequence * 960u, extension: extension);
        byte[] copy = packet.ToArray();
        Transport.ProcessDatagram(copy, copy.Length);
    }

    /// <summary>Delivers an RTP packet that carries the <c>transport-wide-cc-02</c> element with a feedback request (the four-byte form).</summary>
    public void ReceiveV2Request(ushort rtpSequence, ushort transportSequence, int requestCount, bool timing = true)
    {
        ushort request = (ushort)((timing ? 0x8000 : 0) | requestCount);
        byte[] extension = Wire.OneByteExtension((SequenceV2Id, [(byte)(transportSequence >> 8), (byte)transportSequence, (byte)(request >> 8), (byte)request]));
        byte[] copy = Wire.Rtp(Wire.PeerSsrc, rtpSequence, rtpSequence * 960u, extension: extension);
        Transport.ProcessDatagram(copy, copy.Length);
    }

    /// <summary>Delivers an RTP packet that carries the <c>transport-wide-cc-02</c> element without a request (the two-byte form).</summary>
    public void ReceiveV2(ushort rtpSequence, ushort transportSequence)
    {
        byte[] extension = Wire.OneByteExtension((SequenceV2Id, [(byte)(transportSequence >> 8), (byte)transportSequence]));
        byte[] copy = Wire.Rtp(Wire.PeerSsrc, rtpSequence, rtpSequence * 960u, extension: extension);
        Transport.ProcessDatagram(copy, copy.Length);
    }

    /// <summary>Delivers an RTP packet of <paramref name="ssrc"/> with <paramref name="rtpSequence"/>, no extension (RFC 8888 needs none).</summary>
    public void ReceiveRtp(uint ssrc, ushort rtpSequence) => ReceivePlain(rtpSequence, ssrc);

    /// <summary>Delivers an RTP packet of the peer without any transport sequence number.</summary>
    public void ReceivePlain(ushort rtpSequence, uint? ssrc = null)
    {
        byte[] copy = Wire.Rtp(ssrc ?? Wire.PeerSsrc, rtpSequence, rtpSequence * 960u);
        Transport.ProcessDatagram(copy, copy.Length);
    }

    /// <summary>
    /// Waits until the egress loop sent everything queued. What a timer or a call queued was queued before this, so the packet a test expects is
    /// on the path when it returns.
    /// </summary>
    public Task SettleAsync() => Path.WaitForSenderIdleAsync();

    /// <summary>Gets the RTCP packets sent so far (plain), split into their packets.</summary>
    public List<byte[]> SentRtcp()
    {
        var packets = new List<byte[]>();
        foreach (byte[] datagram in Path.Sent)
        {
            if (Wire.IsRtcp(datagram))
            {
                packets.Add(datagram);
            }
        }

        return packets;
    }

    /// <summary>Gets every RTCP packet of every sent RTCP datagram, in order, each with its type byte and format.</summary>
    public List<(byte Type, int Format, byte[] Bytes)> SentRtcpPackets()
    {
        var all = new List<(byte, int, byte[])>();
        foreach (byte[] datagram in SentRtcp())
        {
            var enumerator = new RtcpCompoundPacketEnumerator(datagram);
            while (enumerator.MoveNext())
            {
                RtcpPacketView view = enumerator.Current;
                all.Add(((byte)view.PacketType, view.Packet[0] & 0x1F, view.Packet.ToArray()));
            }
        }

        return all;
    }

    /// <summary>Gets the transport-wide sequence numbers (16 bits) of the RTP packets sent so far.</summary>
    public List<ushort> SentTransportSequences(int id = SequenceId)
    {
        RtpHeaderExtensionMap map = Transport.ExtensionMap;
        var sequences = new List<ushort>();
        foreach (byte[] datagram in Path.Sent)
        {
            if (Wire.IsRtcp(datagram))
            {
                continue;
            }

            Assert.True(RtpWire.TryParse(datagram, out RtpWireView view));
            RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(map, datagram, view);
            if (extensions.HasTransportSequence)
            {
                sequences.Add(extensions.TransportSequence);
            }
        }

        return sequences;
    }

    public async ValueTask DisposeAsync() => await Transport.DisposeAsync();
}

/// <summary>Builds feedback packets by hand for the tests that feed a sender.</summary>
internal static class FeedbackWire
{
    /// <summary>One transport-cc feedback packet: the statuses are (received, delta in 250 us units) in sequence order.</summary>
    public static byte[] TransportCc(uint sender, uint media, ushort baseSequence, uint reference64, byte count, params (bool Received, int Delta)[] statuses)
    {
        byte[] destination = new byte[1200];
        byte[] scratch = new byte[1200];
        Assert.Equal(RtcpPacketStatus.Success, RtcpTwccFeedbackWriter.TryBegin(destination, scratch, sender, media, baseSequence, reference64, count, out RtcpTwccFeedbackWriter writer));
        foreach ((bool received, int delta) in statuses)
        {
            Assert.Equal(RtcpTwccAddResult.Added, received ? writer.TryAddReceived(delta) : writer.TryAddNotReceived());
        }

        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(out int written));
        return destination[..written];
    }

    public static byte[] Rr(uint reporter) => Wire.ReceiverReport(reporter);

    public static byte[] Ccfb(uint sender, uint rts, params (uint Ssrc, ushort Begin, RtcpCongestionControlMetric[] Metrics)[] blocks)
    {
        byte[] destination = new byte[1200];
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackWriter.TryBegin(destination, sender, out RtcpCongestionControlFeedbackWriter writer));
        foreach ((uint ssrc, ushort begin, RtcpCongestionControlMetric[] metrics) in blocks)
        {
            Assert.Equal(RtcpPacketStatus.Success, writer.TryAddBlock(ssrc, begin, metrics));
        }

        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(rts, out int written));
        return destination[..written];
    }

    public static byte[] RembPacket(uint sender, uint mediaSsrc, ulong bitrate, params uint[] ssrcs)
    {
        byte[] buffer = new byte[16 + 4 + (ssrcs.Length * 4) + 4];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteReceiverEstimatedMaximumBitrate(
            new RtcpReceiverEstimatedMaximumBitrate { SenderSsrc = sender, MediaSsrc = mediaSsrc, BitrateBitsPerSecond = bitrate, Ssrcs = ssrcs },
            buffer,
            out int written));
        return buffer[..written];
    }
}
