#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Tests.Vectors;

/// <summary>
/// A late original or a resend on the media SSRC (RFC 4585, without RTX) is never a sender restart, however late: at a video packet rate it comes more
/// than MAX_MISORDER (100) behind. A restart backwards, onto numbers already received, still restarts (RFC 3550 appendix A.1).
/// </summary>
public sealed class RtcpLatePacketTests
{
    private const uint Ssrc = 0x01020304;

    [Fact]
    public void LatePacketsWithConsecutiveNumbers_FillTheirGaps_AndRestartNothing()
    {
        var reporter = new RtcpReceptionReporter();
        for (int i = 0; i < 400; i++)
        {
            if (i is not (100 or 101 or 102))
            {
                Feed(reporter, 65_400 + i);
            }
        }

        Assert.Equal(3, reporter.PacketsLost);

        // Back to back, then one after packets in order: RFC 3550's reference code restarts on both.
        Feed(reporter, 65_500);
        Feed(reporter, 65_501);
        Feed(reporter, 65_800);
        Feed(reporter, 65_502);

        Assert.Equal(0, reporter.PacketsLost);
        RtcpReceptionReportBlock block = Report(reporter);
        Assert.Equal(65_800u, block.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, block.FractionLost);
    }

    [Fact]
    public void ASenderThatRestartsBehind_StillRestarts()
    {
        var reporter = new RtcpReceptionReporter();
        for (int i = 0; i < 400; i++)
        {
            Feed(reporter, 5_000 + i);
        }

        for (int i = 0; i < 10; i++)
        {
            Feed(reporter, 5_100 + i);
        }

        Assert.Equal(5_109u, Report(reporter).ExtendedHighestSequenceNumberReceived);
    }

    private static void Feed(RtcpReceptionReporter reporter, int sequence) =>
        reporter.OnRtpPacket(Ssrc, unchecked((ushort)sequence), (uint)sequence * 160, (uint)sequence * 160);

    private static RtcpReceptionReportBlock Report(RtcpReceptionReporter reporter)
    {
        var blocks = new RtcpReceptionReportBlock[1];
        Assert.True(reporter.TryCreateReceiverReport(1, Ssrc, DateTimeOffset.UnixEpoch, blocks, out _));
        return blocks[0];
    }
}
