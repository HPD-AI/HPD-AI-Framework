#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>RFC 8083 formulas at, above and below their thresholds.</summary>
public sealed class CircuitBreakerFormulaTests
{
    [Theory]
    [InlineData(5, 0.02, 0.05, 5.0, 5)]      // k * max(Tf, Tr, Tdr) / Tdr = 5 * 5 / 5
    [InlineData(5, 0.02, 5.0, 5.0, 5)]       // Tr = Tdr: still 5
    [InlineData(5, 0.02, 5.01, 5.0, 6)]      // Tr just above Tdr: ceil(5 * 5.01 / 5) = ceil(5.01)
    [InlineData(5, 0.02, 12.0, 5.0, 12)]     // a 12 s round trip: ceil(5 * 12 / 5)
    [InlineData(5, 10.0, 0.05, 5.0, 10)]     // a 10 s frame interval (comfort noise): ceil(5 * 10 / 5)
    [InlineData(3, 0.02, 0.05, 5.0, 3)]      // k = 3
    [InlineData(5, 0.02, 0.05, 1.0, 5)]      // a 1 s Tdr (reduced intervals): max(0.02, 0.05, 1) = 1, so ceil(5 * 1 / 1)
    [InlineData(5, 0.02, 3.0, 1.0, 15)]      // a 3 s round trip over a 1 s Tdr: ceil(5 * 3 / 1)
    public void MediaTimeout_IsCeilOfKTimesTheLongestOverTdr(int k, double tf, double tr, double tdr, int expected)
    {
        Assert.Equal(expected, CircuitBreakerFormulas.MediaTimeout(k, tf, tr, tdr));
    }

    [Theory]
    [InlineData(1, 0.02, 0.05, 5.0, 5.0, 3)]     // max(0.2, 0.5, 15) = 15; min(15, max(15, 15)) = 15; 3 * 15 / 15 = 3
    [InlineData(1, 0.02, 2.0, 5.0, 5.0, 3)]      // max(0.2, 20, 15) = 20; min(20, 15) = 15: 3
    [InlineData(1, 0.02, 2.0, 5.0, 10.0, 4)]     // Td = 10: min(20, max(15, 30) = 30) = 20; 3 * 20 / 15 = 4
    [InlineData(10, 1.0, 0.05, 5.0, 5.0, 3)]     // 10 * G * Tf = 100, capped by max(15, 3 Td) = 15: 3
    [InlineData(1, 0.02, 2.0, 0.1, 5.0, 150)]    // Tdr = 0.1: max(0.2, 20, 0.3) = 20; min(20, 15) = 15; 3 * 15 / 0.3 = 150
    [InlineData(1, 0.02, 0.05, 0.5, 5.0, 3)]     // Tdr = 0.5: max(0.2, 0.5, 1.5) = 1.5; ceil(3 * 1.5 / 1.5)
    [InlineData(1, 0.02, 0.3, 0.5, 5.0, 6)]      // Tr = 0.3: max(0.2, 3, 1.5) = 3; ceil(3 * 3 / 1.5)
    public void CbInterval_FollowsTheRfcFormula(int g, double tf, double tr, double tdr, double td, int expected)
    {
        Assert.Equal(expected, CircuitBreakerFormulas.CbInterval(g, tf, tr, tdr, td));
    }

    [Fact]
    public void CbInterval_IsAtLeastThreeReportsWhenTdrDominates()
    {
        // 3 x Tdr is one operand of the inner maximum, so with any inputs the interval spans at least three reports unless the
        // outer cap max(15, 3 Td) is smaller than 3 Tdr.
        Assert.Equal(3, CircuitBreakerFormulas.CbInterval(1, 0.02, 0.05, 5.0, 5.0));
        Assert.Equal(1, CircuitBreakerFormulas.CbInterval(1, 0.02, 0.05, 100.0, 5.0));
    }

    [Fact]
    public void Throughput_IsTheMathisEquationWithBEqualToOne()
    {
        // p = 0.06: sqrt(2 x 0.06 / 3) = sqrt(0.04) = 0.2; X = 1000 / (0.1 x 0.2) = 50,000 B/s.
        Assert.Equal(50_000.0, CircuitBreakerFormulas.ThroughputBytesPerSecond(1000, 0.1, 0.06), 6);
    }

    [Fact]
    public void AverageLoss_WeightsEachFractionByItsDuration()
    {
        Assert.Equal(0.25, CircuitBreakerFormulas.AverageLoss([0.1, 0.3], [5.0, 15.0]), 12);
        Assert.Equal(0.0, CircuitBreakerFormulas.AverageLoss([], []));
    }

    [Fact]
    public void DeterministicInterval_HasAFiveSecondMinimum_AndHalfThatForTheFirstPacket()
    {
        Assert.Equal(5.0, CircuitBreakerFormulas.DeterministicInterval(2, 1, true, 6250, 100, false));
        Assert.Equal(2.5, CircuitBreakerFormulas.DeterministicInterval(2, 1, true, 6250, 100, true));
    }

    [Fact]
    public void DeterministicInterval_GivesSendersAQuarterAndReceiversThreeQuartersOfTheBandwidth()
    {
        // 4,000 members, 1 sender (at most 25%): a receiver counts 3,999 receivers over 75% of 6,250 B/s = 4,687.5 B/s.
        double receiver = CircuitBreakerFormulas.DeterministicInterval(4000, 1, false, 6250, 100, false);
        Assert.Equal(100 * 3999 / 4687.5, receiver, 6);

        // A sender counts the one sender over 25%: 100 / 1,562.5 = 0.064 s, so Tmin applies.
        Assert.Equal(5.0, CircuitBreakerFormulas.DeterministicInterval(4000, 1, true, 6250, 100, false));
    }

    [Fact]
    public void DeterministicInterval_WithManySenders_SharesTheBandwidthByAllMembers()
    {
        // 3 senders of 4 members (more than 25%): all share the whole bandwidth: n = 4; 100 x 4 / 100 B/s = 4 s -> Tmin.
        Assert.Equal(5.0, CircuitBreakerFormulas.DeterministicInterval(4, 3, true, 100, 100, false));
        Assert.Equal(8.0, CircuitBreakerFormulas.DeterministicInterval(4, 3, true, 50, 100, false));
    }
}

public sealed class RtcpCircuitBreakerTests
{
    private const uint Audio = 1;
    private const uint Video = 2;

    private sealed class Rig
    {
        public Rig(RtcpCircuitBreakerOptions? options = null)
        {
            Clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero), timersFire: false);
            Clock.Advance(TimeSpan.FromSeconds(1));
            Breaker = new RtcpCircuitBreaker((options ?? new RtcpCircuitBreakerOptions()) with { TimeProvider = Clock });
        }

        public ManualTimeProvider Clock { get; }

        public RtcpCircuitBreaker Breaker { get; }

        public long Now => Clock.GetTimestamp();

        public void Advance(TimeSpan by) => Clock.Advance(by);

        /// <summary>Sends packets of <paramref name="size"/> bytes at <paramref name="bytesPerSecond"/> for <paramref name="duration"/>, each starting a frame.</summary>
        public void Send(TimeSpan duration, uint ssrc, int size, double bytesPerSecond)
        {
            long gap = (long)(size / bytesPerSecond * TimeSpan.TicksPerSecond);
            long end = Now + duration.Ticks;
            while (Now < end)
            {
                Breaker.OnPacketSent(Now, ssrc, size, startsFrame: true);
                Clock.Advance(TimeSpan.FromTicks(gap));
            }
        }

        public CircuitBreakerVerdict Block(uint ssrc, byte fraction, uint highest, double rttSeconds = 0.05, int blocks = 1) =>
            Breaker.OnReportBlock(new ReportBlockObservation
            {
                ReceiveTicks = Now,
                Ssrc = ssrc,
                FractionLost = fraction,
                ExtendedHighestSequence = highest,
                RoundTripTime = TimeSpan.FromSeconds(rttSeconds),
                BlocksInReport = blocks,
            });

        /// <summary>Audio at 50 packets per second of 100 B.</summary>
        public void Audio5s(uint ssrc = Audio) => Send(TimeSpan.FromSeconds(5), ssrc, 100, 5000);
    }

    [Fact]
    public void Options_AreValidatedUpFront()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { FrameGroupSize = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { FrameGroupSize = RtcpCircuitBreaker.MaxFrameGroupSize + 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { NonReportingThreshold = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { RtcpBandwidth = 10 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { ReportMinimumInterval = TimeSpan.FromSeconds(5) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RtcpCircuitBreaker(new RtcpCircuitBreakerOptions { Arming = (CircuitBreakerArming)7 }));
        Assert.Throws<ArgumentNullException>(() => new RtcpCircuitBreaker(null!));
    }

    [Fact]
    public void Td_IsFiveSecondsForASmallSession()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), new Rig().Breaker.DeterministicRtcpInterval);
    }

    // ---- RTCP timeout (section 4.1) ----

    [Fact]
    public void RtcpTimeout_TripsThreeIntervalsAfterTheFirstMediaPacket_ForWebRtcArming()
    {
        var rig = new Rig();
        rig.Send(TimeSpan.FromSeconds(14.9), Audio, 100, 5000);
        Assert.True(rig.Breaker.Armed);
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);

        rig.Send(TimeSpan.FromSeconds(0.2), Audio, 100, 5000);
        CircuitBreakerVerdict verdict = rig.Breaker.Process(rig.Now);
        Assert.Equal(CircuitBreakerAction.Stop, verdict.Action);
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, verdict.Reason);
        Assert.Equal(TimeSpan.FromSeconds(15), verdict.TriggeringInterval);
        Assert.Equal(CircuitBreakerState.Stopped, rig.Breaker.State);

        // The verdict is returned once.
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);
    }

    [Fact]
    public void RtcpTimeout_ExactlyAtThreeTimesTd_Trips_AndJustBeforeDoesNot()
    {
        var rig = new Rig();
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        long start = rig.Now;
        for (int i = 0; i < 750; i++)
        {
            rig.Advance(TimeSpan.FromMilliseconds(20));
            if (rig.Now - start < TimeSpan.FromSeconds(15).Ticks)
            {
                rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
                Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);
            }
        }

        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(start + TimeSpan.FromSeconds(15).Ticks - 1).Action);
        rig.Breaker.OnPacketSent(start + TimeSpan.FromSeconds(15).Ticks - 100, Audio, 100, true);
        Assert.Equal(CircuitBreakerAction.Stop, rig.Breaker.Process(start + TimeSpan.FromSeconds(15).Ticks).Action);
    }

    [Fact]
    public void RtcpTimeout_AnyRtcpPacketResetsTheTimer_ReducedSizeFeedbackIncluded()
    {
        var rig = new Rig();
        rig.Send(TimeSpan.FromSeconds(10), Audio, 100, 5000);

        // A feedback packet with no sender or receiver report counts (RFC 8083 section 5).
        rig.Breaker.OnRtcpReceived(rig.Now, 40);
        rig.Send(TimeSpan.FromSeconds(14.9), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);
        rig.Send(TimeSpan.FromSeconds(0.2), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerAction.Stop, rig.Breaker.Process(rig.Now).Action);
    }

    [Fact]
    public void RtcpTimeout_IsNotCountedWhileTheSenderIsNotSending()
    {
        var rig = new Rig();
        rig.Send(TimeSpan.FromSeconds(1), Audio, 100, 5000);
        rig.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);

        // Sending again starts a new window: the timer runs from the first packet after the pause.
        rig.Send(TimeSpan.FromSeconds(14.9), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);
    }

    [Fact]
    public void FirstReportArming_NeverTripsBeforeTheFirstReportBlock()
    {
        var rig = new Rig(new RtcpCircuitBreakerOptions { Arming = CircuitBreakerArming.FirstReport });
        rig.Send(TimeSpan.FromSeconds(100), Audio, 100, 5000);
        Assert.False(rig.Breaker.Armed);
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);

        rig.Block(Audio, 0, 100);
        Assert.True(rig.Breaker.Armed);
        rig.Send(TimeSpan.FromSeconds(14.9), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);
        rig.Send(TimeSpan.FromSeconds(0.2), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, rig.Breaker.Process(rig.Now).Reason);
    }

    [Fact]
    public void FirstReportArming_AReportBlockAboutAnUnknownSsrcDoesNotArm()
    {
        var rig = new Rig(new RtcpCircuitBreakerOptions { Arming = CircuitBreakerArming.FirstReport });
        rig.Send(TimeSpan.FromSeconds(1), Audio, 100, 5000);
        rig.Block(77, 0, 100);
        Assert.False(rig.Breaker.Armed);
    }

    // ---- Sending held on purpose (design V-S8 section 5.4) ----

    [Fact]
    public void WhileSendingIsHeld_NoTimeoutRuns_AndItCountsAnewFromTheFirstPacketAfter()
    {
        var rig = new Rig();
        rig.Send(TimeSpan.FromSeconds(8), Audio, 100, 5000);
        rig.Breaker.OnSendingHeld(rig.Now);

        // A packet already on its way is still told of.
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        rig.Advance(TimeSpan.FromSeconds(22));
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);

        rig.Breaker.OnSendingReleased(rig.Now);
        rig.Send(TimeSpan.FromSeconds(14.9), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerAction.None, rig.Breaker.Process(rig.Now).Action);

        // The rule itself is as before: 15 s of sending without a report stop the sender.
        rig.Send(TimeSpan.FromSeconds(0.2), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, rig.Breaker.Process(rig.Now).Reason);
    }

    [Fact]
    public void AfterAHold_TheReportsFromBeforeAreDropped()
    {
        var rig = new Rig();
        rig.Audio5s();
        rig.Block(Audio, 0, 100);

        // Four of the five reports that would end a sender whose packets no longer arrive.
        for (int report = 1; report <= 4; report++)
        {
            rig.Audio5s();
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100).Action);
        }

        rig.Breaker.OnSendingHeld(rig.Now);
        rig.Advance(TimeSpan.FromSeconds(20));
        rig.Breaker.OnSendingReleased(rig.Now);

        // The first after the hold only starts anew, though its highest sequence number has not moved and it reports the gap
        // as lost, and four more like it are one short again.
        for (int report = 0; report <= 4; report++)
        {
            rig.Audio5s();
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 255, 100).Action);
        }
    }

    // ---- Media timeout (section 4.2) ----

    [Fact]
    public void MediaTimeout_TripsAfterFiveConsecutiveReportsWithANonIncreasingHighestSequence()
    {
        var rig = new Rig();
        rig.Audio5s();
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100).Action); // baseline
        for (int report = 1; report <= 4; report++)
        {
            rig.Audio5s();
            rig.Breaker.OnRtcpReceived(rig.Now, 60);
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100).Action);
        }

        rig.Audio5s();
        CircuitBreakerVerdict verdict = rig.Block(Audio, 0, 100);
        Assert.Equal(CircuitBreakerAction.Stop, verdict.Action);
        Assert.Equal(CircuitBreakerReason.MediaTimeout, verdict.Reason);
        Assert.Equal(Audio, verdict.Ssrc);
        Assert.Equal(TimeSpan.FromSeconds(25), verdict.TriggeringInterval);
    }

    [Fact]
    public void MediaTimeout_AReportShowingReceptionCancelsTheBreaker()
    {
        var rig = new Rig();
        rig.Audio5s();
        rig.Block(Audio, 0, 100);
        for (int report = 0; report < 4; report++)
        {
            rig.Audio5s();
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100).Action);
        }

        // The fifth report would trip; instead the highest sequence advanced.
        rig.Audio5s();
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 350).Action);

        // The count restarts: four more non-advancing reports do not trip.
        for (int report = 0; report < 4; report++)
        {
            rig.Audio5s();
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 350).Action);
        }
    }

    [Fact]
    public void MediaTimeout_IsCancelledWhenNothingWasSentBetweenTheReports()
    {
        var rig = new Rig();
        rig.Audio5s();
        rig.Block(Audio, 0, 100);
        for (int report = 0; report < 12; report++)
        {
            if (report % 3 == 2)
            {
                // A quiet interval: nothing sent, so the media timeout does not count it and cancels the count.
                rig.Advance(TimeSpan.FromSeconds(5));
            }
            else
            {
                rig.Audio5s();
            }

            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100).Action);
        }
    }

    [Fact]
    public void MediaTimeout_StoppingASenderCancelsIt()
    {
        var rig = new Rig();
        rig.Audio5s();
        rig.Block(Audio, 0, 100);
        for (int report = 0; report < 4; report++)
        {
            rig.Audio5s();
            rig.Block(Audio, 0, 100);
        }

        rig.Breaker.OnSendingStopped(Audio);
        rig.Audio5s();
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100).Action);
    }

    [Fact]
    public void MediaTimeout_ALongRoundTripTimeExtendsTheLimit_AndItIsNeverShortenedWhileCounting()
    {
        var rig = new Rig();
        rig.Audio5s();
        rig.Block(Audio, 0, 100, rttSeconds: 0.05);

        // Reports with Tr rising to 12 s (smoothed 0.8 / 0.2: reaches 12 s only slowly), so use a high value from the start: the
        // smoothed value is 0.8 x 0.05 + 0.2 x 60 = 12.04 s after one such sample, and MEDIA_TIMEOUT = ceil(5 x 12.04 / 5) = 13.
        rig.Audio5s();
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100, rttSeconds: 60).Action);
        for (int report = 0; report < 11; report++)
        {
            rig.Audio5s();
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100, rttSeconds: 0.05).Action);
        }

        // Twelve consecutive reports so far: the limit of 13 (kept although Tr decayed) has not been reached.
        rig.Audio5s();
        CircuitBreakerVerdict verdict = rig.Block(Audio, 0, 100, rttSeconds: 0.05);
        Assert.Equal(CircuitBreakerAction.Stop, verdict.Action);
        Assert.Equal(CircuitBreakerReason.MediaTimeout, verdict.Reason);
    }

    [Fact]
    public void MediaTimeout_ALongFrameIntervalExtendsTheLimit()
    {
        // Comfort noise: a frame every 12 s makes Tf = 12 s, so MEDIA_TIMEOUT = ceil(5 x 12 / 5) = 12.
        var rig = new Rig();
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        rig.Advance(TimeSpan.FromSeconds(12));
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        Assert.Equal(12.0, rig.Breaker.FrameInterval(Audio), 3);
        rig.Block(Audio, 0, 100);
        for (int report = 0; report < 11; report++)
        {
            rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
            rig.Advance(TimeSpan.FromSeconds(5));
            rig.Breaker.OnRtcpReceived(rig.Now, 60);
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, 100).Action);
        }
    }

    [Fact]
    public void AReportBlockOnTheRtxSsrc_CountsLikeAnyOther()
    {
        var rig = new Rig();
        rig.Audio5s();
        rig.Send(TimeSpan.FromSeconds(5), 99, 100, 5000);
        rig.Block(Audio, 0, 100);
        rig.Block(99, 0, 50);

        // The RTX stream's reports stand still while the primary stream's advance: the RTX stream's own media timeout trips.
        CircuitBreakerVerdict verdict = default;
        for (int report = 0; report < 8 && verdict.Action == CircuitBreakerAction.None; report++)
        {
            rig.Audio5s();
            rig.Send(TimeSpan.FromSeconds(0.001), 99, 100, 5000);
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 0, (uint)(100 + 250 * (report + 1))).Action);
            verdict = rig.Block(99, 0, 50);
        }

        Assert.Equal(CircuitBreakerReason.MediaTimeout, verdict.Reason);
        Assert.Equal(99u, verdict.Ssrc);
    }

    // ---- Congestion (section 4.3) ----

    /// <summary>Fraction lost 26/256 = 10.15625%; X = s / (Tr sqrt(2p/3)) for s = 1000 B and Tr = 0.1 s.</summary>
    private static double TcpRate() => 1000.0 / (0.1 * Math.Sqrt(2.0 * (26 / 256.0) / 3.0));

    private static void Reports(Rig rig, double rate, int count, out CircuitBreakerVerdict last, byte fraction = 26, uint startHighest = 1000)
    {
        last = default;
        for (int i = 0; i < count; i++)
        {
            rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
            rig.Breaker.OnRtcpReceived(rig.Now, 60);
            last = rig.Block(Video, fraction, startHighest + (uint)(i + 1) * 100, rttSeconds: 0.1);
        }
    }

    [Fact]
    public void Congestion_SendRateBelowTenTimesTheTcpRate_NeverTrips()
    {
        var rig = new Rig();
        double rate = 9.9 * TcpRate();
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Block(Video, 26, 1000, rttSeconds: 0.1);
        Reports(rig, rate, 8, out CircuitBreakerVerdict last);
        Assert.Equal(CircuitBreakerAction.None, last.Action);
        Assert.Equal(CircuitBreakerState.Normal, rig.Breaker.State);
    }

    [Fact]
    public void Congestion_SendRateAboveTenTimesTheTcpRate_TripsAfterMoreThanCbIntervalReports()
    {
        // CB_INTERVAL is 3 here, so the trip needs more than 3 blocks: the baseline block plus three intervals.
        var rig = new Rig();
        rig.Breaker.SetMinimumSendRate(1000);
        double rate = 10.1 * TcpRate();
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Block(Video, 26, 1000, rttSeconds: 0.1);
        for (int i = 0; i < 2; i++)
        {
            Reports(rig, rate, 1, out CircuitBreakerVerdict early, startHighest: 1000 + (uint)i * 100);
            Assert.Equal(CircuitBreakerAction.None, early.Action);
        }

        Reports(rig, rate, 1, out CircuitBreakerVerdict verdict, startHighest: 1200);
        Assert.Equal(CircuitBreakerAction.ReduceRate, verdict.Action);
        Assert.Equal(CircuitBreakerReason.Congestion, verdict.Reason);
    }

    [Theory]
    [InlineData(300_000, CircuitBreakerAction.None)]
    [InlineData(2_500_000, CircuitBreakerAction.ReduceRate)]
    public void Congestion_AfterADropOfThePath_JudgesTheRateTheSenderHasNow(int bitsPerSecond, CircuitBreakerAction expected)
    {
        // 15 s without loss at 2.5 Mbit/s, then the path drops 1 s into a reporting interval: the next report has 40% loss and a round-trip time of 0.8 s.
        // A sender that has cut its rate goes on, although its rate over the three reports, and over the last one, is still far above ten times X.
        var rig = new Rig();
        rig.Breaker.SetMinimumSendRate(1000);
        const double Before = 2_500_000 / 8.0;
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, Before);
        rig.Block(Video, 0, 1000, rttSeconds: 0.1);
        Reports(rig, Before, 2, out CircuitBreakerVerdict quiet, fraction: 0);
        Assert.Equal(CircuitBreakerAction.None, quiet.Action);

        rig.Send(TimeSpan.FromSeconds(1), Video, 1000, Before);
        rig.Send(TimeSpan.FromSeconds(4), Video, 1000, bitsPerSecond / 8.0);
        Assert.Equal(expected, rig.Block(Video, 102, 3000, rttSeconds: 0.8).Action);
    }

    [Theory]
    [InlineData(20, CircuitBreakerAction.None)]
    [InlineData(0, CircuitBreakerAction.None)]
    [InlineData(200, CircuitBreakerAction.ReduceRate)]
    public void Congestion_AfterADropOfThePath_TheNewestReportMustSayItToo(byte newest, CircuitBreakerAction expected)
    {
        // The report after the drop has 78% loss and the round-trip time of a queue of 2 s. The sender is at 100 kbit/s, in packets of 300 B, 5 s later:
        // over the three reports that is still above ten times X (72 kbit/s, or less), which a path that has settled must not be judged by.
        var rig = new Rig();
        rig.Breaker.SetMinimumSendRate(1000);
        const double Before = 2_500_000 / 8.0;
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, Before);
        rig.Block(Video, 0, 1000, rttSeconds: 0.1);
        Reports(rig, Before, 2, out _, fraction: 0);

        rig.Send(TimeSpan.FromSeconds(5), Video, 300, 100_000 / 8.0);
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Video, 200, 3000, rttSeconds: 2).Action);
        rig.Send(TimeSpan.FromSeconds(5), Video, 300, 100_000 / 8.0);
        Assert.Equal(expected, rig.Block(Video, newest, 3200, rttSeconds: 1.9).Action);
    }

    [Fact]
    public void Congestion_WithATenfoldCutPossible_CutsThenStopsAfterAnotherInterval()
    {
        var rig = new Rig();
        double rate = 12 * TcpRate();
        rig.Breaker.SetMinimumSendRate((long)(rate * 8 / 10) - 10_000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Block(Video, 26, 1000, rttSeconds: 0.1);
        Reports(rig, rate, 3, out CircuitBreakerVerdict first, startHighest: 1000);
        Assert.Equal(CircuitBreakerAction.ReduceRate, first.Action);
        Assert.Equal(CircuitBreakerState.Reduced, rig.Breaker.State);
        Assert.InRange(first.ReducedBitrate, (long)(rate * 8 / 10) - 2000, (long)(rate * 8 / 10) + 2000);
        Assert.Equal(TimeSpan.FromSeconds(15), first.TriggeringInterval);

        // The congestion continues at the reduced rate (still over ten times X): after another CB_INTERVAL reports it stops.
        double reduced = rate / 10;
        CircuitBreakerVerdict verdict = default;
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(CircuitBreakerAction.None, verdict.Action);
            rig.Send(TimeSpan.FromSeconds(5), Video, 1000, reduced);
            verdict = rig.Block(Video, 255, 2000 + (uint)i * 10, rttSeconds: 0.8);
        }

        Assert.Equal(CircuitBreakerAction.Stop, verdict.Action);
        Assert.Equal(CircuitBreakerReason.Congestion, verdict.Reason);
        Assert.Equal(CircuitBreakerState.Stopped, rig.Breaker.State);
    }

    [Fact]
    public void Congestion_AfterACut_AQuietIntervalResumes()
    {
        var rig = new Rig();
        double rate = 12 * TcpRate();
        rig.Breaker.SetMinimumSendRate(1000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Block(Video, 26, 1000, rttSeconds: 0.1);
        Reports(rig, rate, 3, out CircuitBreakerVerdict first, startHighest: 1000);
        Assert.Equal(CircuitBreakerAction.ReduceRate, first.Action);

        CircuitBreakerVerdict verdict = default;
        for (int i = 0; i < 3; i++)
        {
            rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate / 10);
            verdict = rig.Block(Video, 0, 2000 + (uint)i * 10, rttSeconds: 0.1);
        }

        Assert.Equal(CircuitBreakerAction.Resume, verdict.Action);
        Assert.Equal(CircuitBreakerState.Normal, rig.Breaker.State);
    }

    [Fact]
    public void Congestion_WithNoTenfoldCutPossible_StopsAtOnce()
    {
        // The minimum send rate is above a tenth of the send rate, as for G.711 or Opus at its floor: no cut, stop (RFC 8083 section 4.3).
        var rig = new Rig();
        double rate = 12 * TcpRate();
        rig.Breaker.SetMinimumSendRate((long)(rate * 8 / 10) + 1000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Block(Video, 26, 1000, rttSeconds: 0.1);
        Reports(rig, rate, 3, out CircuitBreakerVerdict verdict, startHighest: 1000);
        Assert.Equal(CircuitBreakerAction.Stop, verdict.Action);
        Assert.Equal(CircuitBreakerReason.Congestion, verdict.Reason);
    }

    [Fact]
    public void Congestion_TheCutDecisionUsesTheTotalSendRateOfAllStreams()
    {
        // Audio alone (40 kbit/s) cannot be cut tenfold above a 6 kbit/s minimum, but with 1.2 Mbit/s of video the transport can.
        var rig = new Rig();
        double videoRate = 12 * TcpRate();
        rig.Breaker.SetMinimumSendRate(6_000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, videoRate);
        rig.Block(Video, 26, 1000, rttSeconds: 0.1);
        Reports(rig, videoRate, 3, out CircuitBreakerVerdict verdict, startHighest: 1000);
        Assert.Equal(CircuitBreakerAction.ReduceRate, verdict.Action);
    }

    // What the transport's congestion feedback says: of a path that loses a tenth at a round trip of 0.1 s, the stream at 12 times the
    // TCP rate still trips; a path without loss is well.
    private const double Bad = 0.1;
    private const double Good = 0;

    /// <summary>Video at <paramref name="rate"/> for <paramref name="duration"/> with a feedback and a timer call every 100 ms; the first verdict and when it came.</summary>
    private static (CircuitBreakerVerdict Verdict, TimeSpan After) Feedback(Rig rig, double rate, TimeSpan duration, double? loss)
    {
        long start = rig.Now;
        for (TimeSpan at = TimeSpan.Zero; at < duration;)
        {
            rig.Send(TimeSpan.FromMilliseconds(100), Video, 1000, rate);
            at = TimeSpan.FromTicks(rig.Now - start);
            rig.Breaker.OnRtcpReceived(rig.Now, 60);
            if (loss is { } lost)
            {
                rig.Breaker.OnTransportFeedback(rig.Now, lost, TimeSpan.FromMilliseconds(100));
            }

            CircuitBreakerVerdict verdict = rig.Breaker.Process(rig.Now);
            if (verdict.Action != CircuitBreakerAction.None)
            {
                return (verdict, at);
            }
        }

        return (default, duration);
    }

    // Reports at 12 times the TCP rate up to the one that trips, with the feedback's word just before it (none when null).
    private static (Rig Rig, double Rate, CircuitBreakerVerdict Verdict) Tripping(double? loss, bool cutPossible = true, TimeSpan feedbackAge = default)
    {
        var rig = new Rig();
        double rate = 12 * TcpRate();
        rig.Breaker.SetMinimumSendRate(cutPossible ? 1000 : (long)(rate * 8 / 10) + 1000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Block(Video, 26, 1000, rttSeconds: 0.1);
        Reports(rig, rate, 2, out _, startHighest: 1000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        if (loss is { } lost)
        {
            rig.Breaker.OnTransportFeedback(rig.Now - feedbackAge.Ticks, lost, TimeSpan.FromMilliseconds(100));
        }

        return (rig, rate, rig.Block(Video, 26, 1200, rttSeconds: 0.1));
    }

    [Fact]
    public void Feedback_ATripOnStaleLoss_IsDropped()
    {
        (Rig rig, double rate, CircuitBreakerVerdict verdict) = Tripping(Good);
        Assert.Equal(CircuitBreakerAction.None, verdict.Action);
        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate, TimeSpan.FromSeconds(4), Good).Verdict.Action);
        Assert.Equal(CircuitBreakerState.Normal, rig.Breaker.State);
    }

    [Theory]
    [InlineData(true, CircuitBreakerAction.ReduceRate)]
    [InlineData(false, CircuitBreakerAction.Stop)]
    public void Feedback_ATripThatStillHolds_IsGivenTwoSecondsLater(bool cutPossible, CircuitBreakerAction expected)
    {
        (Rig rig, double rate, CircuitBreakerVerdict verdict) = Tripping(Bad, cutPossible);
        Assert.Equal(CircuitBreakerAction.None, verdict.Action);
        (verdict, TimeSpan after) = Feedback(rig, rate, TimeSpan.FromSeconds(4), Bad);
        Assert.Equal(expected, verdict.Action);
        Assert.Equal(CircuitBreakerReason.Congestion, verdict.Reason);
        Assert.InRange(after.TotalSeconds, 2.0, 2.2);
    }

    [Fact]
    public void Feedback_OlderThanASecondAtTheTrip_LeavesTheReportToDecideAtOnce()
    {
        Assert.Equal(CircuitBreakerAction.ReduceRate, Tripping(null).Verdict.Action);
        Assert.Equal(CircuitBreakerAction.ReduceRate, Tripping(Good, feedbackAge: TimeSpan.FromMilliseconds(1001)).Verdict.Action);
    }

    [Fact]
    public void Feedback_ThatStopsWhileTheTripWaits_LeavesTheReportToDecide()
    {
        // What it last said was good, but it is more than a second old when the trip is confirmed.
        (Rig rig, double rate, _) = Tripping(Good);
        (CircuitBreakerVerdict verdict, TimeSpan after) = Feedback(rig, rate, TimeSpan.FromSeconds(4), null);
        Assert.Equal(CircuitBreakerAction.ReduceRate, verdict.Action);
        Assert.InRange(after.TotalSeconds, 2.0, 2.2);
    }

    [Fact]
    public void Feedback_WithoutARoundTripTime_SaysNothing()
    {
        (Rig rig, _, _) = Tripping(null);
        var other = new Rig();
        other.Breaker.OnTransportFeedback(other.Now, 0, TimeSpan.Zero);
        Assert.Equal(CircuitBreakerState.Reduced, rig.Breaker.State);
        double rate = 12 * TcpRate();
        other.Breaker.SetMinimumSendRate(1000);
        other.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        other.Block(Video, 26, 1000, rttSeconds: 0.1);
        Reports(other, rate, 2, out _, startHighest: 1000);
        other.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        other.Breaker.OnTransportFeedback(other.Now, 0, TimeSpan.Zero);
        Assert.Equal(CircuitBreakerAction.ReduceRate, other.Block(Video, 26, 1200, rttSeconds: 0.1).Action);
    }

    [Fact]
    public void Feedback_ATripOfAStreamThatStopped_IsDropped()
    {
        (Rig rig, double rate, _) = Tripping(Bad);
        rig.Breaker.OnSendingStopped(Video);
        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate, TimeSpan.FromSeconds(4), Bad).Verdict.Action);
        Assert.Equal(CircuitBreakerState.Normal, rig.Breaker.State);
    }

    [Fact]
    public void Feedback_ATripThatWaits_IsDroppedByAResume()
    {
        (Rig rig, double rate, _) = Tripping(null);

        // Two more reports with loss after the cut, then the third trips again and waits. A clean report follows at once: resumed.
        Reports(rig, rate, 2, out _, startHighest: 2000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Breaker.OnTransportFeedback(rig.Now, Bad, TimeSpan.FromMilliseconds(100));
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Video, 26, 2200, rttSeconds: 0.1).Action);
        rig.Send(TimeSpan.FromMilliseconds(100), Video, 1000, rate);
        Assert.Equal(CircuitBreakerAction.Resume, rig.Block(Video, 0, 2300, rttSeconds: 0.1).Action);

        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate, TimeSpan.FromSeconds(4), Bad).Verdict.Action);
        Assert.Equal(CircuitBreakerState.Normal, rig.Breaker.State);
    }

    [Fact]
    public void Feedback_EndsACut_AfterTwoSecondsOfGoodFeedback()
    {
        (Rig rig, double rate, _) = Tripping(null);
        (CircuitBreakerVerdict verdict, TimeSpan after) = Feedback(rig, rate / 10, TimeSpan.FromSeconds(4), Good);
        Assert.Equal(CircuitBreakerAction.Resume, verdict.Action);
        Assert.InRange(after.TotalSeconds, 2.0, 2.2);
        Assert.Equal(CircuitBreakerState.Normal, rig.Breaker.State);
    }

    [Fact]
    public void Feedback_ThatWouldTripTheRateBeforeTheCut_StartsTheTwoSecondsAgain()
    {
        // The reduced rate is fine on this path; the rate before the cut is what counts.
        (Rig rig, double rate, _) = Tripping(null);
        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate / 10, TimeSpan.FromSeconds(1.5), Good).Verdict.Action);
        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate / 10, TimeSpan.FromSeconds(0.3), Bad).Verdict.Action);
        (CircuitBreakerVerdict verdict, TimeSpan after) = Feedback(rig, rate / 10, TimeSpan.FromSeconds(4), Good);
        Assert.Equal(CircuitBreakerAction.Resume, verdict.Action);
        Assert.InRange(after.TotalSeconds, 2.0, 2.2);
    }

    [Fact]
    public void Feedback_NoneOrStale_DoesNotEndACut()
    {
        (Rig rig, double rate, _) = Tripping(null);
        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate / 10, TimeSpan.FromSeconds(5), null).Verdict.Action);

        // One good feedback is fresh for a second only.
        rig.Breaker.OnTransportFeedback(rig.Now, Good, TimeSpan.FromMilliseconds(100));
        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate / 10, TimeSpan.FromSeconds(5), null).Verdict.Action);
        Assert.Equal(CircuitBreakerState.Reduced, rig.Breaker.State);
    }

    [Fact]
    public void Feedback_BadWhileASecondTripWaits_DoesNotCountTowardsTheEndOfTheCut()
    {
        (Rig rig, double rate, _) = Tripping(null);
        Reports(rig, rate, 2, out _, startHighest: 2000);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, rate);
        rig.Breaker.OnTransportFeedback(rig.Now, Bad, TimeSpan.FromMilliseconds(100));
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Video, 26, 2200, rttSeconds: 0.1).Action);

        // The stream is cut: the waiting trip is dropped at 2 s. The feedback would trip the rate before the cut until 1.5 s.
        Assert.Equal(CircuitBreakerAction.None, Feedback(rig, rate / 20, TimeSpan.FromSeconds(1.5), Bad).Verdict.Action);
        (CircuitBreakerVerdict verdict, TimeSpan after) = Feedback(rig, rate / 20, TimeSpan.FromSeconds(4), Good);
        Assert.Equal(CircuitBreakerAction.Resume, verdict.Action);
        Assert.InRange(after.TotalSeconds, 1.9, 2.2);
    }

    [Fact]
    public void Feedback_DoesNotDelayTheTimeouts()
    {
        var media = new Rig();
        media.Audio5s();
        media.Block(Audio, 0, 100);
        CircuitBreakerVerdict verdict = default;
        for (int report = 0; report < 5; report++)
        {
            media.Audio5s();
            media.Breaker.OnTransportFeedback(media.Now, Good, TimeSpan.FromMilliseconds(100));
            verdict = media.Block(Audio, 0, 100);
        }

        Assert.Equal(CircuitBreakerReason.MediaTimeout, verdict.Reason);

        var rtcp = new Rig();
        rtcp.Send(TimeSpan.FromSeconds(15), Audio, 100, 5000);
        rtcp.Breaker.OnTransportFeedback(rtcp.Now, Good, TimeSpan.FromMilliseconds(100));
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, rtcp.Breaker.Process(rtcp.Now).Reason);
    }

    [Fact]
    public void Congestion_RequiresAtLeastOnePacketPerMaxOfTdrAndTr()
    {
        // Packets 6 s apart (more than Tdr = 5 s): the precondition fails, so no trip however high the loss is.
        var rig = new Rig();
        rig.Breaker.SetMinimumSendRate(1);
        rig.Breaker.OnPacketSent(rig.Now, Video, 1000, true);
        rig.Block(Video, 255, 1000, rttSeconds: 0.1);
        for (int i = 0; i < 8; i++)
        {
            rig.Advance(TimeSpan.FromSeconds(3));
            rig.Breaker.OnPacketSent(rig.Now, Video, 1000, true);
            rig.Advance(TimeSpan.FromSeconds(3));
            rig.Breaker.OnPacketSent(rig.Now, Video, 1000, true);
            Assert.Equal(CircuitBreakerAction.None, rig.Block(Video, 255, 1000 + (uint)(i + 1) * 2, rttSeconds: 0.1).Action);
        }
    }

    [Fact]
    public void Congestion_WithoutALossOrWithoutARoundTripTime_NeverTrips()
    {
        var rig = new Rig();
        rig.Breaker.SetMinimumSendRate(1);
        rig.Send(TimeSpan.FromSeconds(5), Video, 1000, 1_000_000);
        rig.Block(Video, 0, 1000, rttSeconds: 0.1);
        Reports(rig, 1_000_000, 6, out CircuitBreakerVerdict none, fraction: 0);
        Assert.Equal(CircuitBreakerAction.None, none.Action);

        var noRtt = new Rig();
        noRtt.Breaker.SetMinimumSendRate(1);
        noRtt.Send(TimeSpan.FromSeconds(5), Video, 1000, 1_000_000);
        noRtt.Block(Video, 255, 1000, rttSeconds: 0);
        for (int i = 0; i < 6; i++)
        {
            noRtt.Send(TimeSpan.FromSeconds(5), Video, 1000, 1_000_000);
            Assert.Equal(CircuitBreakerAction.None, noRtt.Block(Video, 255, 1000 + (uint)(i + 1) * 100, rttSeconds: 0).Action);
        }
    }

    [Fact]
    public void Congestion_UsesTheMeanPacketSizeOverTheLastFourFrames()
    {
        // G = 1: four frames. Frames of 100 B and one of 500 B: the mean over the last four frames.
        var rig = new Rig();
        for (int i = 0; i < 4; i++)
        {
            rig.Breaker.OnPacketSent(rig.Now, Video, 100, true);
            rig.Advance(TimeSpan.FromMilliseconds(33));
        }

        Assert.Equal(100.0, rig.Breaker.AveragePacketSize(Video), 6);
        rig.Breaker.OnPacketSent(rig.Now, Video, 500, true);
        Assert.Equal(200.0, rig.Breaker.AveragePacketSize(Video), 6);

        // Further packets of the same frame average in without starting a new frame: frames (100, 100, 100, 500 + 300 + 300).
        rig.Breaker.OnPacketSent(rig.Now, Video, 300, false);
        rig.Breaker.OnPacketSent(rig.Now, Video, 300, false);
        Assert.Equal((100 + 100 + 100 + 500 + 300 + 300) / 6.0, rig.Breaker.AveragePacketSize(Video), 6);
    }

    [Fact]
    public void Congestion_TheFrameWindowGrowsWithTheGroupSize()
    {
        var rig = new Rig(new RtcpCircuitBreakerOptions { FrameGroupSize = 2 });
        for (int i = 0; i < 8; i++)
        {
            rig.Breaker.OnPacketSent(rig.Now, Video, 100, true);
        }

        rig.Breaker.OnPacketSent(rig.Now, Video, 900, true);
        Assert.Equal((7 * 100 + 900) / 8.0, rig.Breaker.AveragePacketSize(Video), 6);
    }

    [Fact]
    public void FrameInterval_IsTheLargestIntervalOfTheLastTenSeconds()
    {
        var rig = new Rig();
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        rig.Advance(TimeSpan.FromMilliseconds(20));
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        rig.Advance(TimeSpan.FromMilliseconds(300));
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        rig.Advance(TimeSpan.FromMilliseconds(20));
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        Assert.Equal(0.3, rig.Breaker.FrameInterval(Audio), 3);

        // Ten seconds later the long gap has left the window.
        rig.Advance(TimeSpan.FromSeconds(11));
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        rig.Advance(TimeSpan.FromMilliseconds(20));
        rig.Breaker.OnPacketSent(rig.Now, Audio, 100, true);
        Assert.Equal(11.0, rig.Breaker.FrameInterval(Audio), 3);
    }

    [Fact]
    public void ReportBlocksAboutOtherSsrcs_AreIgnored()
    {
        var rig = new Rig();
        rig.Audio5s();
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(CircuitBreakerAction.None, rig.Block(555, 255, 10).Action);
        }
    }

    [Fact]
    public void AfterAStop_NothingTripsAgain()
    {
        var rig = new Rig();
        rig.Send(TimeSpan.FromSeconds(16), Audio, 100, 5000);
        Assert.Equal(CircuitBreakerAction.Stop, rig.Breaker.Process(rig.Now).Action);
        Assert.Equal(CircuitBreakerAction.None, rig.Block(Audio, 255, 1).Action);
        Assert.Equal(CircuitBreakerState.Stopped, rig.Breaker.State);
    }

    [Fact]
    public void TheTriggeringIntervalOfAMediaTimeout_CoversTheReportsItWaitedFor()
    {
        var rig = new Rig();
        rig.Audio5s();
        rig.Block(Audio, 0, 100);
        CircuitBreakerVerdict verdict = default;
        for (int report = 0; report < 5; report++)
        {
            rig.Audio5s();
            verdict = rig.Block(Audio, 0, 100);
        }

        Assert.Equal(TimeSpan.FromSeconds(25), verdict.TriggeringInterval);
    }
}
