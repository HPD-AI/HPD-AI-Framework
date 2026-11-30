#nullable enable

using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Text;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.Media.Dtls.BouncyCastle.Tests.Logging;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The bundle's demultiplexer (design T-S9 4.1), header extension codec (4.4) and retransmission buffer (4.5), driven
/// directly with a manual clock: routing by MID, SSRC and payload type, unknown SSRCs held and replayed or dropped and
/// counted, and RTCP compounds split per packet.
/// </summary>
public sealed class WebRtcPeerConnectionRoutingTests
{
    private static readonly WebRtcUnknownSsrcOptions Hold = new() { HoldTime = TimeSpan.FromSeconds(1), MaxHeldPackets = 64 };

    [Fact]
    public void Rtp_RoutesByMidExtension_ThenLearnsTheSsrc()
    {
        using var demux = Create(out _, out _);
        var a = new Target("0", localSsrc: 1, payloadTypes: [111]);
        var b = new Target("1", localSsrc: 2, payloadTypes: [111]);
        demux.AddTarget(a);
        demux.AddTarget(b);
        demux.SetMidExtensionIds([4]);

        demux.RouteRtp(Rtp(ssrc: 0xAAAA, sequence: 1, mid: "1", midId: 4));
        demux.RouteRtp(Rtp(ssrc: 0xAAAA, sequence: 2));
        Assert.Equal(2, b.Rtp.Count);
        Assert.Empty(a.Rtp);
        Assert.Same(b, demux.FindRemote(0xAAAA));

        // The two-byte form (RFC 8285 section 4.3) is read too.
        demux.RouteRtp(Rtp(ssrc: 0xBBBB, sequence: 1, mid: "0", midId: 4, twoByte: true));
        Assert.Single(a.Rtp);
    }

    [Fact]
    public void Rtp_RoutesByTheDescriptionsSsrcs_AndByPayloadTypeOnlyWhenOneReceiverTakesIt()
    {
        using var demux = Create(out _, out _);
        var opus = new Target("0", 1, [111]);
        var pcmu = new Target("1", 2, [0]);
        demux.AddTarget(opus);
        demux.AddTarget(pcmu);

        demux.RouteRtp(Rtp(0x10, 1, payloadType: 0));
        Assert.Single(pcmu.Rtp);

        var opusToo = new Target("2", 3, [111]);
        demux.AddTarget(opusToo);
        demux.RouteRtp(Rtp(0x20, 1, payloadType: 111));
        Assert.Empty(opus.Rtp);
        Assert.Empty(opusToo.Rtp);
        Assert.Equal(1, demux.HeldPackets);

        demux.SetDescriptionSsrcs([(0x20u, opusToo)]);
        Assert.Single(opusToo.Rtp);
        Assert.Equal(0, demux.HeldPackets);
    }

    [Fact]
    public void Rtp_UnknownSsrcsAreHeldAndReplayedInOrderOnceSignalingNamesThem()
    {
        using var demux = Create(out ManualTimeProvider clock, out _);
        var first = new Target("0", 1, [111]);
        var second = new Target("1", 2, [111]);
        demux.AddTarget(first);
        demux.AddTarget(second);

        for (ushort sequence = 1; sequence <= 5; sequence++)
        {
            demux.RouteRtp(Rtp(0x77, sequence));
        }

        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(5, demux.HeldPackets);
        demux.MapSsrc(0x77, second);
        Assert.Equal([1, 2, 3, 4, 5], second.Rtp.Select(packet => (int)BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2))));
        Assert.Equal(0, demux.DroppedUnknownPackets);

        demux.RouteRtp(Rtp(0x77, 6));
        Assert.Equal(6, second.Rtp.Count);
    }

    [Fact]
    public void Rtp_UnknownSsrcsAreDroppedAndCountedAfterTheHoldTimeOrBeyondTheCap()
    {
        using var listener = new MeterListener();
        long metric = 0;
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "hpd.webrtc.unknown_ssrc.dropped")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref metric, value));
        listener.Start();

        using var demux = Create(out ManualTimeProvider clock, out CapturingLoggerFactory logs, new WebRtcUnknownSsrcOptions { HoldTime = TimeSpan.FromSeconds(1), MaxHeldPackets = 4 });
        demux.AddTarget(new Target("0", 1, [111]));
        demux.AddTarget(new Target("1", 2, [111]));
        for (ushort sequence = 1; sequence <= 6; sequence++)
        {
            demux.RouteRtp(Rtp(0x99, sequence));
        }

        // Beyond the cap the oldest go first.
        Assert.Equal(4, demux.HeldPackets);
        Assert.Equal(2, demux.DroppedUnknownPackets);

        clock.Advance(TimeSpan.FromSeconds(1.1));
        Assert.Equal(0, demux.HeldPackets);
        Assert.Equal(6, demux.DroppedUnknownPackets);
        Assert.Equal(6, Interlocked.Read(ref metric));

        // Logged once when first held and once per sweep when dropped, never per packet.
        Assert.Single(logs.WithId(5727));
        CapturedLog dropped = Assert.Single(logs.WithId(5728), entry => (int)entry["Count"]! == 4);
        Assert.Equal(0x99u, dropped["Ssrc"]);
        Assert.True(logs.WithId(5728).Count <= 2);
    }

    [Fact]
    public void Rtcp_CompoundIsSplitPerPacketAndEachTransceiverGetsThePacketsAboutIt()
    {
        using var demux = Create(out _, out _);
        var receiver = new Target("0", localSsrc: 0x1001, [111]);
        var sender = new Target("1", localSsrc: 0x2002, [111]) { Sending = true };
        var other = new Target("2", localSsrc: 0x3003, [111]) { Sending = true };
        demux.AddTarget(receiver);
        demux.AddTarget(sender);
        demux.AddTarget(other);
        demux.SetDescriptionSsrcs([(0xABCDu, receiver)]);

        byte[] compound =
        [
            .. SenderReport(0xABCD, reportAbout: 0x2002),
            .. ReceiverReport(0x5555, 0x2002, 0x3003),
            .. Sdes(0xABCD),
            .. Nack(0x5555, mediaSsrc: 0x2002, packetId: 100, bitmask: 0b101),
            .. Bye(0xABCD)
        ];
        demux.RouteRtcp(compound);

        Assert.Equal([200, 202, 203], Types(Assert.Single(receiver.Rtcp)));
        Assert.Equal([200, 201], Types(Assert.Single(sender.Rtcp)));
        Assert.Equal([201], Types(Assert.Single(other.Rtcp)));
        RtcpNackPacket nack = Assert.Single(sender.Nacks);
        Assert.Equal(100, nack.Entries.Span[0].PacketId);
        Assert.Equal((ushort)0b101, nack.Entries.Span[0].LostPacketBitmask);
        Assert.Empty(other.Nacks);
    }

    [Fact]
    public void HeaderExtensions_WriteTheOneByteFormAndReadBothForms()
    {
        byte[] packet = Rtp(0x01020304, 9);
        byte[] written = new byte[packet.Length + 32];
        Assert.True(RtpHeaderExtensionCodec.TryWrite(packet, 1, new RtpAudioLevel(42, voice: true), 4, "17"u8, written, out int length));
        Assert.Equal(packet.Length + 4 + 8, length);
        Assert.Equal(RtpPacketStatus.Success, RtpPacketReader.TryParse(written.AsSpan(0, length), out RtpPacketView view));
        Assert.Equal(RtpHeaderExtensionEnumerator.OneByteHeaderProfile, view.Header.ExtensionProfile);
        Assert.Equal(packet.AsSpan(12).ToArray(), view.Payload.ToArray());
        Assert.True(RtpHeaderExtensionCodec.TryFind(written.AsSpan(0, length), 1, out ReadOnlySpan<byte> level));
        Assert.Equal(0x80 | 42, level[0]);
        Assert.True(RtpHeaderExtensionCodec.TryFind(written.AsSpan(0, length), 4, out ReadOnlySpan<byte> mid));
        Assert.Equal("17", Encoding.ASCII.GetString(mid));

        // No level and no negotiated MID: the packet goes out unchanged.
        Assert.True(RtpHeaderExtensionCodec.TryWrite(packet, 1, RtpAudioLevel.None, 0, "17"u8, written, out int plain));
        Assert.Equal(packet, written[..plain]);

        // Identifiers above 14 do not fit the one-byte form and are left out.
        Assert.True(RtpHeaderExtensionCodec.TryWrite(packet, 15, new RtpAudioLevel(3, true), 0, default, written, out plain));
        Assert.Equal(packet.Length, plain);
    }

    [Fact]
    public void Retransmissions_KeepTheLast512AndResendEachAtMostOncePer100Ms()
    {
        var buffer = new RtpRetransmissionBuffer(TimeSpan.TicksPerSecond);
        byte[] scratch = new byte[1500];
        for (int i = 0; i < 600; i++)
        {
            buffer.Store((ushort)(65000 + i), [(byte)i, 1, 2, 3]);
        }

        // 65000 + 599 wraps to 63; the oldest 88 are gone.
        Assert.False(buffer.TryTakeForResend(65000, 0, scratch, out _));
        Assert.True(buffer.TryTakeForResend(63, 0, scratch, out int length));
        Assert.Equal(4, length);
        Assert.Equal(599 & 0xFF, scratch[0]);
        Assert.False(buffer.TryTakeForResend(63, TimeSpan.FromMilliseconds(99).Ticks, scratch, out _));
        Assert.True(buffer.TryTakeForResend(63, TimeSpan.FromMilliseconds(100).Ticks, scratch, out _));
        buffer.Dispose();
    }

    private static WebRtcRtpDemultiplexer Create(out ManualTimeProvider clock, out CapturingLoggerFactory logs, WebRtcUnknownSsrcOptions? options = null)
    {
        clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        logs = new CapturingLoggerFactory(LogLevel.Debug);
        var meter = new Meter("HPD.RealtimeMedia");
        return new WebRtcRtpDemultiplexer(options ?? Hold, clock, logs.CreateLogger("test"), meter.CreateCounter<long>("hpd.webrtc.unknown_ssrc.dropped"));
    }

    private static byte[] Rtp(uint ssrc, ushort sequence, byte payloadType = 111, string? mid = null, int midId = 0, bool twoByte = false)
    {
        byte[] extension = [];
        ushort profile = 0;
        if (mid is not null)
        {
            byte[] value = Encoding.ASCII.GetBytes(mid);
            List<byte> element = twoByte ? [(byte)midId, (byte)value.Length, .. value] : [(byte)((midId << 4) | (value.Length - 1)), .. value];
            while (element.Count % 4 != 0)
            {
                element.Add(0);
            }

            extension = [.. element];
            profile = twoByte ? (ushort)0x1000 : RtpHeaderExtensionEnumerator.OneByteHeaderProfile;
        }

        byte[] packet = new byte[12 + (extension.Length > 0 ? 4 + extension.Length : 0) + 20];
        Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(
            new RtpHeader { PayloadType = payloadType, SequenceNumber = sequence, Timestamp = sequence * 960u, Ssrc = ssrc, ExtensionProfile = profile },
            ReadOnlySpan<uint>.Empty,
            new byte[20],
            extension,
            packet,
            out int written));
        return packet[..written];
    }

    private static byte[] SenderReport(uint sender, uint reportAbout)
    {
        byte[] packet = new byte[52];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteSenderReport(new RtcpSenderReport
        {
            SenderSsrc = sender,
            NtpTimestamp = 1,
            RtpTimestamp = 2,
            SenderPacketCount = 3,
            SenderOctetCount = 4,
            Reports = new[] { Block(reportAbout) }
        }, packet, out int written));
        return packet[..written];
    }

    private static byte[] ReceiverReport(uint reporter, params uint[] about)
    {
        byte[] packet = new byte[8 + (24 * about.Length)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteReceiverReport(new RtcpReceiverReport
        {
            ReporterSsrc = reporter,
            Reports = about.Select(Block).ToArray()
        }, packet, out int written));
        return packet[..written];
    }

    private static RtcpReceptionReportBlock Block(uint ssrc) => new()
    {
        Ssrc = ssrc,
        FractionLost = 0,
        CumulativePacketsLost = 0,
        ExtendedHighestSequenceNumberReceived = 10,
        InterarrivalJitter = 0,
        LastSenderReport = 0,
        DelaySinceLastSenderReport = 0
    };

    private static byte[] Sdes(uint ssrc)
    {
        byte[] packet = new byte[64];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteSourceDescription(new RtcpSourceDescription
        {
            Chunks = new[] { new RtcpSdesChunk { Ssrc = ssrc, Items = new[] { new RtcpSdesItem { Type = 1, Utf8Value = "cname"u8.ToArray() } } } }
        }, packet, out int written));
        return packet[..written];
    }

    private static byte[] Nack(uint sender, uint mediaSsrc, ushort packetId, ushort bitmask)
    {
        byte[] packet = new byte[16];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteGenericNack(new RtcpNackPacket
        {
            SenderSsrc = sender,
            MediaSsrc = mediaSsrc,
            Entries = new[] { new RtcpNackEntry { PacketId = packetId, LostPacketBitmask = bitmask } }
        }, packet, out int written));
        return packet[..written];
    }

    private static byte[] Bye(uint ssrc)
    {
        byte[] packet = new byte[8];
        packet[0] = 0x81;
        packet[1] = 203;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), ssrc);
        return packet;
    }

    private static int[] Types(byte[] compound)
    {
        var types = new List<int>();
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryReadCompound(compound, out RtcpCompoundPacketEnumerator packets));
        while (packets.MoveNext())
        {
            types.Add((int)packets.Current.PacketType);
        }

        return [.. types];
    }

    private sealed class Target(string mid, uint localSsrc, byte[] payloadTypes) : IWebRtcStreamTarget
    {
        public string Mid { get; } = mid;

        public uint LocalSsrc { get; } = localSsrc;

        public bool IsReceiving { get; set; } = true;

        public bool IsSending => Sending;

        public bool Sending { get; set; }

        public List<byte[]> Rtp { get; } = [];

        public List<byte[]> Rtcp { get; } = [];

        public List<RtcpNackPacket> Nacks { get; } = [];

        public bool ReceivesPayloadType(byte payloadType) => payloadTypes.Contains(payloadType);

        public void DeliverRtp(ReadOnlySpan<byte> packet) => Rtp.Add(packet.ToArray());

        public void DeliverRtcp(ReadOnlySpan<byte> compound) => Rtcp.Add(compound.ToArray());

        public void OnNack(in RtcpNackPacket nack) => Nacks.Add(new RtcpNackPacket
        {
            SenderSsrc = nack.SenderSsrc,
            MediaSsrc = nack.MediaSsrc,
            Entries = nack.Entries.ToArray()
        });
    }
}
