#nullable enable

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// A packet that RTX recovered is not in the media stream's reception report (libwebrtc <c>rtp_video_stream_receiver2.cc</c>), so the sender sees the loss
/// that retransmission answers (RFC 4588 section 7): over a path that loses 5%, the reports say about 5% and the extended highest sequence number only rises.
/// </summary>
public sealed class RecoveredReportTests
{
    private const uint MediaSsrc = 0xA0A0A0A0;

    [Fact]
    public async Task At5PercentLossWithRtx_TheReportsSayAbout5Percent_AndTheStreamNeverRestarts()
    {
        var reports = new Reports();
        await using RepairLoop loop = await RepairLoop.CreateAsync(rtx: true, oneWay: TimeSpan.FromMilliseconds(50), mediaLoss: 0.05, otherLoss: 0, seed: 3);
        loop.A.CongestionSink = reports;

        await loop.RunAsync(1500, TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(6));

        Assert.True(loop.Receiver.Statistics.RecoveredPackets > 40, $"{loop.Receiver.Statistics.RecoveredPackets} recovered");
        List<(uint Highest, int Lost)> blocks = reports.Blocks;
        Assert.True(blocks.Count > 3, $"{blocks.Count} reports");
        Assert.InRange((blocks[^1].Lost - blocks[0].Lost) / (double)(blocks[^1].Highest - blocks[0].Highest), 0.03, 0.07);
        for (int i = 1; i < blocks.Count; i++)
        {
            Assert.True(blocks[i].Highest >= blocks[i - 1].Highest, $"report {i}: highest {blocks[i - 1].Highest} then {blocks[i].Highest}");
            Assert.True(blocks[i].Lost >= blocks[i - 1].Lost, $"report {i}: lost {blocks[i - 1].Lost} then {blocks[i].Lost}");
        }
    }

    // The blocks A receives about its media stream.
    private sealed class Reports : ICongestionFeedbackSink
    {
        public List<(uint Highest, int Lost)> Blocks { get; } = [];

        public void OnReportBlock(in ReportBlockObservation block)
        {
            if (block.Ssrc == MediaSsrc)
            {
                Blocks.Add((block.ExtendedHighestSequence, block.CumulativeLost));
            }
        }

        public void OnPacketSent(in SentPacket packet)
        {
        }

        public void OnPacketNotSent(long transportSequence)
        {
        }

        public void OnCongestionFeedback(ReadOnlySpan<FeedbackObservation> observations, ObservationMatching matching, long feedbackTicks)
        {
        }

        public void OnLossReport(in LossObservation report)
        {
        }

        public void OnRemoteBitrateLimit(long bitsPerSecond)
        {
        }

        public void OnRoundTripTime(TimeSpan roundTrip)
        {
        }

        public void OnRtcpReceived(long ticks, int sizeBytes)
        {
        }
    }
}
