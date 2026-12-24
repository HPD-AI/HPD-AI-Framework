#nullable enable

using HPD.Media.Rtcp;

namespace HPD.Media.Rtcp.Tests.Vectors;

/// <summary>
/// A packet that a retransmission recovered counts as received and never restarts the sequence space, however late it is: at a video packet rate a
/// repeated request brings it more than MAX_MISORDER behind (found by V-S4's simulator, where it read as 88% loss and cut the rate).
/// </summary>
public sealed class RtcpRecoveredPacketTests
{
    private const uint Ssrc = 0x01020304;

    [Fact]
    public void TwoRecoveredPacketsFarBehind_OnlyLowerTheLoss()
    {
        var reporter = new RtcpReceptionReporter();
        for (int i = 0; i < 400; i++)
        {
            if (i is not (100 or 101))
            {
                reporter.OnRtpPacket(Ssrc, (ushort)(1_000 + i), (uint)(i * 160), (uint)(i * 160));
            }
        }

        Assert.Equal(2, reporter.PacketsLost);

        // 299 and 298 behind the highest, one in sequence after the other: as plain packets they would be a restart at 1101.
        reporter.OnRecoveredPacket(Ssrc, 1_100);
        reporter.OnRecoveredPacket(Ssrc, 1_101);
        reporter.OnRtpPacket(Ssrc, 1_400, 64_000, 64_000);

        Assert.Equal(0, reporter.PacketsLost);
        var blocks = new RtcpReceptionReportBlock[1];
        Assert.True(reporter.TryCreateReceiverReport(1, Ssrc, DateTimeOffset.UnixEpoch, blocks, out _));
        Assert.Equal(1_400u, blocks[0].ExtendedHighestSequenceNumberReceived);
        Assert.Equal(0, blocks[0].FractionLost);
    }

    [Fact]
    public void ARecoveredPacketAheadOfTheHighest_AdvancesIt_AndARecentDuplicateIsNotCounted()
    {
        var reporter = new RtcpReceptionReporter();
        for (int i = 0; i < 10; i++)
        {
            reporter.OnRtpPacket(Ssrc, (ushort)(65_530 + i), (uint)(i * 160), (uint)(i * 160));
        }

        reporter.OnRecoveredPacket(Ssrc, 5);
        reporter.OnRecoveredPacket(Ssrc, 3);

        var blocks = new RtcpReceptionReportBlock[1];
        Assert.True(reporter.TryCreateReceiverReport(1, Ssrc, DateTimeOffset.UnixEpoch, blocks, out _));
        Assert.Equal(65_536u + 5, blocks[0].ExtendedHighestSequenceNumberReceived);
        Assert.Equal(1, blocks[0].CumulativePacketsLost);
    }
}
