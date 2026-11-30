#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Tests.Vectors;

/// <summary>Sender Reports that carry reception report blocks, and reporter loss clamping.</summary>
public sealed class RtcpSenderReportBlockTests
{
    private static readonly RtcpReceptionReportBlock Block = new()
    {
        Ssrc = 0x0A0B0C0D,
        FractionLost = 12,
        CumulativePacketsLost = -3,
        ExtendedHighestSequenceNumberReceived = 0x0001_2345,
        InterarrivalJitter = 77,
        LastSenderReport = 0x1234_5678,
        DelaySinceLastSenderReport = 0x0000_8000
    };

    [Fact]
    public void SenderReport_WithABlock_WritesTheCountAndLengthAndRoundTrips()
    {
        var report = new RtcpSenderReport
        {
            SenderSsrc = 0x11223344,
            NtpTimestamp = 0xE5C2_0000_8000_0000,
            RtpTimestamp = 160_000,
            SenderPacketCount = 50,
            SenderOctetCount = 8000,
            Reports = new[] { Block }
        };
        byte[] packet = new byte[64];

        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteSenderReport(report, packet, out int written));

        // RFC 3550 section 6.4.1: 28 bytes of header and sender info plus 24 per block; RC = 1.
        Assert.Equal(52, written);
        Assert.Equal(0x81, packet[0]);
        Assert.Equal(200, packet[1]);
        Assert.Equal((52 / 4) - 1, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));

        var blocks = new RtcpReceptionReportBlock[31];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseSenderReport(packet.AsSpan(0, written), blocks, out RtcpSenderReport parsed));
        Assert.Equal(report.SenderSsrc, parsed.SenderSsrc);
        Assert.Equal(report.NtpTimestamp, parsed.NtpTimestamp);
        Assert.Equal(report.SenderOctetCount, parsed.SenderOctetCount);
        Assert.Equal(1, parsed.Reports.Length);
        Assert.Equal(Block, parsed.Reports.Span[0]);
    }

    [Fact]
    public void SenderReport_WithoutABlockBuffer_StillParsesTheSenderInfo()
    {
        byte[] packet = new byte[64];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteSenderReport(new RtcpSenderReport
        {
            SenderSsrc = 1,
            NtpTimestamp = 2,
            RtpTimestamp = 3,
            SenderPacketCount = 4,
            SenderOctetCount = 5,
            Reports = new[] { Block }
        }, packet, out int written));

        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketReader.TryParseSenderReport(packet.AsSpan(0, written), out RtcpSenderReport parsed));
        Assert.Equal(5u, parsed.SenderOctetCount);
        Assert.True(parsed.Reports.IsEmpty);
    }

    [Fact]
    public void SenderReport_RefusesMoreThanThirtyOneBlocks()
    {
        var report = new RtcpSenderReport
        {
            SenderSsrc = 1,
            NtpTimestamp = 2,
            RtpTimestamp = 3,
            SenderPacketCount = 4,
            SenderOctetCount = 5,
            Reports = Enumerable.Repeat(Block, 32).ToArray()
        };
        Assert.Equal(RtcpPacketStatus.InvalidPacket, RtcpPacketWriter.TryWriteSenderReport(report, new byte[1024], out _));
    }

    [Fact]
    public void Reporter_ClampsCumulativeLossToTwentyFourBits()
    {
        // RFC 3550 appendix A.3: a long, lossy stream clamps at 0x7FFFFF rather than wrapping or
        // making the report unwritable. Each packet after the first two is 2999 ahead, just inside MAX_DROPOUT,
        // so the stream stays valid and loses 2998 packets per step (about 9 million in all).
        var reporter = new RtcpReceptionReporter();
        reporter.OnRtpPacket(0x55, 0, 0, 0);
        ushort sequence = 1;
        for (int i = 1; i < 3_000; i++)
        {
            reporter.OnRtpPacket(0x55, sequence, (uint)i * 160, (uint)i * 160);
            sequence = unchecked((ushort)(sequence + 2_999));
        }

        var blocks = new RtcpReceptionReportBlock[1];
        Assert.True(reporter.TryCreateReceiverReport(1, 0x55, DateTimeOffset.UtcNow, blocks, out RtcpReceiverReport report));
        Assert.Equal(8_388_607, report.Reports.Span[0].CumulativePacketsLost);
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteReceiverReport(report, new byte[64], out _));
    }
}
