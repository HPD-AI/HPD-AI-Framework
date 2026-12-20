#nullable enable

using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>RFC 8888 feedback built by the receive-feedback component (design section 3.9), read back through the codec's reader.</summary>
public sealed class CongestionControlFeedbackBuildTests
{
    private static readonly RtpRtcpFeedback[] Ccfb = [RtpRtcpFeedback.CongestionControlFeedback];
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    private static FeedbackKit Create(ManualTimeProvider? time = null) => FeedbackKit.Create(Ccfb, FeedbackKit.Extensions(v1: false), time: time);

    private static List<byte[]> Reports(FeedbackKit kit) =>
        [.. kit.SentRtcpPackets().Where(static p => p.Type == 205 && p.Format == 11).Select(static p => p.Bytes)];

    private static List<(uint Ssrc, ushort Begin, RtcpCongestionControlMetric[] Metrics)> Blocks(byte[] packet, out uint timestamp)
    {
        Assert.Equal(RtcpPacketStatus.Success, RtcpCongestionControlFeedbackReader.TryParse(packet, out RtcpCongestionControlFeedbackView view));
        var blocks = new List<(uint, ushort, RtcpCongestionControlMetric[])>();
        foreach (RtcpCongestionControlBlockView block in view)
        {
            var metrics = new RtcpCongestionControlMetric[block.MetricCount];
            for (int i = 0; i < metrics.Length; i++)
            {
                metrics[i] = block.GetMetric(i);
            }

            blocks.Add((block.Ssrc, block.BeginSequence, metrics));
        }

        timestamp = view.ReportTimestamp;
        return blocks;
    }

    [Fact]
    public async Task EachSsrcGetsABlock_WithArrivalOffsetsInThousandAndTwentyFourths_BeforeTheReportTimestamp()
    {
        await using FeedbackKit kit = Create();
        // The peer's media SSRC and a second SSRC (its retransmission stream): both are reported (RFC 8888 section 3.1).
        kit.ReceiveRtp(Wire.PeerSsrc, 100);
        kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        kit.ReceiveRtp(Wire.PeerSsrc, 101);
        kit.ReceiveRtp(0x33333333, 7);
        kit.Time.Advance(TimeSpan.FromMilliseconds(10));
        kit.ReceiveRtp(Wire.PeerSsrc, 103);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        byte[] packet = Assert.Single(Reports(kit));
        var blocks = Blocks(packet, out uint timestamp);
        // The report is built at 70 ms (the first arrival at 0 plus the 50 ms interval is 50 ms; it waits for the account at most to the
        // next expiry). The offsets are exactly the ages in 1/1024 s, floored: derive them from the report timestamp's clock.
        Assert.Equal(2, blocks.Count);
        var peer = blocks.Single(static b => b.Ssrc == Wire.PeerSsrc);
        Assert.Equal((ushort)100, peer.Begin);
        Assert.Equal(4, peer.Metrics.Length);
        Assert.True(peer.Metrics[0].Received);
        Assert.False(peer.Metrics[2].Received);
        Assert.True(peer.Metrics[3].Received);
        Assert.Equal(0, peer.Metrics[2].ArrivalTimeOffset);
        var other = blocks.Single(static b => b.Ssrc == 0x33333333);
        Assert.Equal((ushort)7, other.Begin);
        Assert.Single(other.Metrics);
        // Differences between offsets are the differences between arrivals: 10 ms = 10.24 units, 20 ms = 20.48 units.
        int a0 = peer.Metrics[0].ArrivalTimeOffset;
        int a1 = peer.Metrics[1].ArrivalTimeOffset;
        int a3 = peer.Metrics[3].ArrivalTimeOffset;
        Assert.InRange(a0 - a1, 10, 11);
        Assert.InRange(a0 - a3, 20, 21);
        // The report timestamp is the middle 32 bits of the NTP time of the build, 1/65536 s: its low 16 bits are the fraction.
        Assert.NotEqual(0u, timestamp);
    }

    [Fact]
    public async Task TheOffsetIsTheAgeAtTheReportInThousandAndTwentyFourths_SoItIsExact()
    {
        // Arrivals at 0 and 20 ms; the report is built when the 50 ms timer fires, at the first arrival plus 50 ms: ages 50 ms and 30 ms,
        // 51.2 and 30.72 units of 1/1024 s, floored to 51 and 30.
        await using FeedbackKit kit = Create();
        kit.ReceiveRtp(Wire.PeerSsrc, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(20));
        kit.ReceiveRtp(Wire.PeerSsrc, 2);
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        await kit.SettleAsync();

        var peer = Blocks(Assert.Single(Reports(kit)), out _).Single();
        Assert.Equal([51, 30], peer.Metrics.Select(static m => m.ArrivalTimeOffset).ToArray());
    }

    [Fact]
    public async Task AnArrivalOlderThanEightThousandOneHundredEightyNineThousandAndTwentyFourthsIsOverRange()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero), timersFire: false);
        await using FeedbackKit kit = Create(time);
        kit.ReceiveRtp(Wire.PeerSsrc, 1);
        time.Advance(TimeSpan.FromSeconds(10));
        kit.ReceiveRtp(Wire.PeerSsrc, 2);

        kit.Transport.ReceiveFeedback.Service();
        await kit.SettleAsync();

        var peer = Blocks(Assert.Single(Reports(kit)), out _).Single();
        Assert.True(peer.Metrics[0].IsOverRange);
        Assert.Equal(0, peer.Metrics[1].ArrivalTimeOffset);
    }

    [Fact]
    public async Task AnOverlappingReportRepeatsWhatWasReceivedAsReceived()
    {
        // RFC 8888 section 3.1: a packet reported as received "MUST also be reported as received in any overlapping reports" (unlike
        // transport-cc, which states it as not received).
        await using FeedbackKit kit = Create();
        kit.ReceiveRtp(Wire.PeerSsrc, 10);
        kit.ReceiveRtp(Wire.PeerSsrc, 12);
        kit.ReceiveRtp(Wire.PeerSsrc, 13);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();
        kit.ReceiveRtp(Wire.PeerSsrc, 11);
        kit.ReceiveRtp(Wire.PeerSsrc, 14);
        kit.Time.Advance(TimeSpan.FromMilliseconds(120));
        await kit.SettleAsync();

        List<byte[]> reports = Reports(kit);
        Assert.Equal(2, reports.Count);
        var first = Blocks(reports[0], out _).Single();
        Assert.Equal((ushort)10, first.Begin);
        Assert.Equal(new[] { true, false, true, true }, first.Metrics.Select(static m => m.Received).ToArray());
        var second = Blocks(reports[1], out _).Single();
        Assert.Equal((ushort)11, second.Begin);
        Assert.Equal(new[] { true, true, true, true }, second.Metrics.Select(static m => m.Received).ToArray());
    }

    [Fact]
    public async Task ADuplicateIsReportedAtItsFirstArrival()
    {
        await using FeedbackKit kit = Create();
        kit.ReceiveRtp(Wire.PeerSsrc, 5);
        kit.Time.Advance(TimeSpan.FromMilliseconds(20));
        kit.ReceiveRtp(Wire.PeerSsrc, 5);
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        await kit.SettleAsync();

        var peer = Blocks(Assert.Single(Reports(kit)), out _).Single();
        Assert.Single(peer.Metrics);
        // The report was built 50 ms after the first arrival: 51 units, not the 30 of the duplicate.
        Assert.Equal(51, peer.Metrics[0].ArrivalTimeOffset);
    }

    [Fact]
    public async Task TheRtpSequenceWrapsInsideABlock()
    {
        await using FeedbackKit kit = Create();
        kit.ReceiveRtp(Wire.PeerSsrc, 65534);
        kit.ReceiveRtp(Wire.PeerSsrc, 65535);
        kit.ReceiveRtp(Wire.PeerSsrc, 0);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        var peer = Blocks(Assert.Single(Reports(kit)), out _).Single();
        Assert.Equal((ushort)65534, peer.Begin);
        Assert.Equal(3, peer.Metrics.Length);
        Assert.All(peer.Metrics, static m => Assert.True(m.Received));
    }

    [Fact]
    public async Task ALongRunIsSplitIntoPacketsThatFitAndNoBlockExceedsTheLimit()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero), timersFire: false);
        await using FeedbackKit kit = Create(time);
        for (int i = 0; i < 3000; i++)
        {
            kit.ReceiveRtp(Wire.PeerSsrc, (ushort)i);
        }

        for (int step = 0; step < 6; step++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            kit.Transport.ReceiveFeedback.Service();
        }

        await kit.SettleAsync();

        List<byte[]> reports = Reports(kit);
        Assert.True(reports.Count >= 3);
        int next = 0;
        foreach (byte[] report in reports)
        {
            Assert.InRange(report.Length, 16, 1200);
            foreach ((uint ssrc, ushort begin, RtcpCongestionControlMetric[] metrics) in Blocks(report, out _))
            {
                Assert.InRange(metrics.Length, 1, 16384);
                Assert.Equal((ushort)next, begin);
                next += metrics.Length;
            }
        }

        Assert.Equal(3000, next);
    }

    [Fact]
    public async Task OnlyTheNegotiatedMechanismIsBuilt_NoTransportCcFeedbackWithRfc8888()
    {
        await using FeedbackKit kit = Create();
        kit.ReceiveRtp(Wire.PeerSsrc, 1);
        kit.Time.Advance(Interval);
        await kit.SettleAsync();

        Assert.DoesNotContain(kit.SentRtcpPackets(), static p => p.Type == 205 && p.Format == 15);
        Assert.Single(Reports(kit));
        Assert.Equal(1, kit.Transport.Statistics.FeedbackPacketsSent);
    }
}
