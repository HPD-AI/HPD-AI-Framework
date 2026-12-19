#nullable enable

namespace HPD.Media.RtpTransport.Tests;

/// <summary>RFC 3550 sections 6.2 and 6.3 on a deterministic clock and random source.</summary>
public sealed class RtcpTimingTests
{
    private const long Frequency = TimeSpan.TicksPerSecond;

    private static RtpRtcpTiming Create(Func<double> random, int bandwidth = 1_000_000, bool reduced = false, double intervalSeconds = 5) =>
        new(
            new RtpRtcpOptions { Interval = TimeSpan.FromSeconds(intervalSeconds), SessionBandwidth = bandwidth, ReducedMinimum = reduced },
            Frequency,
            random,
            initialAverageSize: 128);

    private static double Seconds(long ticks) => ticks / (double)Frequency;

    [Fact]
    public void TheFirstReport_WaitsHalfTheMinimum_DividedByTheReconsiderationConstant()
    {
        // RFC 3550 section 6.3.1: Tmin is 2.5 s before the first packet; T is 0.5-1.5 times Td, divided by e - 3/2 = 1.21828.
        RtpRtcpTiming timing = Create(() => 0.5);

        timing.Start(0);

        Assert.True(timing.Initial);
        Assert.Equal(2.5 / 1.21828, Seconds(timing.NextDue), 4);
    }

    [Theory]
    [InlineData(0.0, 0.5)]
    [InlineData(0.5, 1.0)]
    [InlineData(0.999, 1.499)]
    public void TheInterval_IsRandomizedBetweenHalfAndOneAndAHalfOfTheCalculatedInterval(double random, double factor)
    {
        RtpRtcpTiming timing = Create(() => random);

        timing.Start(0);

        Assert.Equal(2.5 * factor / 1.21828, Seconds(timing.NextDue), 3);
    }

    [Fact]
    public void AfterTheFirstReport_TheMinimumIsTheFiveSecondInterval()
    {
        RtpRtcpTiming timing = Create(() => 0.5);
        timing.Start(0);
        Assert.True(timing.OnTimerExpired(timing.NextDue));
        timing.OnSent(150);

        Assert.False(timing.Initial);
        Assert.Equal(5.0 / 1.21828, timing.CalculatedInterval(randomize: true, forTimeout: false), 4);
    }

    [Fact]
    public void TimerReconsideration_DefersTheReportWhenTheRecomputedIntervalIsLonger()
    {
        // RFC 3550 section 6.3.6: at expiry T is computed again; if tp + T is after tc, nothing is sent and tn becomes tp + T.
        var values = new Queue<double>([0.0, 0.9]);
        RtpRtcpTiming timing = Create(() => values.Dequeue());
        timing.Start(0);
        long first = timing.NextDue;
        Assert.Equal(2.5 * 0.5 / 1.21828, Seconds(first), 3);

        bool send = timing.OnTimerExpired(first);

        Assert.False(send);
        Assert.Equal(2.5 * 1.4 / 1.21828, Seconds(timing.NextDue), 3);
        Assert.True(timing.Initial);
    }

    [Fact]
    public void TimerReconsideration_SendsWhenTheRecomputedIntervalIsNotLonger()
    {
        var values = new Queue<double>([0.9, 0.1, 0.5]);
        RtpRtcpTiming timing = Create(() => values.Dequeue());
        timing.Start(0);

        bool send = timing.OnTimerExpired(timing.NextDue);

        Assert.True(send);
        Assert.Equal(timing.LastSent + (long)(2.5 * 1.0 / 1.21828 * Frequency), timing.NextDue);
    }

    [Fact]
    public void TheCalculatedInterval_GrowsLinearlyWithTheNumberOfMembers()
    {
        RtpRtcpTiming timing = Create(() => 0.5);
        timing.Start(0);
        timing.OnTimerExpired(timing.NextDue);
        timing.OnSent(100);

        // With 1,001 receivers (the group includes this endpoint) n * C dominates the 5 s minimum.
        timing.SetGroup(membersNow: 1001, sendersNow: 0, weSentNow: false, now: 0);
        double c = timing.AverageSize / (1_000_000 * 0.05 / 8 * 0.75);

        Assert.Equal(1001 * c, timing.CalculatedInterval(randomize: false, forTimeout: false), 6);
        Assert.True(timing.CalculatedInterval(randomize: false, forTimeout: false) > 5);
    }

    [Fact]
    public void SendersGetAQuarterOfTheRtcpBandwidth_WhenTheyAreAtMostAQuarterOfTheMembers()
    {
        RtpRtcpTiming timing = Create(() => 0.5, bandwidth: 64_000);
        timing.Start(0);
        timing.OnTimerExpired(timing.NextDue);
        timing.OnSent(100);

        timing.SetGroup(membersNow: 40, sendersNow: 10, weSentNow: true, now: 0);
        double senderInterval = timing.CalculatedInterval(randomize: false, forTimeout: false);
        timing.SetGroup(membersNow: 40, sendersNow: 10, weSentNow: false, now: 0);
        double receiverInterval = timing.CalculatedInterval(randomize: false, forTimeout: false);

        double rtcpBandwidth = 64_000 * 0.05 / 8;
        Assert.Equal(10 * timing.AverageSize / (0.25 * rtcpBandwidth), senderInterval, 6);
        Assert.Equal(30 * timing.AverageSize / (0.75 * rtcpBandwidth), receiverInterval, 6);
    }

    [Fact]
    public void WithMoreThanAQuarterSenders_SendersAndReceiversShareTheBandwidthEqually()
    {
        RtpRtcpTiming timing = Create(() => 0.5, bandwidth: 64_000);
        timing.Start(0);
        timing.OnTimerExpired(timing.NextDue);
        timing.OnSent(100);

        timing.SetGroup(membersNow: 40, sendersNow: 30, weSentNow: true, now: 0);

        double rtcpBandwidth = 64_000 * 0.05 / 8;
        Assert.Equal(40 * timing.AverageSize / rtcpBandwidth, timing.CalculatedInterval(randomize: false, forTimeout: false), 6);
    }

    [Fact]
    public void ReverseReconsideration_ShrinksTheRemainingTimeInProportionToTheGroup()
    {
        // RFC 3550 section 6.3.4: tn = tc + (members/pmembers) * (tn - tc); tp = tc - (members/pmembers) * (tc - tp).
        RtpRtcpTiming timing = Create(() => 0.5);
        timing.Start(0);
        timing.SetGroup(membersNow: 11, sendersNow: 0, weSentNow: false, now: 0);
        timing.OnTimerExpired(timing.NextDue);                       // pmembers becomes 11
        long now = 10 * Frequency;
        long due = timing.NextDue;
        long last = timing.LastSent;

        bool moved = timing.SetGroup(membersNow: 5, sendersNow: 0, weSentNow: false, now: now);

        Assert.True(moved);
        double ratio = 5.0 / 11.0;
        Assert.Equal(now + (long)(ratio * (due - now)), timing.NextDue);
        Assert.Equal(now - (long)(ratio * (now - last)), timing.LastSent);
        Assert.Equal(5, timing.PreviousMembers);
        Assert.False(timing.SetGroup(membersNow: 6, sendersNow: 0, weSentNow: false, now: now));
    }

    [Fact]
    public void TheReducedMinimum_Is360OverTheBandwidthInKilobits_AndTheFirstReportIsNotDelayed()
    {
        // RFC 3550 section 6.2: 360 divided by the session bandwidth in kbit/s, in seconds; RFC 8834 section 4.1 allows no initial delay.
        RtpRtcpTiming timing = Create(() => 0.5, bandwidth: 2_000_000, reduced: true);

        timing.Start(0);
        Assert.True(Seconds(timing.NextDue) < 0.2, "The reduced minimum lets the first report go within an interval much shorter than 2.5 s.");
        timing.OnTimerExpired(timing.NextDue);
        timing.OnSent(100);

        Assert.Equal(0.18, timing.CalculatedInterval(randomize: false, forTimeout: false), 3);
    }

    [Fact]
    public void TheReducedMinimum_NeverExceedsTheFixedMinimum()
    {
        RtpRtcpTiming timing = Create(() => 0.5, bandwidth: 10_000, reduced: true);
        timing.Start(0);
        timing.OnTimerExpired(timing.NextDue);
        timing.OnSent(100);

        Assert.Equal(5.0, timing.CalculatedInterval(randomize: false, forTimeout: false), 3);
    }

    [Fact]
    public void TheParticipantTimeout_UsesTheFixedMinimum_EvenWithTheReducedOne()
    {
        // RFC 8834 section 4.1: the fixed minimum interval MUST be used when calculating the participant timeout.
        RtpRtcpTiming timing = Create(() => 0.5, bandwidth: 2_000_000, reduced: true);
        timing.Start(0);

        Assert.Equal(5.0, timing.TimeoutBasis().TotalSeconds, 3);
        Assert.Equal(5, RtpRtcpTiming.TimeoutMultiplier);
    }

    [Fact]
    public void TheAverageSize_FollowsOneSixteenthOfEachPacket()
    {
        RtpRtcpTiming timing = Create(() => 0.5);

        timing.OnReceived(256);
        Assert.Equal((256 / 16.0) + (15.0 / 16.0 * 128), timing.AverageSize, 6);
        double before = timing.AverageSize;
        timing.OnSent(64);
        Assert.Equal((64 / 16.0) + (15.0 / 16.0 * before), timing.AverageSize, 6);
    }

    [Fact]
    public void Options_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpTransportOptions { Path = new FakePath(), Rtcp = new RtpRtcpOptions { Interval = TimeSpan.Zero } }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtpTransportOptions { Path = new FakePath(), Rtcp = new RtpRtcpOptions { SessionBandwidth = 10 } }.Validate());
        Assert.Equal(TimeSpan.FromSeconds(5), new RtpRtcpOptions().Interval);
    }
}
