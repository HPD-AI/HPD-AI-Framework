#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>
/// The delay estimators of design section 4.2 against traces built from the formulas they implement (libwebrtc constants are
/// cited in the source; nothing is copied from a reference tree). Times are in microseconds unless a name says milliseconds.
/// </summary>
public sealed class InterArrivalDeltaTests
{
    private const long Ms = 1000;

    [Fact]
    public void ThreeGroups_YieldTheDeltaBetweenTheFirstTwo()
    {
        // Packets sent 10 ms apart are three groups (send time group length is 5 ms) with no burst: arrivals at 100, 110, 125 ms.
        var detector = new InterArrivalDelta(5 * Ms);
        Assert.False(detector.ComputeDeltas(0, 100 * Ms, 100 * Ms, 1000, out _, out _));
        Assert.False(detector.ComputeDeltas(10 * Ms, 110 * Ms, 110 * Ms, 1000, out _, out _));

        // The third packet completes group 2: send delta 10 - 0, arrival delta 110 - 100.
        Assert.True(detector.ComputeDeltas(20 * Ms, 125 * Ms, 125 * Ms, 1000, out long send, out long arrival));
        Assert.Equal(10 * Ms, send);
        Assert.Equal(10 * Ms, arrival);

        // The fourth completes group 3: send 20 - 10, arrival 125 - 110.
        Assert.True(detector.ComputeDeltas(30 * Ms, 150 * Ms, 150 * Ms, 1000, out send, out arrival));
        Assert.Equal(10 * Ms, send);
        Assert.Equal(15 * Ms, arrival);
    }

    [Fact]
    public void BurstRule_KeepsAPacketWithNegativePropagationDeltaInTheCurrentGroup()
    {
        // Packet 2 is 8 ms after packet 1 (more than the 5 ms group length) but arrives 2 ms later: propagation delta 2 - 8 = -6 ms,
        // arrival delta 2 ms (at most 5 ms), within 100 ms of the group's first arrival: it belongs to the burst.
        var detector = new InterArrivalDelta(5 * Ms);
        detector.ComputeDeltas(0, 100 * Ms, 100 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(8 * Ms, 102 * Ms, 102 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(20 * Ms, 120 * Ms, 120 * Ms, 1000, out _, out _);

        // The group {0, 8} completed at 102 ms, last send 8 ms. Packet 4 yields group 3's delta against it.
        Assert.True(detector.ComputeDeltas(30 * Ms, 130 * Ms, 130 * Ms, 1000, out long send, out long arrival));
        Assert.Equal(12 * Ms, send);
        Assert.Equal(18 * Ms, arrival);
    }

    [Fact]
    public void SendTimeDeltaZero_IsAlwaysTheSameBurst()
    {
        var detector = new InterArrivalDelta(5 * Ms);
        detector.ComputeDeltas(0, 100 * Ms, 100 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(0, 130 * Ms, 130 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(10 * Ms, 140 * Ms, 140 * Ms, 1000, out _, out _);

        // Group 1 completed at 130 ms (both packets); group 2 at 140 ms.
        Assert.True(detector.ComputeDeltas(20 * Ms, 150 * Ms, 150 * Ms, 1000, out long send, out long arrival));
        Assert.Equal(10 * Ms, send);
        Assert.Equal(10 * Ms, arrival);
    }

    [Fact]
    public void ThreeReorderedGroups_ResetTheFilter()
    {
        // Group B's last packet arrives at 90 ms, before group A's last packet (100 ms): when the next group starts, the arrival
        // delta between B and A is negative. Three in a row reset (inter_arrival_delta.h, kReorderedResetThreshold).
        var detector = new InterArrivalDelta(5 * Ms);
        detector.ComputeDeltas(0, 100 * Ms, 100 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(10 * Ms, 110 * Ms, 110 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(11 * Ms, 90 * Ms, 111 * Ms, 1000, out _, out _);
        Assert.False(detector.ComputeDeltas(30 * Ms, 130 * Ms, 130 * Ms, 1000, out _, out _));
        Assert.False(detector.ComputeDeltas(40 * Ms, 140 * Ms, 140 * Ms, 1000, out _, out _));
        Assert.False(detector.ComputeDeltas(50 * Ms, 150 * Ms, 150 * Ms, 1000, out _, out _));

        // After the reset the first packets start a fresh history: two groups produce no delta yet.
        Assert.False(detector.ComputeDeltas(60 * Ms, 200 * Ms, 200 * Ms, 1000, out _, out _));
        Assert.False(detector.ComputeDeltas(70 * Ms, 210 * Ms, 210 * Ms, 1000, out _, out _));
        Assert.True(detector.ComputeDeltas(80 * Ms, 220 * Ms, 220 * Ms, 1000, out long send, out long arrival));
        Assert.Equal(10 * Ms, send);
        Assert.Equal(10 * Ms, arrival);
    }

    [Fact]
    public void OneOrTwoReorderedGroups_DoNotResetTheFilter()
    {
        var detector = new InterArrivalDelta(5 * Ms);
        detector.ComputeDeltas(0, 100 * Ms, 100 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(10 * Ms, 110 * Ms, 110 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(11 * Ms, 90 * Ms, 111 * Ms, 1000, out _, out _);
        Assert.False(detector.ComputeDeltas(30 * Ms, 130 * Ms, 130 * Ms, 1000, out _, out _));
        Assert.False(detector.ComputeDeltas(40 * Ms, 140 * Ms, 140 * Ms, 1000, out _, out _));

        // A third packet in the same group raises the group's completion time above A's again: deltas resume without a reset.
        detector.ComputeDeltas(12 * Ms, 120 * Ms, 150 * Ms, 1000, out _, out _);
        Assert.True(detector.ComputeDeltas(50 * Ms, 160 * Ms, 160 * Ms, 1000, out long send, out long arrival));
        Assert.Equal(12 * Ms, send);
        Assert.Equal(20 * Ms, arrival);
    }

    [Fact]
    public void ArrivalClockJumpOfThreeSeconds_ResetsTheFilter()
    {
        var detector = new InterArrivalDelta(5 * Ms);
        detector.ComputeDeltas(0, 100 * Ms, 100 * Ms, 1000, out _, out _);
        detector.ComputeDeltas(10 * Ms, 110 * Ms, 110 * Ms, 1000, out _, out _);

        // Arrival advanced 3.01 s while the local system clock advanced 10 ms: the remote clock jumped.
        detector.ComputeDeltas(20 * Ms, 3_120 * Ms, 120 * Ms, 1000, out _, out _);
        Assert.False(detector.ComputeDeltas(30 * Ms, 3_130 * Ms, 130 * Ms, 1000, out _, out _));
    }
}

public sealed class TrendlineEstimatorTests
{
    private static BandwidthUsage Feed(TrendlineEstimator estimator, int updates, double receiveDelta, double sendDelta, ref double arrival, out bool sawOveruse)
    {
        sawOveruse = false;
        for (int i = 0; i < updates; i++)
        {
            arrival += receiveDelta;
            estimator.Update(receiveDelta, sendDelta, arrival);
            sawOveruse |= estimator.State == BandwidthUsage.Overusing;
        }

        return estimator.State;
    }

    [Fact]
    public void ConstantDelay_StaysNormal()
    {
        var estimator = new TrendlineEstimator();
        double arrival = 1000;
        BandwidthUsage state = Feed(estimator, 200, 10, 10, ref arrival, out bool overused);
        Assert.Equal(BandwidthUsage.Normal, state);
        Assert.False(overused);
    }

    [Fact]
    public void QueueBuilding_IsDetectedAsOveruse()
    {
        // Each group arrives 1 ms later relative to its send delta: a queue grows by 1 ms per 10 ms. The smoothed accumulated
        // delay then has slope 1/11 per ms, and the modified trend min(n, 60) x slope x 4 exceeds the 12.5 threshold.
        var estimator = new TrendlineEstimator();
        double arrival = 1000;
        Feed(estimator, 100, 11, 10, ref arrival, out bool overused);
        Assert.True(overused);
    }

    [Fact]
    public void QueueDraining_IsDetectedAsUnderuse()
    {
        var estimator = new TrendlineEstimator();
        double arrival = 1000;
        BandwidthUsage state = Feed(estimator, 100, 9, 10, ref arrival, out bool overused);
        Assert.Equal(BandwidthUsage.Underusing, state);
        Assert.False(overused);
    }

    [Fact]
    public void FewerThanTwoDeltas_NeverTrigger()
    {
        var estimator = new TrendlineEstimator();
        estimator.Update(500, 10, 1500);
        Assert.Equal(BandwidthUsage.Normal, estimator.State);
    }

    [Fact]
    public void Threshold_AdaptsDownToItsFloorOfSix()
    {
        // With a flat trend |m| is below the threshold, so it moves by k_down (0.039) x (|m| - threshold) x min(dt, 100 ms) each update.
        var estimator = new TrendlineEstimator();
        Assert.Equal(12.5, estimator.Threshold);
        double arrival = 1000;
        Feed(estimator, 50, 10, 10, ref arrival, out _);
        Assert.Equal(6.0, estimator.Threshold);
    }

    [Fact]
    public void Threshold_IsNotUpdatedWhenTheTrendExceedsItByMoreThanFifteen()
    {
        var estimator = new TrendlineEstimator();
        double arrival = 1000;
        Feed(estimator, 50, 10, 10, ref arrival, out _);
        double before = estimator.Threshold;

        // A single 5 s delay jump: |m| is far above threshold + 15, so the threshold stays (trendline_estimator.cc, kMaxAdaptOffsetMs).
        arrival += 10;
        estimator.Update(5010, 10, arrival);
        Assert.Equal(before, estimator.Threshold);
    }

    [Fact]
    public void Threshold_RisesWithModerateOveruseUpToItsCeiling()
    {
        var estimator = new TrendlineEstimator();
        double arrival = 1000;
        Feed(estimator, 300, 11, 10, ref arrival, out _);
        Assert.InRange(estimator.Threshold, 6.0, 600.0);
        Assert.True(estimator.Threshold > 12.5);
    }
}

public sealed class LinkCapacityEstimatorTests
{
    [Fact]
    public void FirstOveruseSample_SetsTheEstimateAndTheDeviationFloor()
    {
        var estimator = new LinkCapacityEstimator();
        Assert.False(estimator.HasEstimate);
        Assert.Equal(double.PositiveInfinity, estimator.UpperBound);
        Assert.Equal(0.0, estimator.LowerBound);

        estimator.OnOveruseDetected(1_000_000);

        // error 0, so the deviation is 0.95 x 0.4 clamped to its floor 0.4; sigma = sqrt(0.4 x 1000 kbit/s) = 20 kbit/s.
        Assert.Equal(1_000_000, estimator.Estimate);
        Assert.Equal(1_060_000.0, estimator.UpperBound, 3);
        Assert.Equal(940_000.0, estimator.LowerBound, 3);
    }

    [Fact]
    public void SecondSample_UsesAlphaFivePercentAndClampsTheDeviationAtTwoPointFive()
    {
        var estimator = new LinkCapacityEstimator();
        estimator.OnOveruseDetected(1_000_000);
        estimator.OnOveruseDetected(2_000_000);

        // estimate 0.95 x 1000 + 0.05 x 2000 = 1050; error -950 gives 0.95 x 0.4 + 0.05 x 950^2 / 1050 = 43, clamped to 2.5;
        // sigma = sqrt(2.5 x 1050) = 51.2 kbit/s.
        Assert.Equal(1_050_000, estimator.Estimate);
        Assert.Equal((1050 + 3 * Math.Sqrt(2.5 * 1050)) * 1000, estimator.UpperBound, 3);
    }

    [Fact]
    public void ProbeSample_UsesAlphaOneHalf()
    {
        var estimator = new LinkCapacityEstimator();
        estimator.OnOveruseDetected(1_000_000);
        estimator.OnProbeRate(2_000_000);
        Assert.Equal(1_500_000, estimator.Estimate);
    }

    [Fact]
    public void Reset_ForgetsTheEstimate()
    {
        var estimator = new LinkCapacityEstimator();
        estimator.OnOveruseDetected(1_000_000);
        estimator.Reset();
        Assert.False(estimator.HasEstimate);
    }
}

public sealed class AimdRateControlTests
{
    private const long Second = 1_000_000;

    private static AimdRateControl Started(long bitrate)
    {
        var control = new AimdRateControl();
        control.SetStartBitrate(bitrate);
        return control;
    }

    [Theory]
    [InlineData(0, 845_000)]
    [InlineData(50_000, 845_000)]
    [InlineData(75_000, 795_000)]
    [InlineData(100_000, 745_000)]
    [InlineData(100_001, 845_000)]
    public void Decrease_GoesDeeperWithAStandingQueueBetween50And100Milliseconds(long queue, long expected)
    {
        AimdRateControl control = Started(2_000_000);
        Assert.Equal(expected, control.Update(BandwidthUsage.Overusing, 1_000_000, 10 * Second, queue));
    }

    [Fact]
    public void FirstNormalUpdate_StartsIncreasingWithTheOneKilobitFloor()
    {
        AimdRateControl control = Started(1_000_000);
        long rate = control.Update(BandwidthUsage.Normal, null, 10 * Second, 0);

        // dt = 0 gives alpha = 1, so the increase is max(0, 1 kbit/s).
        Assert.Equal(1_001_000, rate);
    }

    [Fact]
    public void MultiplicativeIncrease_IsEightPercentPerSecond()
    {
        AimdRateControl control = Started(1_000_000);
        control.Update(BandwidthUsage.Normal, null, 10 * Second, 0);
        long rate = control.Update(BandwidthUsage.Normal, null, 11 * Second, 0);

        // 1.08^1 - 1 = 0.08 of 1,001,000 = 80,080.
        Assert.Equal(1_081_080, rate);
    }

    [Fact]
    public void MultiplicativeIncrease_ExponentIsCappedAtOneSecond()
    {
        AimdRateControl control = Started(1_000_000);
        control.Update(BandwidthUsage.Normal, null, 10 * Second, 0);
        long rate = control.Update(BandwidthUsage.Normal, null, 20 * Second, 0);
        Assert.Equal(1_081_080, rate);
    }

    [Fact]
    public void Increase_IsCappedAtOnePointFiveTimesAcknowledgedPlusTenKilobits()
    {
        AimdRateControl control = Started(1_000_000);
        control.Update(BandwidthUsage.Normal, null, 10 * Second, 0);

        // acknowledged 400 kbit/s: the cap 1.5 x 400 + 10 = 610 kbit/s is below the current rate, so nothing increases.
        long rate = control.Update(BandwidthUsage.Normal, 400_000, 11 * Second, 0);
        Assert.Equal(1_001_000, rate);

        // acknowledged 700 kbit/s: the cap is 1,060 kbit/s, above the current rate: increase, bounded by the cap.
        rate = control.Update(BandwidthUsage.Normal, 700_000, 12 * Second, 0);
        Assert.Equal(1_060_000, rate);
    }

    [Fact]
    public void Decrease_GoesToZeroPointEightFiveTimesAcknowledgedMinusFiveKilobits()
    {
        AimdRateControl control = Started(1_000_000);
        long rate = control.Update(BandwidthUsage.Overusing, 800_000, 10 * Second, 0);
        Assert.Equal(675_000, rate);
        Assert.False(control.IsDecreasing);
    }

    [Fact]
    public void Decrease_ThatWouldRaiseTheRate_FallsBackToTheLinkCapacityEstimate()
    {
        // Review B3 (aimd_rate_control.cc:262-278). Current 1,000 kbit/s; acknowledged 1,300 kbit/s gives 0.85 x 1300 - 5 = 1,100,
        // above the current rate. With a link-capacity estimate of 800 kbit/s the decrease is 0.85 x 800 = 680 kbit/s.
        AimdRateControl control = Started(1_000_000);
        control.LinkCapacity.OnOveruseDetected(800_000);
        long rate = control.Update(BandwidthUsage.Overusing, 1_300_000, 10 * Second, 0);
        Assert.Equal(680_000, rate);
    }

    [Fact]
    public void Decrease_ThatWouldRaiseTheRate_WithNoLinkCapacityEstimate_LeavesTheRate()
    {
        AimdRateControl control = Started(1_000_000);
        long rate = control.Update(BandwidthUsage.Overusing, 1_300_000, 10 * Second, 0);
        Assert.Equal(1_000_000, rate);
    }

    [Fact]
    public void Decrease_BelowTheCurrentRateOnlyWhenTheFallbackAlsoDecreases()
    {
        // The fallback 0.85 x 1200 = 1,020 kbit/s is above the current 1,000 kbit/s: no decrease is applied.
        AimdRateControl control = Started(1_000_000);
        control.LinkCapacity.OnOveruseDetected(1_200_000);
        long rate = control.Update(BandwidthUsage.Overusing, 1_300_000, 10 * Second, 0);
        Assert.Equal(1_000_000, rate);
    }

    [Fact]
    public void WithALinkCapacityEstimate_IncreaseIsAdditive()
    {
        // current 600 kbit/s: a 30 fps frame is 2,500 B = 3 packets of 833.3 B; response time 2 x (200 + 100 ms) = 0.6 s;
        // 833.3 x 8 / 0.6 = 11,111 bit/s per second.
        AimdRateControl control = Started(600_000);
        Assert.Equal(11_111.1, control.NearMaxIncreaseRateBitsPerSecond(), 1);
        control.LinkCapacity.OnOveruseDetected(650_000);
        control.Update(BandwidthUsage.Normal, 600_000, 10 * Second, 0);
        long rate = control.Update(BandwidthUsage.Normal, 600_000, 11 * Second, 0);
        Assert.Equal(600_000 + 11_111, rate);
    }

    [Fact]
    public void AdditiveIncrease_HasAFourKilobitPerSecondFloor()
    {
        // 50 kbit/s: 208 B frame in 1 packet; 208 x 8 / 0.6 = 2,778 bit/s, below the 4 kbit/s floor.
        Assert.Equal(4000.0, Started(50_000).NearMaxIncreaseRateBitsPerSecond());
    }

    [Fact]
    public void AdditiveIncrease_UsesTheMeasuredRoundTripTime()
    {
        AimdRateControl control = Started(600_000);
        control.SetRtt(400_000);

        // response 2 x (400 + 100 ms) = 1.0 s: 833.3 x 8 / 1.0 = 6,667 bit/s per second.
        Assert.Equal(6_666.7, control.NearMaxIncreaseRateBitsPerSecond(), 1);
    }

    [Fact]
    public void TimeToReduceFurther_WaitsOneRoundTripUnlessThroughputFellBelowHalf()
    {
        AimdRateControl control = Started(1_000_000);
        control.SetRtt(100_000);
        control.Update(BandwidthUsage.Overusing, 800_000, 10 * Second, 0);

        // Right after a change: no further reduction at 90% of the estimate, 99 ms later.
        Assert.False(control.TimeToReduceFurther(10 * Second + 99_000, 800_000));

        // One RTT (clamped to 10-200 ms) later it is allowed.
        Assert.True(control.TimeToReduceFurther(10 * Second + 100_000, 800_000));

        // Below half the estimate (675 kbit/s now): allowed at once.
        Assert.True(control.TimeToReduceFurther(10 * Second + 1, 300_000));
    }

    [Fact]
    public void TimeToReduceFurther_ClampsTheRoundTripTimeToTenAndTwoHundredMilliseconds()
    {
        AimdRateControl control = Started(1_000_000);
        control.SetRtt(5_000);
        control.Update(BandwidthUsage.Overusing, 800_000, 10 * Second, 0);
        Assert.False(control.TimeToReduceFurther(10 * Second + 9_999, 800_000));
        Assert.True(control.TimeToReduceFurther(10 * Second + 10_000, 800_000));

        control.SetRtt(5_000_000);
        control.Update(BandwidthUsage.Overusing, 800_000, 20 * Second, 0);
        Assert.False(control.TimeToReduceFurther(20 * Second + 199_999, 800_000));
        Assert.True(control.TimeToReduceFurther(20 * Second + 200_000, 800_000));
    }

    [Fact]
    public void RateNeverFallsBelowTheConfiguredMinimum()
    {
        AimdRateControl control = Started(100_000);
        control.SetMinBitrate(90_000);
        long rate = control.Update(BandwidthUsage.Overusing, 10_000, 10 * Second, 0);
        Assert.Equal(90_000, rate);
    }

    [Fact]
    public void Underuse_HoldsTheRate()
    {
        AimdRateControl control = Started(1_000_000);
        control.Update(BandwidthUsage.Normal, null, 10 * Second, 0);
        long before = control.LatestEstimate;
        long rate = control.Update(BandwidthUsage.Underusing, null, 11 * Second, 0);
        Assert.Equal(before, rate);
    }

    [Fact]
    public void IncreaseState_ResetsTheLinkCapacityWhenThroughputExceedsItsUpperBound()
    {
        AimdRateControl control = Started(1_000_000);
        control.LinkCapacity.OnOveruseDetected(500_000);
        control.Update(BandwidthUsage.Normal, 800_000, 10 * Second, 0);
        Assert.False(control.LinkCapacity.HasEstimate);
    }
}

public sealed class DelayBasedEstimatorTests
{
    [Fact]
    public void Overuse_WithAStandingQueue_DecreasesDeeper()
    {
        long Decrease(long standingQueue)
        {
            var estimator = new DelayBasedEstimator();
            estimator.SetStartBitrate(1_000_000);
            for (int round = 0; round < 40; round++)
            {
                var packets = new AckedPacket[10];
                for (int i = 0; i < 10; i++)
                {
                    long send = round * 100_000L + i * 10_000L;
                    packets[i] = new AckedPacket { SendMicroseconds = send, ArrivalMicroseconds = 7_000_000 + send + round * 10_000L + i * 1_000L, Size = 1000 };
                }

                DelayBasedEstimator.Result result = estimator.Process(packets, 10_000_000 + (round + 1) * 100_000L, 800_000, null, standingQueue);
                if (result.DetectorState == BandwidthUsage.Overusing && result.Updated)
                {
                    return result.TargetBitrate;
                }
            }

            return 0;
        }

        Assert.Equal(800_000 * 85 / 100 - 5_000, Decrease(0));
        Assert.Equal(800_000 * 80 / 100 - 5_000, Decrease(75_000));
    }

    private static AckedPacket[] Steady(long firstSend, int count, long sendSpacing, long delay)
    {
        var packets = new AckedPacket[count];
        for (int i = 0; i < count; i++)
        {
            packets[i] = new AckedPacket { SendMicroseconds = firstSend + i * sendSpacing, ArrivalMicroseconds = 5_000_000 + firstSend + i * sendSpacing + delay, Size = 1000 };
        }

        return packets;
    }

    [Fact]
    public void OveruseWithNoAcknowledgedRate_HalvesTheEstimate()
    {
        // Before any throughput was measured, an overuse halves the estimate (design section 4.2); the spacing of halvings is
        // the AIMD gate tested in AimdRateControlTests. A rising delay is fed until the detector reports overuse.
        var estimator = new DelayBasedEstimator();
        estimator.SetStartBitrate(1_000_000);
        long time = 10_000_000;
        long halvedAt = 0;
        for (int round = 0; round < 40 && halvedAt == 0; round++)
        {
            var packets = new AckedPacket[10];
            for (int i = 0; i < 10; i++)
            {
                long send = round * 100_000L + i * 10_000L;
                packets[i] = new AckedPacket { SendMicroseconds = send, ArrivalMicroseconds = 7_000_000 + send + round * 10_000L + i * 1_000L, Size = 1000 };
            }

            time += 100_000;
            long before = estimator.RateControl.LatestEstimate;
            DelayBasedEstimator.Result result = estimator.Process(packets, time, null, null, 0);
            if (result.DetectorState == BandwidthUsage.Overusing && result.Updated)
            {
                halvedAt = time;
                Assert.Equal(before / 2, result.TargetBitrate);
            }
        }

        Assert.NotEqual(0, halvedAt);
    }

    [Fact]
    public void ProbeResult_SetsTheEstimate()
    {
        var estimator = new DelayBasedEstimator();
        estimator.SetStartBitrate(300_000);
        DelayBasedEstimator.Result result = estimator.Process(Steady(0, 10, 10_000, 20_000), 1_000_000, null, 900_000, 0);
        Assert.True(result.Probe);
        Assert.Equal(900_000, result.TargetBitrate);
        Assert.Equal(900_000, estimator.LastEstimate);
    }

    [Fact]
    public void SteadyFeedback_Increases()
    {
        var estimator = new DelayBasedEstimator();
        estimator.SetStartBitrate(300_000);
        long time = 1_000_000;
        long last = 0;
        for (int round = 0; round < 20; round++)
        {
            time += 100_000;
            DelayBasedEstimator.Result result = estimator.Process(Steady(round * 100_000L, 10, 10_000, 20_000), time, 600_000, null, 0);
            Assert.Equal(BandwidthUsage.Normal, result.DetectorState);
            last = result.TargetBitrate;
        }

        Assert.True(last > 300_000);
    }

    [Fact]
    public void TwoSecondsWithoutFeedback_ResetTheFilters()
    {
        var estimator = new DelayBasedEstimator();
        estimator.SetStartBitrate(300_000);
        estimator.Process(Steady(0, 10, 10_000, 20_000), 1_000_000, 600_000, null, 0);

        // Feedback 2.5 s later starts from empty history: its first packets cannot produce a delta yet.
        DelayBasedEstimator.Result result = estimator.Process(Steady(5_000_000, 2, 10_000, 20_000), 3_500_000, 600_000, null, 0);
        Assert.Equal(BandwidthUsage.Normal, result.DetectorState);
    }
}
