#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;

namespace HPD.Media.Rtcp.Feedback.Tests.Vectors;

/// <summary>
/// RFC 8888 vectors, written byte by byte from the layout of section 3.1 (figure 1) and its field rules. No vector is taken
/// from a reference implementation. In every vector <c>num_reports</c> is the number of 16-bit packet metric blocks that follow
/// (the field's definition; section 3.1 says "num_reports MAY be 0, indicating that there are no packet metric blocks").
/// </summary>
public sealed class RtcpCongestionControlFeedbackTests
{
    // One block with three metrics for SSRC 0xA1A2A3A4, starting at sequence 0xFFFE so the report wraps the 16-bit space:
    //   0xFFFE received, arrival 16/1024 s (15.625 ms) before the report timestamp, no ECN mark   -> R=1 ECN=00 ATO=0x0010 = 0x8010
    //   0xFFFF not received                                                                      -> all zero = 0x0000
    //   0x0000 received, arrived more than 8189/1024 s before the timestamp: over-range          -> R=1 ECN=00 ATO=0x1FFE = 0x9FFE
    // An odd metric count is followed by 16 bits of zero padding to the 32-bit boundary.
    private static readonly byte[] WrappingBlockPacket =
    [
        0x8B,             // V=2, P=0, FMT=11
        0xCD,             // PT=205
        0x00, 0x06,       // 7 words minus one: header, sender SSRC, 1 block of 4 words (SSRC, begin/num, 2 words of metrics and padding), RTS
        0x01, 0x02, 0x03, 0x04, // SSRC of the RTCP packet sender
        0xA1, 0xA2, 0xA3, 0xA4, // SSRC of the 1st RTP stream
        0xFF, 0xFE,       // begin_seq
        0x00, 0x03,       // num_reports: three metric blocks
        0x80, 0x10,       // 0xFFFE: received, ATO 16
        0x00, 0x00,       // 0xFFFF: not received
        0x9F, 0xFE,       // 0x0000: received, ATO 0x1FFE (over-range)
        0x00, 0x00,       // zero padding for the odd count
        0x12, 0x34, 0x56, 0x78 // report timestamp (RTS)
    ];

    // Two streams: the media SSRC and its RTX SSRC (section 6: the wildcard covers retransmission formats).
    //   stream 0x11111111, begin 100, two metrics: received at ATO 0 (0x8000), received at ATO 1023 (0x83FF)
    //   stream 0x22222222, begin 7, four metrics: received ATO 0x100 (0x8100); not received (0x0000);
    //     received with ECN CE (binary 11) at ATO 0x40: R=1, ECN=11, ATO=0x0040 -> 1 11 0000001000000 -> 0xE040;
    //     received with the unavailable offset 0x1FFF -> 0x9FFF
    private static readonly byte[] TwoStreamPacket =
    [
        0x8B, 0xCD,
        0x00, 0x09,       // 10 words minus one: 2 header words, block 1 of 3 words, block 2 of 4 words, RTS
        0x0A, 0x0B, 0x0C, 0x0D,
        0x11, 0x11, 0x11, 0x11, 0x00, 0x64, 0x00, 0x02, 0x80, 0x00, 0x83, 0xFF,
        0x22, 0x22, 0x22, 0x22, 0x00, 0x07, 0x00, 0x04, 0x81, 0x00, 0x00, 0x00, 0xE0, 0x40, 0x9F, 0xFF,
        0xAA, 0xBB, 0xCC, 0xDD
    ];

    // A block with no metrics (section 3.1: begin_seq is the highest sequence number received, num_reports is 0).
    private static readonly byte[] EmptyBlockPacket =
    [
        0x8B, 0xCD, 0x00, 0x04,
        0x01, 0x02, 0x03, 0x04,
        0x33, 0x33, 0x33, 0x33, 0x12, 0x34, 0x00, 0x00,
        0x00, 0x00, 0x10, 0x00
    ];

    [Fact]
    public void Parse_WrappingBlockWithOddCount_ReadsEveryMetric()
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackReader.TryParse(WrappingBlockPacket, out RtcpCongestionControlFeedbackView view));

        Assert.Equal(0x01020304u, view.SenderSsrc);
        Assert.Equal(0x12345678u, view.ReportTimestamp);
        Assert.Equal(1, view.BlockCount);
        foreach (RtcpCongestionControlBlockView block in view)
        {
            Assert.Equal(0xA1A2A3A4u, block.Ssrc);
            Assert.Equal((ushort)0xFFFE, block.BeginSequence);
            Assert.Equal(3, block.MetricCount);
            Assert.True(block.GetMetric(0).Received);
            Assert.Equal(16, block.GetMetric(0).ArrivalTimeOffset);
            Assert.Equal(0, block.GetMetric(0).Ecn);
            Assert.False(block.GetMetric(1).Received);
            Assert.Equal(0, block.GetMetric(1).ArrivalTimeOffset);
            Assert.True(block.GetMetric(2).IsOverRange);
            Assert.False(block.GetMetric(2).IsUnavailable);
        }
    }

    [Fact]
    public void Write_WrappingBlockWithOddCount_MatchesTheHandBuiltLayout()
    {
        byte[] destination = new byte[64];
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackWriter.TryBegin(destination, 0x01020304, out RtcpCongestionControlFeedbackWriter writer));

        Assert.Equal(
            RtcpPacketStatus.Success,
            writer.TryAddBlock(
                0xA1A2A3A4,
                0xFFFE,
                [RtcpCongestionControlMetric.ReceivedPacket(16), RtcpCongestionControlMetric.NotReceived, RtcpCongestionControlMetric.ReceivedPacket(RtcpCongestionControlMetric.OverRangeOffset)]));
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(0x12345678, out int written));

        Assert.Equal(WrappingBlockPacket, destination[..written]);
    }

    [Fact]
    public void Parse_TwoStreamsWithRtx_ReadsEcnUnavailableAndNotReceived()
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackReader.TryParse(TwoStreamPacket, out RtcpCongestionControlFeedbackView view));

        Assert.Equal(2, view.BlockCount);
        int seen = 0;
        foreach (RtcpCongestionControlBlockView block in view)
        {
            if (seen++ == 0)
            {
                Assert.Equal(0x11111111u, block.Ssrc);
                Assert.Equal((ushort)100, block.BeginSequence);
                Assert.Equal(2, block.MetricCount);
                Assert.Equal(0, block.GetMetric(0).ArrivalTimeOffset);
                Assert.Equal(1023, block.GetMetric(1).ArrivalTimeOffset);
            }
            else
            {
                Assert.Equal(0x22222222u, block.Ssrc);
                Assert.Equal((ushort)7, block.BeginSequence);
                Assert.Equal(4, block.MetricCount);
                Assert.Equal(0x100, block.GetMetric(0).ArrivalTimeOffset);
                Assert.False(block.GetMetric(1).Received);
                Assert.Equal(3, block.GetMetric(2).Ecn);
                Assert.Equal(0x40, block.GetMetric(2).ArrivalTimeOffset);
                Assert.True(block.GetMetric(3).IsUnavailable);
            }
        }

        Assert.Equal(0xAABBCCDDu, view.ReportTimestamp);
    }

    [Fact]
    public void Write_TwoStreams_MatchesTheHandBuiltLayoutWithNoPaddingForEvenCounts()
    {
        byte[] destination = new byte[64];
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackWriter.TryBegin(destination, 0x0A0B0C0D, out RtcpCongestionControlFeedbackWriter writer));

        Assert.Equal(RtcpPacketStatus.Success, writer.TryAddBlock(0x11111111, 100, [RtcpCongestionControlMetric.ReceivedPacket(0), RtcpCongestionControlMetric.ReceivedPacket(1023)]));
        Assert.Equal(
            RtcpPacketStatus.Success,
            writer.TryAddBlock(
                0x22222222,
                7,
                [
                    RtcpCongestionControlMetric.ReceivedPacket(0x100),
                    RtcpCongestionControlMetric.NotReceived,
                    RtcpCongestionControlMetric.ReceivedPacket(0x40, ecn: 3),
                    RtcpCongestionControlMetric.ReceivedPacket(RtcpCongestionControlMetric.UnavailableOffset)
                ]));
        Assert.Equal(2, writer.BlockCount);
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(0xAABBCCDD, out int written));

        Assert.Equal(TwoStreamPacket, destination[..written]);
    }

    [Fact]
    public void Parse_ABlockWithNoMetrics_IsValid()
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackReader.TryParse(EmptyBlockPacket, out RtcpCongestionControlFeedbackView view));

        foreach (RtcpCongestionControlBlockView block in view)
        {
            Assert.Equal(0x33333333u, block.Ssrc);
            Assert.Equal((ushort)0x1234, block.BeginSequence);
            Assert.Equal(0, block.MetricCount);
        }

        Assert.Equal(0x1000u, view.ReportTimestamp);
    }

    [Fact]
    public void Metric_NotReceivedIgnoresTheEcnAndOffsetBits()
    {
        // Section 3.1: R=0 means the following 15 bits are zero and MUST be ignored.
        RtcpCongestionControlMetric metric = RtcpCongestionControlMetric.FromWire(0x7FFF);

        Assert.False(metric.Received);
        Assert.Equal(0, metric.Ecn);
        Assert.Equal(0, metric.ArrivalTimeOffset);
        Assert.False(metric.IsOverRange);
    }

    [Fact]
    public void Metric_RejectsValuesOutsideTheFieldWidths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RtcpCongestionControlMetric.ReceivedPacket(0x2000));
        Assert.Throws<ArgumentOutOfRangeException>(() => RtcpCongestionControlMetric.ReceivedPacket(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RtcpCongestionControlMetric.ReceivedPacket(0, 4));
    }

    [Fact]
    public void Parse_AcceptsABlockOfExactlyTheMaximum_AndRejectsOneMore()
    {
        byte[] destination = new byte[40_000];
        var metrics = new RtcpCongestionControlMetric[16_384];
        Array.Fill(metrics, RtcpCongestionControlMetric.ReceivedPacket(5));
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackWriter.TryBegin(destination, 1, out RtcpCongestionControlFeedbackWriter writer));
        Assert.Equal(RtcpPacketStatus.Success, writer.TryAddBlock(2, 0, metrics));
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(3, out int written));
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackReader.TryParse(destination[..written], out RtcpCongestionControlFeedbackView view));
        foreach (RtcpCongestionControlBlockView block in view)
        {
            Assert.Equal(16_384, block.MetricCount);
            Assert.Equal(5, block.GetMetric(16_383).ArrivalTimeOffset);
        }

        Assert.Equal(RtcpPacketStatus.InvalidPacket, writer.TryAddBlock(9, 0, new RtcpCongestionControlMetric[16_385]));

        // The same limit on the wire: a block that claims 16385 metrics.
        byte[] over = new byte[8 + 8 + 32_772 + 4]; // header, block header, 16385 metrics padded to a word, RTS
        over[0] = 0x8B;
        over[1] = 0xCD;
        int words = over.Length / 4;
        over[2] = (byte)((words - 1) >> 8);
        over[3] = (byte)(words - 1);
        over[14] = 0x40;
        over[15] = 0x01;
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpCongestionControlFeedbackReader.TryParse(over, out _));
    }

    [Fact]
    public void Parse_LeavesThePaddingOut()
    {
        byte[] padded = [.. WrappingBlockPacket, 0, 0, 0, 4];
        padded[0] |= 0x20;
        padded[3]++;
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackReader.TryParse(WrappingBlockPacket, out RtcpCongestionControlFeedbackView plain));
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackReader.TryParse(padded, out RtcpCongestionControlFeedbackView view));
        Assert.Equal((plain.SenderSsrc, plain.ReportTimestamp, plain.BlockCount), (view.SenderSsrc, view.ReportTimestamp, view.BlockCount));
    }

    [Fact]
    public void Parse_RejectsMalformedReports()
    {
        byte[] badLength = [.. WrappingBlockPacket];
        badLength[3] = 0x07;
        byte[] padded = [.. WrappingBlockPacket];
        padded[0] |= 0x20;                                  // the last byte then is no count that fits
        byte[] countPastTheEnd = [.. WrappingBlockPacket];
        countPastTheEnd[15] = 0x09;                         // nine metrics need more bytes than the packet holds
        byte[] truncatedBlock = [0x8B, 0xCD, 0x00, 0x03, 0x01, 0x02, 0x03, 0x04, 0xA1, 0xA2, 0xA3, 0xA4, 0x00, 0x00, 0x00, 0x00];
        byte[] badVersion = [.. WrappingBlockPacket];
        badVersion[0] = 0x4B;

        foreach (byte[] packet in new[] { badLength, padded, countPastTheEnd, truncatedBlock, badVersion })
        {
            Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpCongestionControlFeedbackReader.TryParse(packet, out _));
        }

        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpCongestionControlFeedbackReader.TryParse(WrappingBlockPacket.AsSpan(0, 8), out _));
    }

    [Fact]
    public void Parse_AnotherFeedbackFormat_IsUnsupportedNotInvalid()
    {
        byte[] transportCc = [0x8F, 0xCD, 0x00, 0x03, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 0];
        byte[] pli = [0x81, 0xCE, 0x00, 0x02, 0, 0, 0, 1, 0, 0, 0, 2];

        Assert.Equal(RtcpPacketStatus.UnsupportedPacketType, RtcpCongestionControlFeedbackReader.TryParse(transportCc, out _));
        Assert.Equal(RtcpPacketStatus.UnsupportedPacketType, RtcpCongestionControlFeedbackReader.TryParse(pli, out _));
    }

    [Fact]
    public void Writer_LeavesTheReportAsItWasWhenABlockDoesNotFit_AndRefusesAnEmptyReport()
    {
        // Room for the header (8), one block of two metrics (12) and the timestamp (4) only.
        byte[] destination = new byte[24];
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackWriter.TryBegin(destination, 1, out RtcpCongestionControlFeedbackWriter writer));
        Assert.Equal(RtcpPacketStatus.InvalidPacket, writer.TryFinish(0, out _));

        Assert.Equal(RtcpPacketStatus.Success, writer.TryAddBlock(2, 0, [RtcpCongestionControlMetric.ReceivedPacket(1), RtcpCongestionControlMetric.ReceivedPacket(2)]));
        int lengthBefore = writer.Length;
        Assert.Equal(RtcpPacketStatus.DestinationTooSmall, writer.TryAddBlock(3, 0, [RtcpCongestionControlMetric.NotReceived]));

        Assert.Equal(lengthBefore, writer.Length);
        Assert.Equal(1, writer.BlockCount);
        Assert.Equal(RtcpPacketStatus.Success, writer.TryFinish(9, out int written));
        Assert.Equal(24, written);
        Assert.Equal(RtcpPacketStatus.DestinationTooSmall, RtcpCongestionControlFeedbackWriter.TryBegin(new byte[11], 1, out _));
    }
}
