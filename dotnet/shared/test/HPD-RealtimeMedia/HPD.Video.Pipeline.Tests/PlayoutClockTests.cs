#nullable enable

using HPD.Media.RtpTransport;

namespace HPD.Video.Pipeline.Tests;

/// <summary>The estimator of design section 5.4 alone.</summary>
public sealed class PlayoutClockTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(100);

    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    // How long after its RTP time plus the fastest path a frame is played.
    private static double Delay(VideoPlayoutClock clock, int number) =>
        (clock.PlayoutTime(number * Frame, number * Frame) - (number * Frame)).TotalMilliseconds;

    private static void Arrive(VideoPlayoutClock clock, int number, double late, bool repaired = false, double? roundTrip = null) =>
        clock.Observe(number * Frame, (number * Frame) + Ms(late), repaired, roundTrip is { } rtt ? Ms(rtt) : null);

    private static int Steady(VideoPlayoutClock clock, int from, int count, double jitter)
    {
        for (int i = from; i < from + count; i++)
        {
            Arrive(clock, i, i % 2 == 0 ? 0 : jitter);
            Delay(clock, i);
        }

        return from + count;
    }

    [Fact]
    public void TheDelayFollowsJitterUpAtOnceAndDownByATenthOfTheTime()
    {
        var clock = new VideoPlayoutClock(VideoPlayout.Smoothed);
        int next = Steady(clock, 0, 100, 2);
        Assert.InRange(Delay(clock, next), 0, 5);

        next = Steady(clock, next, 100, 80);
        Assert.InRange(Delay(clock, next), 80, 85);

        // The jitter is gone; the estimate forgets slowly, and the delay never falls faster than 100 ms a second.
        double last = Delay(clock, next);
        for (int i = 0; i < 1000; i++, next++)
        {
            Arrive(clock, next, 0);
            double delay = Delay(clock, next);
            Assert.True(delay >= last - 10.001, $"From {last} to {delay} in 100 ms.");
            last = delay;
        }

        Assert.InRange(last, 0, 5);
    }

    [Fact]
    public void ThreeRepairedFramesInAMinuteAddNineTenthsOfARoundTripUpToAFifthOfASecond()
    {
        foreach ((double roundTrip, double added) in new[] { (100.0, 90.0), (400.0, 200.0) })
        {
            var clock = new VideoPlayoutClock(VideoPlayout.Smoothed);
            int next = Steady(clock, 0, 50, 0);
            double before = Delay(clock, next);
            Arrive(clock, next++, 300, repaired: true, roundTrip);
            Arrive(clock, next++, 300, repaired: true, roundTrip);
            Assert.Equal(before, Delay(clock, next), 3);
            Arrive(clock, next, 300, repaired: true, roundTrip);
            Assert.Equal(before + added, Delay(clock, next), 3);
        }
    }

    [Fact]
    public void TheBaseIsTheFastestArrivalOfTheLastTenSeconds()
    {
        var clock = new VideoPlayoutClock(VideoPlayout.Smoothed with { MaxDelay = TimeSpan.Zero });
        Arrive(clock, 0, 10);
        Arrive(clock, 1, 40);
        Assert.Equal(10, Delay(clock, 2), 3);

        // The sender's clock runs slow against ours: the fast arrival leaves the window.
        Arrive(clock, 90, 40);
        Assert.Equal(10, Delay(clock, 91), 3);
        Arrive(clock, 150, 40);
        Assert.Equal(40, Delay(clock, 151), 3);
    }

    [Fact]
    public void TheApplicationsMaximumWinsOverAllElse()
    {
        var clock = new VideoPlayoutClock(VideoPlayout.Smoothed with { MinDelay = Ms(50), MaxDelay = Ms(120) });
        Arrive(clock, 0, 0);
        Assert.Equal(50, Delay(clock, 0), 3);
        clock.SetPeerDelay(new RtpPlayoutDelay(Ms(300), Ms(400)));
        Assert.Equal(120, Delay(clock, 0), 3);
    }

    [Fact]
    public void ImmediatePlayoutNeverHolds()
    {
        var clock = new VideoPlayoutClock(VideoPlayout.Immediate);
        Arrive(clock, 0, 500);
        clock.SetPeerDelay(new RtpPlayoutDelay(Ms(300), Ms(400)));
        Assert.Equal(TimeSpan.Zero, clock.PlayoutTime(Frame, TimeSpan.Zero));
    }
}
