#nullable enable

using HPD.Media.Congestion;

namespace HPD.Media.Congestion.Tests;

/// <summary>The report rule, the limits and the RTT back-off of design section 4.3.</summary>
public sealed class LossBasedEstimatorTests
{
    private const long Second = 1_000_000;

    /// <summary>An estimator at 1 Mbit/s whose start phase (2 s from the first report) is over at <c>10 s</c>.</summary>
    private static LossBasedEstimator Settled()
    {
        var estimator = new LossBasedEstimator();
        estimator.SetMinMax(5_000, 0);
        estimator.SetSendBitrate(1_000_000, 0);
        estimator.UpdatePacketsLost(0, 0, Second);
        return estimator;
    }

    [Fact]
    public void UpToTwoPercent_RaisesToOnePointZeroEightTimesTheOneSecondMinimumPlusOneKilobit()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePacketsLost(5, 256, 10 * Second); // 5/256 = 1.95%
        Assert.Equal((long)(1_000_000 * 1.08 + 0.5) + 1000, estimator.CurrentTarget);
        Assert.Equal(1_081_000, estimator.CurrentTarget);
    }

    [Fact]
    public void UpToTwoPercent_GrowthIsBoundedBytheSlidingMinimumNotByATimer()
    {
        // Evaluated every 25 ms for one second, the target rises once, to 1.08 x the starting minimum, not 40 times (review B2).
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePacketsLost(0, 256, 10 * Second);
        for (int i = 1; i <= 38; i++)
        {
            estimator.UpdateEstimate(10 * Second + i * 25_000);
        }

        Assert.Equal(1_081_000, estimator.CurrentTarget);

        // Once the old minimum leaves the one-second window, the next step is 1.08 x the new minimum.
        estimator.UpdateEstimate(11 * Second + 100_000);
        estimator.UpdateEstimate(11 * Second + 125_000);
        Assert.Equal((long)(1_081_000 * 1.08 + 0.5) + 1000, estimator.CurrentTarget);
    }

    [Fact]
    public void BetweenTwoAndTenPercent_Holds()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePacketsLost(13, 256, 10 * Second); // 5.1%
        Assert.Equal(1_000_000, estimator.CurrentTarget);
        estimator.UpdatePacketsLost(25, 256, 12 * Second); // 9.8%
        Assert.Equal(1_000_000, estimator.CurrentTarget);
    }

    [Fact]
    public void OverTenPercent_DecreasesByHalfTheLoss()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePacketsLost(51, 256, 10 * Second); // 19.9%
        Assert.Equal((long)(1_000_000 * (512 - 51) / 512.0), estimator.CurrentTarget);
        Assert.Equal(900_390, estimator.CurrentTarget);
    }

    [Fact]
    public void OverTenPercent_DecreasesAtMostOncePerThreeHundredMillisecondsPlusRoundTripTime()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdateRtt(100_000);
        estimator.UpdatePacketsLost(51, 256, 10 * Second);
        long first = estimator.CurrentTarget;

        estimator.UpdatePacketsLost(51, 256, 10 * Second + 399_999);
        Assert.Equal(first, estimator.CurrentTarget);

        estimator.UpdatePacketsLost(51, 256, 10 * Second + 400_000);
        Assert.True(estimator.CurrentTarget < first);
    }

    [Fact]
    public void FewerThanTwentyPackets_AccumulateBeforeASampleCounts()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePacketsLost(1, 10, 10 * Second);
        Assert.Equal(0, estimator.FractionLoss);

        // 2 lost of 20 expected: (2 << 8) / 20 = 25, which is 9.8%: a hold.
        estimator.UpdatePacketsLost(1, 10, 10 * Second + 100_000);
        Assert.Equal(25, estimator.FractionLoss);
        Assert.Equal(1_000_000, estimator.CurrentTarget);
    }

    [Fact]
    public void AReportOlderThanSixSeconds_IsIgnored()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePacketsLost(0, 256, 10 * Second);
        long raised = estimator.CurrentTarget;

        // 6 s after the report (1.2 x the 5 s RTCP interval), the loss estimate holds.
        estimator.UpdateEstimate(16 * Second + 1);
        Assert.Equal(raised, estimator.CurrentTarget);
        estimator.UpdateEstimate(20 * Second);
        Assert.Equal(raised, estimator.CurrentTarget);
    }

    [Fact]
    public void StartPhase_WithNoLoss_FollowsTheLargerOfDelayEstimateAndRemoteLimit()
    {
        var estimator = new LossBasedEstimator();
        estimator.SetMinMax(5_000, 0);
        estimator.SetSendBitrate(1_000_000, 0);
        estimator.UpdatePacketsLost(0, 0, Second);
        estimator.UpdateDelayBasedEstimate(Second + 100_000, 2_000_000);
        estimator.UpdateEstimate(Second + 100_000);
        Assert.Equal(2_000_000, estimator.CurrentTarget);

        // The remote limit still caps the target (review A1): it raises, it never exceeds.
        estimator.UpdateReceiverEstimate(Second + 200_000, 1_500_000);
        Assert.Equal(1_500_000, estimator.TargetRate);
    }

    [Fact]
    public void StartPhase_EndsTwoSecondsAfterTheFirstReport()
    {
        var estimator = new LossBasedEstimator();
        estimator.SetMinMax(5_000, 0);
        estimator.SetSendBitrate(1_000_000, 0);
        estimator.UpdatePacketsLost(0, 0, Second);
        Assert.True(estimator.IsInStartPhase(3 * Second - 1));
        Assert.False(estimator.IsInStartPhase(3 * Second));
    }

    [Fact]
    public void RttBackoff_ReducesByTwentyPercentPerSecondDownToTheFloor()
    {
        LossBasedEstimator estimator = Settled();
        estimator.OnSentPacket(10 * Second);
        estimator.UpdatePropagationRtt(10 * Second, 4 * Second);
        Assert.True(estimator.IsRttAboveLimit);

        estimator.UpdateEstimate(10 * Second);
        Assert.Equal(800_000, estimator.CurrentTarget);
        estimator.UpdateEstimate(10 * Second + 999_999);
        Assert.Equal(800_000, estimator.CurrentTarget);
        estimator.UpdateEstimate(11 * Second);
        Assert.Equal(640_000, estimator.CurrentTarget);

        for (int i = 2; i < 80; i++)
        {
            estimator.UpdateEstimate((10 + i) * Second);
        }

        Assert.Equal(5_000, estimator.CurrentTarget);
    }

    [Fact]
    public void RttBackoff_AtThreeSecondsDoesNotTrigger()
    {
        LossBasedEstimator estimator = Settled();
        estimator.OnSentPacket(10 * Second);
        estimator.UpdatePropagationRtt(10 * Second, 3 * Second);
        Assert.False(estimator.IsRttAboveLimit);
    }

    [Fact]
    public void RttBackoff_CountsTimeSinceTheLastRoundTripSample()
    {
        // Packets are sent 2 s after the RTT sample with a 1.5 s round trip: the corrected RTT is 3.5 s.
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePropagationRtt(10 * Second, 1_500_000);
        estimator.OnSentPacket(12 * Second);
        Assert.True(estimator.IsRttAboveLimit);
    }

    [Fact]
    public void Target_IsClampedToTheConfiguredLimits()
    {
        var estimator = new LossBasedEstimator();
        estimator.SetMinMax(200_000, 500_000);
        estimator.SetSendBitrate(1_000_000, 0);
        Assert.Equal(500_000, estimator.CurrentTarget);
        estimator.SetSendBitrate(1_000, 0);
        Assert.Equal(200_000, estimator.CurrentTarget);
    }

    [Fact]
    public void RemoteLimit_CapsTheTargetAndZeroRemovesIt()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdateReceiverEstimate(10 * Second, 300_000);
        Assert.Equal(300_000, estimator.TargetRate);
        estimator.UpdateReceiverEstimate(10 * Second, 0);
        Assert.Equal(1_000_000, estimator.TargetRate);
    }

    [Fact]
    public void RemoteLimit_NeverTakesTheTargetBelowTheMinimum()
    {
        LossBasedEstimator estimator = Settled();
        estimator.SetMinMax(50_000, 0);
        estimator.UpdateReceiverEstimate(10 * Second, 10_000);
        Assert.Equal(50_000, estimator.TargetRate);
    }

    [Fact]
    public void DelayBasedLimit_BoundsTheLossBasedGrowth()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdateDelayBasedEstimate(10 * Second, 1_020_000);
        estimator.UpdatePacketsLost(0, 256, 10 * Second);
        Assert.Equal(1_020_000, estimator.CurrentTarget);
    }

    [Fact]
    public void StableTarget_IsTheLowestTargetOfTheLastSecond()
    {
        LossBasedEstimator estimator = Settled();
        estimator.UpdatePacketsLost(0, 256, 10 * Second);
        Assert.Equal(1_000_000, estimator.StableTarget);
    }
}

public sealed class ProbeControllerTests
{
    private const long Second = 1_000_000;

    private static ProbeController Started(long start = 300_000, long max = 0)
    {
        var controller = new ProbeController();
        controller.Reset(0);
        controller.SetBitrates(start, max);
        return controller;
    }

    private static ProbeClusterConfig[] Buffer() => new ProbeClusterConfig[ProbeController.MaxPending];

    [Fact]
    public void FirstTimeTheMaximumAllocationExceedsTheStartRate_ProbesAtThreeAndSixTimesIt()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        int count = controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output);
        Assert.Equal(2, count);
        Assert.Equal(900_000, output[0].TargetBitrate);
        Assert.Equal(1_800_000, output[1].TargetBitrate);
        Assert.Equal(1, output[0].Id);
        Assert.Equal(2, output[1].Id);
        Assert.True(controller.WaitingForResult);
    }

    [Fact]
    public void WhileNothingCanCarryAProbe_NoneIsAskedFor_AndTheFirstOnesWait()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        Assert.Equal(0, controller.SetCanProbe(false, 0, output));
        Assert.Equal(0, controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output));
        Assert.Equal(0, controller.ClustersIssued);

        // The first media, however late, starts them, once.
        Assert.Equal(2, controller.SetCanProbe(true, 9 * Second, output));
        Assert.Equal(900_000, output[0].TargetBitrate);
        Assert.Equal(1_800_000, output[1].TargetBitrate);
        Assert.True(controller.WaitingForResult);
        Assert.Equal(0, controller.SetCanProbe(true, 9 * Second, output));

        controller.Process(11 * Second, true, output);
        controller.SetCanProbe(false, 11 * Second, output);
        Assert.Equal(0, controller.OnMaxTotalAllocatedBitrate(9_000_000, 11 * Second, output));
        Assert.Equal(0, controller.SetCanProbe(true, 12 * Second, output));
    }

    [Fact]
    public void StartProbesWithoutAResult_AreAskedForAgainEverySecond_ForFiveSeconds()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        Assert.Equal(2, controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output));
        List<(long At, long Rate)> asked = Asked(controller, Second, 12 * Second);

        List<(long At, long Rate)> start = [.. asked.TakeWhile(probe => probe.Rate == 900_000)];
        Assert.InRange(start.Count, 3, 4);
        Assert.All(start.Zip(start.Skip(1)), pair => Assert.InRange(pair.Second.At - pair.First.At, Second, Second + 50_000));
        Assert.True(start[^1].At < 6 * Second);

        // Then only the periodic probe, at twice the estimate, five seconds after the last of them.
        (long at, long rate) = Assert.Single(asked.Skip(start.Count));
        Assert.Equal(600_000, rate);
        Assert.InRange(at - start[^1].At, 5 * Second, 5 * Second + 50_000);
    }

    // Calls Process every 25 ms and notes each probe asked for.
    private static List<(long At, long Rate)> Asked(ProbeController controller, long from, long to)
    {
        ProbeClusterConfig[] output = Buffer();
        var asked = new List<(long At, long Rate)>();
        for (long now = from; now < to; now += 25_000)
        {
            if (controller.Process(now, true, output) > 0)
            {
                asked.Add((now, output[0].TargetBitrate));
            }
        }

        return asked;
    }

    [Fact]
    public void StartProbesWithoutAnyFeedback_AreNotAskedForAgain()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output);
        for (long now = Second; now < 20 * Second; now += 25_000)
        {
            Assert.Equal(0, controller.Process(now, false, output));
        }
    }

    [Fact]
    public void StartProbesWithAResult_AreNotAskedForAgain_HoweverLowItIs()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output);
        controller.OnProbeResult();
        Assert.Equal(0, controller.SetEstimatedBitrate(310_000, BandwidthLimitedCause.DelayBased, Second + 200_000, output));

        // Nothing until the periodic probe, five seconds after the start probes, at twice the estimate and not three times.
        List<(long At, long Rate)> asked = Asked(controller, Second, 20 * Second);
        Assert.Equal(6 * Second, asked[0].At);
        Assert.All(asked, probe => Assert.Equal(620_000, probe.Rate));
    }

    [Fact]
    public void Cluster_HasAtLeastFivePackets_FifteenMilliseconds_AndTwoMillisecondsBetweenPackets()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output);
        Assert.Equal(5, output[0].MinPacketCount);
        Assert.Equal(TimeSpan.FromMilliseconds(15), output[0].TargetDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(2), output[0].MinPacketDelta);
        Assert.Equal(900_000 * 15 / 1000 / 8, output[0].MinBytes);
        Assert.Equal(TimeSpan.FromMilliseconds(10), ProbeClusterConfig.MaxStartLateness);
    }

    [Fact]
    public void AudioOnly_NeverProbes()
    {
        ProbeController controller = Started();
        Assert.Equal(0, controller.OnMaxTotalAllocatedBitrate(32_000, Second, Buffer()));
        Assert.False(controller.WaitingForResult);
    }

    [Fact]
    public void Probes_AreCappedAtTwiceTheMaximumAllocationOrFiveMegabits()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();

        // Maximum allocation 1 Mbit/s: the cap is 2 Mbit/s, so the 6x = 1.8 Mbit/s cluster stays and nothing exceeds 2.
        Assert.Equal(2, controller.OnMaxTotalAllocatedBitrate(1_000_000, Second, output));
        Assert.Equal(1_800_000, output[1].TargetBitrate);

        ProbeController large = Started(start: 1_500_000);
        Assert.Equal(2, large.OnMaxTotalAllocatedBitrate(20_000_000, Second, output));
        Assert.Equal(4_500_000, output[0].TargetBitrate);
        Assert.Equal(5_000_000, output[1].TargetBitrate);
    }

    [Fact]
    public void FurtherProbe_FollowsAResultAboveZeroPointSevenOfTheLastProbe_AtTwiceTheMeasuredRate()
    {
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output);

        // The last cluster was 1.8 Mbit/s: 0.7 x = 1.26 Mbit/s. A measured 1.25 Mbit/s does not continue.
        Assert.Equal(0, controller.SetEstimatedBitrate(1_250_000, BandwidthLimitedCause.DelayBased, Second + 200_000, output));
        Assert.True(controller.WaitingForResult);

        // 1.5 Mbit/s does: a cluster at 3 Mbit/s.
        Assert.Equal(1, controller.SetEstimatedBitrate(1_500_000, BandwidthLimitedCause.DelayBased, Second + 300_000, output));
        Assert.Equal(3_000_000, output[0].TargetBitrate);
    }

    [Fact]
    public void ResultsTimeOutAfterOneSecond()
    {
        ProbeController controller = Started();
        controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, Buffer());
        controller.OnProbeResult();
        controller.Process(2 * Second, true, Buffer());
        Assert.True(controller.WaitingForResult);
        controller.Process(2 * Second + 1, true, Buffer());
        Assert.False(controller.WaitingForResult);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void NoProbe_WhileTheEstimateIsLimitedByDelayIncreaseLossOrRttBackoff(int limitedCause)
    {
        var cause = (BandwidthLimitedCause)limitedCause;
        // Review B5, probe_controller.cc:567-585.
        ProbeController controller = Started();
        ProbeClusterConfig[] output = Buffer();
        controller.SetEstimatedBitrate(300_000, cause, Second, output);
        Assert.Equal(0, controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output));
        Assert.False(controller.WaitingForResult);
    }

    private static ProbeController Complete(long estimate, ProbeClusterConfig[] output)
    {
        ProbeController controller = Started();
        controller.OnMaxTotalAllocatedBitrate(4_000_000, Second, output);
        controller.OnProbeResult();
        controller.SetEstimatedBitrate(estimate, BandwidthLimitedCause.DelayBased, Second, output);
        controller.Process(3 * Second, true, output);
        Assert.False(controller.WaitingForResult);
        return controller;
    }

    [Fact]
    public void AllocationProbe_FiresWhenTheMaximumRises_ClampedToTwiceTheCurrentEstimate()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(1_000_000, output);

        // The maximum rises from 4 to 8 Mbit/s: 1x = 8 Mbit/s, clamped to 2 x 1 Mbit/s; clamped, so one cluster and probing continues.
        Assert.Equal(1, controller.OnMaxTotalAllocatedBitrate(8_000_000, 4 * Second, output));
        Assert.Equal(2_000_000, output[0].TargetBitrate);
        Assert.True(controller.WaitingForResult);
    }

    [Fact]
    public void AllocationProbe_UnclampedUsesOneAndTwoTimesTheNewMaximum()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Started(max: 50_000_000);
        controller.OnMaxTotalAllocatedBitrate(500_000, Second, output);
        controller.SetEstimatedBitrate(2_000_000, BandwidthLimitedCause.DelayBased, Second, output);
        controller.Process(3 * Second, true, output);

        // The estimate 2 Mbit/s is above the old maximum 0.5 Mbit/s: it must be below the new one, 2.5 Mbit/s, to probe.
        Assert.Equal(2, controller.OnMaxTotalAllocatedBitrate(2_500_000, 4 * Second, output));
        Assert.Equal(2_500_000, output[0].TargetBitrate);
        Assert.Equal(4_000_000, output[1].TargetBitrate);
    }

    [Fact]
    public void AllocationProbe_NotWhenTheEstimateAlreadyExceedsTheNewMaximum()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(3_000_000, output);
        Assert.Equal(0, controller.OnMaxTotalAllocatedBitrate(3_000_000, 4 * Second, output));
        Assert.Equal(0, controller.OnMaxTotalAllocatedBitrate(2_000_000, 4 * Second, output));
    }

    [Fact]
    public void RecoveryProbe_FollowsALargeFall_WhetherOrNotTheSenderIsApplicationLimited()
    {
        // The estimate falls from 2 Mbit/s to 600 kbit/s (below 0.66 x), then the detector recovers: a probe at 0.85 x 2 Mbit/s.
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(2_000_000, output);
        controller.SetEstimatedBitrate(600_000, BandwidthLimitedCause.DelayBased, 10 * Second, output);
        Assert.Equal(1, controller.RequestProbe(11 * Second, output));
        Assert.Equal(1_700_000, output[0].TargetBitrate);
    }

    [Fact]
    public void RecoveryProbe_NeedsTheDropWithinFiveSecondsAndFiveSecondsSinceTheLastOne()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(2_000_000, output);
        controller.SetEstimatedBitrate(600_000, BandwidthLimitedCause.DelayBased, 10 * Second, output);

        // The drop was 6 s ago.
        Assert.Equal(0, controller.RequestProbe(16 * Second, output));
        Assert.Equal(1, controller.RequestProbe(14 * Second, output));

        // A second recovery probe within 5 s of the first is refused.
        controller.Process(16 * Second, true, output);
        Assert.Equal(0, controller.RequestProbe(15 * Second, output));
    }

    [Fact]
    public void RecoveryProbe_RequiresAFallBelowZeroPointSixSix()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(2_000_000, output);

        // 1.4 Mbit/s is 0.7 x: not a large drop, and 0.85 x 2 Mbit/s = 1.7 Mbit/s x 0.95 is above the estimate, but no drop was recorded.
        controller.SetEstimatedBitrate(1_400_000, BandwidthLimitedCause.DelayBased, 10 * Second, output);
        Assert.Equal(0, controller.RequestProbe(11 * Second, output));
    }

    [Fact]
    public void PeriodicProbe_WaitsForTheFirstFeedback_AndComesFiveSecondsAfterTheLastProbe_AtTwiceTheEstimate()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(1_000_000, output);
        Assert.Equal(0, controller.Process(6 * Second - 1, true, output));
        Assert.Equal(0, controller.Process(6 * Second, false, output));
        Assert.Equal(1, controller.Process(6 * Second, true, output));
        Assert.Equal(2_000_000, output[0].TargetBitrate);
    }

    [Fact]
    public void PeriodicProbe_OnlyWhileTheEstimateIsBelowTheMaximumAllocation()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(4_000_000, output);
        Assert.Equal(0, controller.Process(20 * Second, true, output));

        controller.SetEstimatedBitrate(3_999_999, BandwidthLimitedCause.DelayBased, 20 * Second, output);
        Assert.Equal(1, controller.Process(20 * Second, true, output));
    }

    // Asks for the periodic probe at exactly this time, not before, and lets its result time out.
    private static void PeriodicAt(ProbeController controller, long at)
    {
        ProbeClusterConfig[] output = Buffer();
        Assert.Equal(0, controller.Process(at - 1, true, output));
        Assert.Equal(1, controller.Process(at, true, output));
        Assert.Equal(0, controller.Process(at + Second + 1, true, output));
    }

    // Probes at 6 s and 11 s; the second found the estimate where the first left it, so the next waits ten seconds.
    private static ProbeController BackedOff(ProbeClusterConfig[] output)
    {
        ProbeController controller = Complete(1_000_000, output);
        PeriodicAt(controller, 6 * Second);
        PeriodicAt(controller, 11 * Second);
        return controller;
    }

    [Fact]
    public void PeriodicProbe_WaitsTenSecondsAfterOneThatRaisedNothing_AndNoLonger()
    {
        ProbeController controller = BackedOff(Buffer());
        PeriodicAt(controller, 21 * Second);
        PeriodicAt(controller, 31 * Second);
    }

    [Fact]
    public void PeriodicProbe_IsFiveSecondsAgain_AfterOneThatRaisedTheEstimate()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = BackedOff(output);
        controller.SetEstimatedBitrate(1_500_000, BandwidthLimitedCause.DelayBased, 15 * Second, output);
        PeriodicAt(controller, 21 * Second);
        PeriodicAt(controller, 26 * Second);
    }

    [Fact]
    public void PeriodicProbe_IsFiveSecondsAgain_AfterALargeFall()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = BackedOff(output);

        // 0.66 x the million at the last probe is 660,000.
        controller.SetEstimatedBitrate(660_000, BandwidthLimitedCause.DelayBased, 13 * Second, output);
        Assert.Equal(0, controller.Process(16 * Second, true, output));
        controller.SetEstimatedBitrate(659_999, BandwidthLimitedCause.DelayBased, 16 * Second, output);
        PeriodicAt(controller, 16 * Second);
    }

    [Fact]
    public void PeriodicProbe_IsFiveSecondsAgain_AfterAReset()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = BackedOff(output);
        controller.Reset(20 * Second);
        controller.SetBitrates(300_000, 0);
        controller.OnMaxTotalAllocatedBitrate(4_000_000, 20 * Second, output);
        controller.OnProbeResult();
        controller.SetEstimatedBitrate(1_000_000, BandwidthLimitedCause.DelayBased, 20 * Second, output);
        controller.Process(22 * Second, true, output);

        // The first after the reset is not judged by what was probed before it.
        PeriodicAt(controller, 25 * Second);
        PeriodicAt(controller, 30 * Second);
    }

    [Fact]
    public void PeriodicProbe_WaitsFiveSecondsAfterTheDelayLimitedState()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(1_000_000, output);
        controller.SetEstimatedBitrate(1_000_000, BandwidthLimitedCause.DelayIncreased, 4 * Second, output);
        controller.SetEstimatedBitrate(1_000_000, BandwidthLimitedCause.DelayBased, 4 * Second + 500_000, output);
        PeriodicAt(controller, 9 * Second);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void PeriodicProbe_IsNotSentInABlockedState(int limitedCause)
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Complete(1_000_000, output);
        controller.SetEstimatedBitrate(1_000_000, (BandwidthLimitedCause)limitedCause, 4 * Second, output);
        Assert.Equal(0, controller.Process(20 * Second, true, output));

        controller.SetEstimatedBitrate(1_000_000, BandwidthLimitedCause.DelayBased, 20 * Second, output);
        Assert.Equal(1, controller.Process(20 * Second, true, output));
    }

    [Fact]
    public void AtMostFiveClustersAreEverPending()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Started(max: 100_000_000);
        long issued = 0;
        issued += controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output);
        issued += controller.SetEstimatedBitrate(1_800_000, BandwidthLimitedCause.DelayBased, Second + 1, output);
        issued += controller.SetEstimatedBitrate(3_700_000, BandwidthLimitedCause.DelayBased, Second + 2, output);
        issued += controller.SetEstimatedBitrate(7_400_000, BandwidthLimitedCause.DelayBased, Second + 3, output);
        issued += controller.SetEstimatedBitrate(14_800_000, BandwidthLimitedCause.DelayBased, Second + 4, output);
        Assert.True(issued <= ProbeController.MaxPending);
        Assert.Equal(issued, controller.ClustersIssued);
    }

    [Fact]
    public void TryGetCluster_ReturnsTheMinimumsOfAnIssuedCluster()
    {
        ProbeClusterConfig[] output = Buffer();
        ProbeController controller = Started();
        controller.OnMaxTotalAllocatedBitrate(8_000_000, Second, output);
        Assert.True(controller.TryGetCluster(output[1].Id, out int packets, out int bytes));
        Assert.Equal(5, packets);
        Assert.Equal(output[1].MinBytes, bytes);
        Assert.False(controller.TryGetCluster(99, out _, out _));
        Assert.False(controller.TryGetCluster(0, out _, out _));
    }
}

public sealed class ProbeBitrateEstimatorTests
{
    private static void Feed(ProbeBitrateEstimator estimator, int count, long sendSpacing, long arrivalSpacing, int size, int minProbes = 5, int minBytes = 4000)
    {
        for (int i = 0; i < count; i++)
        {
            estimator.Handle(new AckedPacket { SendMicroseconds = 1_000_000 + i * sendSpacing, ArrivalMicroseconds = 9_000_000 + i * arrivalSpacing, Size = size, ProbeClusterId = 1 }, minProbes, minBytes);
        }
    }

    [Fact]
    public void UnsaturatedLink_ReportsTheSlowerOfSendAndReceiveRate()
    {
        // Five 1,200 B packets sent and received 10 ms apart: 4 x 1200 B over 40 ms = 960 kbit/s both ways.
        var estimator = new ProbeBitrateEstimator();
        Feed(estimator, 5, 10_000, 10_000, 1200);
        Assert.Equal(960_000, estimator.FetchAndResetLastEstimatedBitrate());
        Assert.Null(estimator.FetchAndResetLastEstimatedBitrate());
    }

    [Fact]
    public void SaturatedLink_ReportsNinetyFivePercentOfTheReceiveRate()
    {
        // Sent 10 ms apart (960 kbit/s), received 12.5 ms apart: receive 4800 B over 50 ms = 768 kbit/s, ratio 0.8 < 0.9.
        var estimator = new ProbeBitrateEstimator();
        Feed(estimator, 5, 10_000, 12_500, 1200);
        Assert.Equal(729_600, estimator.FetchAndResetLastEstimatedBitrate());
    }

    [Fact]
    public void ReceiveRateAboveTwiceTheSendRate_IsInvalid()
    {
        // Received 3.5 ms apart: 4800 B over 14 ms = 2.74 Mbit/s, a ratio of 2.86 > 2.
        var estimator = new ProbeBitrateEstimator();
        Feed(estimator, 5, 10_000, 3_500, 1200);
        Assert.Null(estimator.FetchAndResetLastEstimatedBitrate());
    }

    [Fact]
    public void RatioOfExactlyTwo_IsValid()
    {
        var estimator = new ProbeBitrateEstimator();
        Feed(estimator, 5, 10_000, 5_000, 1200);
        Assert.Equal(960_000, estimator.FetchAndResetLastEstimatedBitrate());
    }

    [Fact]
    public void LessThanEightyPercentOfTheClustersPackets_GivesNoResult()
    {
        // 80% of 5 packets is 4: three received give nothing; the fourth does.
        var estimator = new ProbeBitrateEstimator();
        Feed(estimator, 3, 10_000, 10_000, 1200);
        Assert.Null(estimator.FetchAndResetLastEstimatedBitrate());
        estimator.Handle(new AckedPacket { SendMicroseconds = 1_030_000, ArrivalMicroseconds = 9_030_000, Size = 1200, ProbeClusterId = 1 }, 5, 4000);
        Assert.NotNull(estimator.FetchAndResetLastEstimatedBitrate());
    }

    [Fact]
    public void LessThanEightyPercentOfTheClustersBytes_GivesNoResult()
    {
        var estimator = new ProbeBitrateEstimator();
        Feed(estimator, 5, 10_000, 10_000, 1200, minProbes: 5, minBytes: 8000);
        Assert.Null(estimator.FetchAndResetLastEstimatedBitrate());
    }

    [Fact]
    public void IntervalsOverOneSecond_AreInvalid()
    {
        var estimator = new ProbeBitrateEstimator();
        Feed(estimator, 5, 400_000, 400_000, 1200);
        Assert.Null(estimator.FetchAndResetLastEstimatedBitrate());
    }

    [Fact]
    public void ClustersAreKeptApartByIdAndForgottenAfterOneSecond()
    {
        var estimator = new ProbeBitrateEstimator();
        for (int i = 0; i < 3; i++)
        {
            estimator.Handle(new AckedPacket { SendMicroseconds = i * 10_000, ArrivalMicroseconds = 9_000_000 + i * 10_000, Size = 1200, ProbeClusterId = 1 }, 5, 4000);
        }

        // Cluster 2 arrives 2 s later: cluster 1's partial state was erased, so its late fifth packet gives no result.
        Assert.Null(estimator.FetchAndResetLastEstimatedBitrate());
        estimator.Handle(new AckedPacket { SendMicroseconds = 5_000_000, ArrivalMicroseconds = 11_000_000, Size = 1200, ProbeClusterId = 2 }, 5, 4000);
        estimator.Handle(new AckedPacket { SendMicroseconds = 40_000, ArrivalMicroseconds = 11_010_000, Size = 1200, ProbeClusterId = 1 }, 5, 4000);
        Assert.Null(estimator.FetchAndResetLastEstimatedBitrate());
    }
}

public sealed class AlrDetectorTests
{
    [Fact]
    public void RegionStartsAboveEightyPercentOfTheBudgetUnused_AndEndsBelowFifty()
    {
        // The budget refills at 0.65 x 1 Mbit/s = 650 kbit/s over a 500 ms window: at most 500 x 650 / 8 = 40,625 bytes.
        var detector = new AlrDetector();
        detector.SetEstimatedBitrate(1_000_000);
        Assert.Equal(0, detector.OnBytesSent(0, 0));

        // Idle for 500 ms, then a 100 B packet: 40,625 - 100 bytes of budget, a ratio of 0.9975 > 0.8: the region starts.
        Assert.Equal(1, detector.OnBytesSent(100, 500_000));
        Assert.True(detector.InAlr);

        // 30,000 B 1 ms later leave 10,606 bytes: a ratio of 0.26 < 0.5: the region ends.
        Assert.Equal(-1, detector.OnBytesSent(30_000, 501_000));
        Assert.False(detector.InAlr);
    }

    [Fact]
    public void BetweenFiftyAndEightyPercent_NothingChanges()
    {
        var detector = new AlrDetector();
        detector.SetEstimatedBitrate(1_000_000);
        detector.OnBytesSent(0, 0);
        detector.OnBytesSent(100, 500_000);

        // 15,000 B leaves 25,525 + 81: a ratio of 0.63: still in the region.
        Assert.Equal(0, detector.OnBytesSent(15_000, 501_000));
        Assert.True(detector.InAlr);
    }

    [Fact]
    public void SendingAtTheBudgetRate_NeverStartsTheRegion()
    {
        var detector = new AlrDetector();
        detector.SetEstimatedBitrate(1_000_000);
        long time = 0;
        detector.OnBytesSent(0, 0);
        for (int i = 0; i < 1000; i++)
        {
            time += 10_000;

            // 1,000 B per 10 ms = 800 kbit/s, above the 650 kbit/s budget.
            detector.OnBytesSent(1000, time);
        }

        Assert.False(detector.InAlr);
    }
}

public sealed class AcknowledgedBitrateEstimatorTests
{
    [Fact]
    public void FirstWindow_IsFiveHundredMilliseconds()
    {
        // 1,200 B every 10 ms is 960 kbit/s. The first sample closes at the packet at 500 ms, holding the 50 packets before it.
        var estimator = new AcknowledgedBitrateEstimator();
        var packets = new AckedPacket[60];
        for (int i = 0; i < packets.Length; i++)
        {
            packets[i] = new AckedPacket { ArrivalMicroseconds = 1_000_000 + i * 10_000L, Size = 1200 };
        }

        estimator.Process(packets.AsSpan(0, 50));
        Assert.Null(estimator.Bitrate);
        estimator.Process(packets.AsSpan(50, 1));
        Assert.Equal(960_000, estimator.Bitrate);
    }

    [Fact]
    public void LaterWindows_AreOneHundredFiftyMillisecondsAndConverge()
    {
        var estimator = new AcknowledgedBitrateEstimator();
        var packets = new AckedPacket[300];
        for (int i = 0; i < packets.Length; i++)
        {
            packets[i] = new AckedPacket { ArrivalMicroseconds = 1_000_000 + i * 10_000L, Size = 1200 };
        }

        estimator.Process(packets);
        Assert.InRange(estimator.Bitrate!.Value, 950_000, 970_000);
    }

    [Fact]
    public void PeekRate_IsTheRateOfTheWindowInProgress()
    {
        var estimator = new AcknowledgedBitrateEstimator();
        Assert.Null(estimator.PeekRate);
        var packets = new AckedPacket[11];
        for (int i = 0; i < packets.Length; i++)
        {
            packets[i] = new AckedPacket { ArrivalMicroseconds = 1_000_000 + i * 10_000L, Size = 1200 };
        }

        estimator.Process(packets);

        // 100 ms of the window have passed and 11 packets of 1,200 B were counted: 13,200 B x 8 / 0.1 s.
        Assert.Equal(1_056_000, estimator.PeekRate);
    }

    [Fact]
    public void AfterTheRegionEnds_TheFirstPacketSentLaterWidensTheUncertaintyOnce()
    {
        // bitrate_estimator.cc: ExpectFastRateChange adds 200 to the variance for the first packet sent after the region ended.
        var estimator = new AcknowledgedBitrateEstimator();
        estimator.Process([new AckedPacket { ArrivalMicroseconds = 1_000_000, SendMicroseconds = 0, Size = 300 }]);
        float before = estimator.Variance;
        estimator.SetAlrEnded(500_000);

        // Sent before the region ended: no change.
        estimator.Process([new AckedPacket { ArrivalMicroseconds = 1_010_000, SendMicroseconds = 400_000, Size = 300 }]);
        Assert.Equal(before, estimator.Variance);

        // Sent after: plus 200, once.
        estimator.Process([new AckedPacket { ArrivalMicroseconds = 1_020_000, SendMicroseconds = 600_000, Size = 300 }]);
        Assert.Equal(before + 200, estimator.Variance);
        estimator.Process([new AckedPacket { ArrivalMicroseconds = 1_030_000, SendMicroseconds = 700_000, Size = 300 }]);
        Assert.Equal(before + 200, estimator.Variance);
    }
}
