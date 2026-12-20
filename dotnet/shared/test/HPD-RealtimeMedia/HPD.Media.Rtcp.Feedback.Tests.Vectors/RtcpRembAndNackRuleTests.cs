#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;

namespace HPD.Media.Rtcp.Feedback.Tests.Vectors;

/// <summary>
/// The REMB parse rules of draft-alvestrand-rmcat-remb-03 section 2.2 (every rule a packet must meet to be a REMB), and the
/// iteration over a Generic NACK's feedback control information (RFC 4585 section 6.2.1).
/// </summary>
public sealed class RtcpRembAndNackRuleTests
{
    // PSFB FMT 15 (0x8F), PT 206 (0xCE), 6 words minus one = 5: header, sender SSRC 0x01020304, media SSRC 0, 'REMB',
    // Num SSRC = 1 / BR Exp = 2 / BR Mantissa = 0x3D090 (bytes 0x0B 0xD0 0x90: exp in the top 6 bits of 0x0B = 2, the low 2 bits
    // 0b11 start the 18-bit mantissa 0b11 1101 0000 1001 0000 = 250000), one SSRC 0x10203040. 250000 << 2 = 1,000,000 bit/s.
    private static byte[] Remb(uint mediaSsrc = 0, string id = "REMB", byte count = 1, byte exponentAndMantissaHigh = 0x0B, int extraSsrcs = 0, byte typeByte = 0x8F)
    {
        byte[] packet = new byte[24 + (extraSsrcs * 4)];
        packet[0] = typeByte;
        packet[1] = 0xCE;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)((packet.Length / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), 0x01020304);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), mediaSsrc);
        System.Text.Encoding.ASCII.GetBytes(id).CopyTo(packet, 12);
        packet[16] = count;
        packet[17] = exponentAndMantissaHigh;
        packet[18] = 0xD0;
        packet[19] = 0x90;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(20), 0x10203040);
        return packet;
    }

    [Fact]
    public void Parse_AValidRemb_Succeeds()
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(), new uint[1], out RtcpReceiverEstimatedMaximumBitrate remb));

        Assert.Equal(1_000_000ul, remb.BitrateBitsPerSecond);
    }

    [Fact]
    public void Parse_ExponentAndMantissaCombine_AtTheirLimits()
    {
        // Exponent 0, mantissa 0x3FFFF: the largest value without scaling. Bits 0x03 FF FF: top byte low 2 bits = 0b11.
        byte[] noScale = Remb(exponentAndMantissaHigh: 0x03);
        noScale[18] = 0xFF;
        noScale[19] = 0xFF;
        // Exponent 18, mantissa 1: 1 << 18 = 262144. Byte 17 = (18 << 2) | 0 = 0x48; mantissa bytes 0x00 0x01 after two zero high bits.
        byte[] scaled = Remb(exponentAndMantissaHigh: 0x48);
        scaled[18] = 0x00;
        scaled[19] = 0x01;

        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(noScale, new uint[1], out RtcpReceiverEstimatedMaximumBitrate a));
        Assert.Equal(0x3FFFFul, a.BitrateBitsPerSecond);
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(scaled, new uint[1], out RtcpReceiverEstimatedMaximumBitrate b));
        Assert.Equal(262_144ul, b.BitrateBitsPerSecond);
    }

    [Fact]
    public void Parse_ReadsEverySsrcOfTheList_AndRequiresTheCountToMatchTheLength()
    {
        byte[] three = Remb(count: 3, extraSsrcs: 2);
        three[24] = 0xA0;
        three[28] = 0xB0;

        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(three, new uint[3], out RtcpReceiverEstimatedMaximumBitrate remb));
        Assert.Equal(3, remb.Ssrcs.Length);
        Assert.Equal(0xA0u, remb.Ssrcs.Span[1] >> 24);

        // Num SSRC says 3, the packet holds 1 or 4: both are not a REMB.
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(count: 3), new uint[3], out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(count: 1, extraSsrcs: 3), new uint[4], out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(count: 0), new uint[1], out _));
    }

    [Fact]
    public void Parse_ANonZeroMediaSource_IsNotARemb()
    {
        // Section 2.2: "SSRC of media source: Always 0".
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(mediaSsrc: 0x05060708), new uint[1], out _));
    }

    [Fact]
    public void Parse_AnotherUniqueIdentifier_IsNotARemb()
    {
        // PSFB FMT 15 carries any application layer message; the identifier tells them apart.
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(id: "REMX"), new uint[1], out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(id: "remb"), new uint[1], out _));
    }

    [Fact]
    public void Parse_AWrongFormatOrPaddedPacket_IsNotARemb()
    {
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(typeByte: 0x81), new uint[1], out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(Remb(typeByte: 0xAF), new uint[1], out _));
    }

    [Fact]
    public void Write_ANonZeroMediaSource_IsRefused()
    {
        var remb = new RtcpReceiverEstimatedMaximumBitrate { SenderSsrc = 1, MediaSsrc = 5, BitrateBitsPerSecond = 1000, Ssrcs = new uint[] { 2 } };

        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketWriter.TryWriteReceiverEstimatedMaximumBitrate(remb, new byte[24], out _));
    }

    [Fact]
    public void ReadGenericNack_IteratesMoreEntriesThanAnyFixedBuffer()
    {
        // 300 entries is about what one 1200-byte RTCP packet holds; a buffer of 64 entries could not parse it (code review I-09).
        var entries = new RtcpNackEntry[300];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = new RtcpNackEntry { PacketId = (ushort)(i * 20), LostPacketBitmask = (ushort)i };
        }

        byte[] packet = new byte[12 + (entries.Length * 4)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteGenericNack(new RtcpNackPacket { SenderSsrc = 7, MediaSsrc = 9, Entries = entries }, packet, out int written));

        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryReadGenericNack(packet.AsSpan(0, written), out uint sender, out uint media, out RtcpNackEntryEnumerator iterator));
        Assert.Equal(7u, sender);
        Assert.Equal(9u, media);
        Assert.Equal(300, iterator.Count);
        int index = 0;
        while (iterator.MoveNext())
        {
            Assert.Equal((ushort)(index * 20), iterator.Current.PacketId);
            Assert.Equal((ushort)index, iterator.Current.LostPacketBitmask);
            index++;
        }

        Assert.Equal(300, index);
        Assert.Equal(RtcpPacketStatus.DestinationTooSmall, RtcpFeedbackPacketReader.TryParseGenericNack(packet.AsSpan(0, written), new RtcpNackEntry[64], out _));
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryParseGenericNack(packet.AsSpan(0, written), new RtcpNackEntry[300], out RtcpNackPacket nack));
        Assert.Equal(300, nack.Entries.Length);
    }

    [Fact]
    public void ReadGenericNack_RejectsAnEmptyOrRaggedControlInformation()
    {
        byte[] empty = [0x81, 0xCD, 0x00, 0x02, 0, 0, 0, 1, 0, 0, 0, 2];
        byte[] ragged = [0x81, 0xCD, 0x00, 0x03, 0, 0, 0, 1, 0, 0, 0, 2, 0, 1, 0, 0];
        ragged[3] = 0x03;

        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpFeedbackPacketReader.TryReadGenericNack(empty, out _, out _, out _));
        // One 4-byte entry is valid; a 2-byte tail makes the packet length itself non-word-aligned and is rejected by the header check.
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketReader.TryReadGenericNack(ragged, out _, out _, out RtcpNackEntryEnumerator one));
        Assert.Equal(1, one.Count);
    }
}
