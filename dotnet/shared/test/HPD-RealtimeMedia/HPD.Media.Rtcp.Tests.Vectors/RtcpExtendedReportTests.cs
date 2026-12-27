#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Tests.Vectors;

/// <summary>
/// RFC 3611 extended report vectors, written out byte by byte from the layouts of section 2 (XR header), section 3 (block
/// framework), section 4.4 (RRTR) and section 4.5 (DLRR). No vector is taken from a reference implementation.
/// </summary>
public sealed class RtcpExtendedReportTests
{
    // A receiver reference time report (RFC 3611 section 4.4) from SSRC 0x01020304, sent at the NTP time
    // 0xE1A2B3C4.80000000 (seconds 0xE1A2B3C4, fraction one half).
    private static readonly byte[] RrtrPacket =
    [
        0x80,             // V=2, P=0, reserved=0 (section 2)
        0xCF,             // PT=XR=207
        0x00, 0x04,       // length: 5 words minus one (header word, SSRC word, 3 block words)
        0x01, 0x02, 0x03, 0x04, // SSRC of the originator
        0x04,             // BT=4: receiver reference time report
        0x00,             // reserved, zero
        0x00, 0x02,       // block length: the constant 2 (section 4.4)
        0xE1, 0xA2, 0xB3, 0xC4, // NTP timestamp, most significant word
        0x80, 0x00, 0x00, 0x00  // NTP timestamp, least significant word
    ];

    // A DLRR block (section 4.5) from SSRC 0x0A0B0C0D answering two receivers: the first sent the RRTR above (its LRR is the
    // middle 32 bits of 0xE1A2B3C4.80000000, which is 0xB3C4.8000, and the block went out 1.5 s = 0x18000/65536 s later); the
    // second has sent none yet, so its LRR and DLRR are zero.
    private static readonly byte[] DlrrPacket =
    [
        0x80, 0xCF,
        0x00, 0x08,       // 9 words minus one: header, SSRC, block header, two 3-word sub-blocks
        0x0A, 0x0B, 0x0C, 0x0D,
        0x05,             // BT=5: DLRR
        0x00,             // reserved
        0x00, 0x06,       // block length: 7 words minus one (3 words per sub-block, two sub-blocks, and the header word)
        0x11, 0x11, 0x11, 0x11, // SSRC_1
        0xB3, 0xC4, 0x80, 0x00, // LRR: the middle 32 bits of the RRTR timestamp
        0x00, 0x01, 0x80, 0x00, // DLRR: 1.5 s in 1/65536 s
        0x22, 0x22, 0x22, 0x22, // SSRC_2
        0x00, 0x00, 0x00, 0x00, // LRR: no RRTR received
        0x00, 0x00, 0x00, 0x00  // DLRR: none
    ];

    [Fact]
    public void Parse_Rrtr_ReadsTheOriginatorAndTheNtpTimestamp()
    {
        RtcpPacketStatus status = RtcpExtendedReportReader.TryParse(RrtrPacket, new RtcpDlrrSubBlock[2], out RtcpExtendedReport report);

        Assert.Equal(RtcpPacketStatus.Success, status);
        Assert.Equal(0x01020304u, report.SenderSsrc);
        Assert.True(report.HasReceiverReferenceTime);
        Assert.Equal(0xE1A2B3C4_80000000ul, report.ReceiverReferenceNtpTimestamp);
        Assert.True(report.DelaySinceLastReceiverReports.IsEmpty);
    }

    [Fact]
    public void Write_Rrtr_MatchesTheHandBuiltLayout()
    {
        byte[] destination = new byte[32];

        RtcpPacketStatus status = RtcpExtendedReportWriter.TryWrite(
            new RtcpExtendedReport { SenderSsrc = 0x01020304, HasReceiverReferenceTime = true, ReceiverReferenceNtpTimestamp = 0xE1A2B3C4_80000000ul },
            destination,
            out int written);

        Assert.Equal(RtcpPacketStatus.Success, status);
        Assert.Equal(RrtrPacket, destination[..written]);
    }

    [Fact]
    public void Parse_Dlrr_ReadsEverySubBlock()
    {
        RtcpPacketStatus status = RtcpExtendedReportReader.TryParse(DlrrPacket, new RtcpDlrrSubBlock[4], out RtcpExtendedReport report);

        Assert.Equal(RtcpPacketStatus.Success, status);
        Assert.Equal(0x0A0B0C0Du, report.SenderSsrc);
        Assert.False(report.HasReceiverReferenceTime);
        RtcpDlrrSubBlock[] sub = report.DelaySinceLastReceiverReports.ToArray();
        Assert.Equal(2, sub.Length);
        Assert.Equal(0x11111111u, sub[0].Ssrc);
        Assert.Equal(0xB3C48000u, sub[0].LastReceiverReport);
        Assert.Equal(0x00018000u, sub[0].DelaySinceLastReceiverReport);
        Assert.Equal(0x22222222u, sub[1].Ssrc);
        Assert.Equal(0u, sub[1].LastReceiverReport);
        Assert.Equal(0u, sub[1].DelaySinceLastReceiverReport);
    }

    [Fact]
    public void Write_Dlrr_MatchesTheHandBuiltLayout()
    {
        RtcpDlrrSubBlock[] sub =
        [
            new() { Ssrc = 0x11111111, LastReceiverReport = 0xB3C48000, DelaySinceLastReceiverReport = 0x00018000 },
            new() { Ssrc = 0x22222222, LastReceiverReport = 0, DelaySinceLastReceiverReport = 0 }
        ];
        byte[] destination = new byte[64];

        RtcpPacketStatus status = RtcpExtendedReportWriter.TryWrite(
            new RtcpExtendedReport { SenderSsrc = 0x0A0B0C0D, DelaySinceLastReceiverReports = sub }, destination, out int written);

        Assert.Equal(RtcpPacketStatus.Success, status);
        Assert.Equal(DlrrPacket, destination[..written]);
    }

    [Fact]
    public void WriteThenParse_RrtrAndDlrrTogether_RoundTrips()
    {
        RtcpDlrrSubBlock[] sub = [new() { Ssrc = 7, LastReceiverReport = 8, DelaySinceLastReceiverReport = 9 }];
        byte[] buffer = new byte[RtcpExtendedReportWriter.LengthOf(true, 1)];

        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportWriter.TryWrite(
            new RtcpExtendedReport { SenderSsrc = 5, HasReceiverReferenceTime = true, ReceiverReferenceNtpTimestamp = 0x0102030405060708, DelaySinceLastReceiverReports = sub },
            buffer,
            out int written));
        Assert.Equal(8 + 12 + 4 + 12, written);
        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportReader.TryParse(buffer, new RtcpDlrrSubBlock[1], out RtcpExtendedReport parsed));

        Assert.Equal(5u, parsed.SenderSsrc);
        Assert.Equal(0x0102030405060708ul, parsed.ReceiverReferenceNtpTimestamp);
        Assert.Equal(7u, parsed.DelaySinceLastReceiverReports.Span[0].Ssrc);
    }

    [Fact]
    public void Parse_SkipsABlockOfAnotherTypeByItsLength()
    {
        // Section 3: a receiver finds the next block by the length field, even for a type it does not know.
        byte[] packet =
        [
            0x80, 0xCF, 0x00, 0x06,    // 7 words minus one
            0x00, 0x00, 0x00, 0x01,    // SSRC
            0xF0, 0x00, 0x00, 0x01,    // an unknown block type 0xF0 with one body word
            0xDE, 0xAD, 0xBE, 0xEF,
            0x04, 0x00, 0x00, 0x02,    // then an RRTR block
            0x00, 0x00, 0x00, 0x02,
            0x00, 0x00, 0x00, 0x03
        ];

        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportReader.TryParse(packet, new RtcpDlrrSubBlock[1], out RtcpExtendedReport report));
        Assert.True(report.HasReceiverReferenceTime);
        Assert.Equal(0x0000000200000003ul, report.ReceiverReferenceNtpTimestamp);
    }

    [Fact]
    public void Parse_TwoRrtrBlocks_UsesTheFirst()
    {
        byte[] packet =
        [
            0x80, 0xCF, 0x00, 0x07,
            0x00, 0x00, 0x00, 0x01,
            0x04, 0x00, 0x00, 0x02, 0, 0, 0, 1, 0, 0, 0, 2,
            0x04, 0x00, 0x00, 0x02, 0, 0, 0, 3, 0, 0, 0, 4
        ];

        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportReader.TryParse(packet, new RtcpDlrrSubBlock[1], out RtcpExtendedReport report));
        Assert.Equal(0x0000000100000002ul, report.ReceiverReferenceNtpTimestamp);
    }

    [Fact]
    public void Parse_TwoDlrrBlocks_ListsTheSubBlocksInOrder()
    {
        byte[] packet =
        [
            0x80, 0xCF, 0x00, 0x09,
            0x00, 0x00, 0x00, 0x01,
            0x05, 0x00, 0x00, 0x03, 0, 0, 0, 0xA1, 0, 0, 0, 1, 0, 0, 0, 2,
            0x05, 0x00, 0x00, 0x03, 0, 0, 0, 0xA2, 0, 0, 0, 3, 0, 0, 0, 4
        ];

        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportReader.TryParse(packet, new RtcpDlrrSubBlock[2], out RtcpExtendedReport report));
        Assert.Equal([0xA1u, 0xA2u], report.DelaySinceLastReceiverReports.ToArray().Select(static s => s.Ssrc).ToArray());
    }

    [Fact]
    public void Parse_WithAPaddingOctetCount_IgnoresThePadding()
    {
        byte[] packet =
        [
            0xA0, 0xCF, 0x00, 0x05,    // P=1; 6 words minus one
            0x00, 0x00, 0x00, 0x01,
            0x04, 0x00, 0x00, 0x02, 0, 0, 0, 1, 0, 0, 0, 2,
            0x00, 0x00, 0x00, 0x04     // four padding octets, the last one their count
        ];

        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportReader.TryParse(packet, new RtcpDlrrSubBlock[1], out RtcpExtendedReport report));
        Assert.True(report.HasReceiverReferenceTime);
        Assert.True(report.DelaySinceLastReceiverReports.IsEmpty);
    }

    [Fact]
    public void Parse_AnXrWithNoBlocks_IsValid()
    {
        byte[] packet = [0x80, 0xCF, 0x00, 0x01, 0x00, 0x00, 0x00, 0x09];

        Assert.Equal(RtcpPacketStatus.Success, RtcpExtendedReportReader.TryParse(packet, new RtcpDlrrSubBlock[1], out RtcpExtendedReport report));
        Assert.Equal(9u, report.SenderSsrc);
        Assert.False(report.HasReceiverReferenceTime);
    }

    [Fact]
    public void Parse_RejectsMalformedPackets()
    {
        var buffer = new RtcpDlrrSubBlock[2];
        byte[] rrtrWrongLength = [.. RrtrPacket];
        rrtrWrongLength[10] = 0x00;
        rrtrWrongLength[11] = 0x03;                       // the RRTR block length is the constant 2
        byte[] dlrrRagged = [.. DlrrPacket];
        dlrrRagged[10] = 0x00;
        dlrrRagged[11] = 0x05;                            // 5 body words are not whole 3-word sub-blocks
        byte[] blockPastTheEnd = [.. RrtrPacket];
        blockPastTheEnd[11] = 0x40;                       // the block claims more words than the packet holds
        byte[] badLength = [.. RrtrPacket];
        badLength[3] = 0x05;                              // the packet length field disagrees with the bytes
        byte[] badVersion = [.. RrtrPacket];
        badVersion[0] = 0x40;
        byte[] paddingTooLong = [.. RrtrPacket];
        paddingTooLong[0] |= 0x20;
        paddingTooLong[^1] = 0xFF;
        byte[] truncatedBlockHeader = [0x80, 0xCF, 0x00, 0x02, 0, 0, 0, 1, 0x04, 0x00];

        foreach (byte[] packet in new[] { rrtrWrongLength, dlrrRagged, blockPastTheEnd, badLength, badVersion, paddingTooLong, truncatedBlockHeader })
        {
            Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpExtendedReportReader.TryParse(packet, buffer, out _));
        }

        Assert.Equal(RtcpPacketStatus.UnsupportedPacketType, RtcpExtendedReportReader.TryParse([0x80, 0xC9, 0x00, 0x01, 0, 0, 0, 1], buffer, out _));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpExtendedReportReader.TryParse([0x80, 0xCF, 0x00], buffer, out _));
    }

    [Fact]
    public void Parse_ReportsADestinationThatCannotHoldTheSubBlocks()
    {
        Assert.Equal(RtcpPacketStatus.DestinationTooSmall, RtcpExtendedReportReader.TryParse(DlrrPacket, new RtcpDlrrSubBlock[1], out _));
    }

    [Fact]
    public void Write_ReportsADestinationThatIsTooSmall()
    {
        Assert.Equal(
            RtcpPacketStatus.DestinationTooSmall,
            RtcpExtendedReportWriter.TryWrite(new RtcpExtendedReport { SenderSsrc = 1, HasReceiverReferenceTime = true }, new byte[19], out int written));
        Assert.Equal(0, written);
    }

    [Fact]
    public void CompoundEnumerator_SeesAnXrAsPacketType207()
    {
        byte[] rr = [0x80, 0xC9, 0x00, 0x01, 0x01, 0x02, 0x03, 0x04];
        byte[] compound = [.. rr, .. RrtrPacket];
        var packets = new RtcpCompoundPacketEnumerator(compound);

        Assert.True(packets.MoveNext());
        Assert.Equal(RtcpPacketType.ReceiverReport, packets.Current.PacketType);
        Assert.True(packets.MoveNext());
        Assert.Equal(RtcpPacketType.ExtendedReport, packets.Current.PacketType);
        Assert.False(packets.MoveNext());
    }
}
