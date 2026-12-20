#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Media.Congestion.Tests;

/// <summary>
/// The network-simulator scenarios of design section 12.2 that apply to the controller, the allocator and the breaker with synthetic
/// feedback. Each runs in fake time with a fixed seed and asserts the bar of the design; the measured numbers are written to the test
/// output. The scenarios that need real transports (NACK and RTX recovery, burst loss, the LAN case, audio byte-identity) are the
/// transport package's.
/// </summary>
public sealed class SimulationScenarioTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Rtt50 = TimeSpan.FromMilliseconds(25);

    private static TimeSpan FirstAtLeast(CongestionSimulation sim, long rate, TimeSpan from) =>
        sim.Samples.First(sample => sample.At >= from && sample.Target >= rate).At - from;

    private static TimeSpan? FirstAtMost(CongestionSimulation sim, long rate, TimeSpan from) =>
        sim.Samples.Where(sample => sample.At >= from && sample.Target <= rate).Select(sample => (TimeSpan?)(sample.At - from)).FirstOrDefault();

    private static (TimeSpan Mean, TimeSpan P95, TimeSpan Max) QueueStats(CongestionSimulation sim, TimeSpan from, TimeSpan to)
    {
        double[] delays = [.. sim.Samples.Where(sample => sample.At >= from && sample.At < to).Select(sample => sample.QueueDelay.TotalMilliseconds).Order()];
        return (TimeSpan.FromMilliseconds(delays.Average()), TimeSpan.FromMilliseconds(delays[(int)(delays.Length * 0.95)]), TimeSpan.FromMilliseconds(delays[^1]));
    }

    [Fact]
    public void RampUp_2500kbit_50msRtt_Reaches2000kbitWithin5s_WithASteadyQueueBelow100ms()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150) });
        sim.RunUntil(TimeSpan.FromSeconds(40));
        TimeSpan reached = FirstAtLeast(sim, 2_000_000, TimeSpan.Zero);
        var queue = QueueStats(sim, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(40));
        output.WriteLine($"reached 2.0 Mbit/s after {reached.TotalSeconds:F2} s (bar: 5 s); steady queue mean {queue.Mean.TotalMilliseconds:F1} ms, p95 {queue.P95.TotalMilliseconds:F1} ms, max {queue.Max.TotalMilliseconds:F1} ms (bar: below 100 ms); drops {sim.QueueDrops}");
        Assert.True(reached <= TimeSpan.FromSeconds(5), $"{reached}");
        Assert.True(queue.P95 < TimeSpan.FromMilliseconds(100), $"p95 {queue.P95}");
    }

    [Fact]
    public void Drop_2500To500kbit_FallsBelow600kbitWithin1500ms_AndTheQueueDrainsBelow100msWithin3s()
    {
        TimeSpan drop = TimeSpan.FromSeconds(20);
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            QueueLimit = TimeSpan.FromMilliseconds(150),
            CapacitySteps = [new CapacityStep(drop, 500_000)],
        });
        sim.RunUntil(TimeSpan.FromSeconds(40));
        TimeSpan? below = FirstAtMost(sim, 600_000, drop);
        var queue = QueueStats(sim, drop + TimeSpan.FromSeconds(3), drop + TimeSpan.FromSeconds(15));
        long before = sim.Samples.Last(sample => sample.At < drop).Target;
        output.WriteLine($"target before the drop {before / 1000} kbit/s; at or below 600 kbit/s after {below?.TotalMilliseconds:F0} ms (bar: 1500 ms); queue from 3 s to 15 s: mean {queue.Mean.TotalMilliseconds:F1} ms, max {queue.Max.TotalMilliseconds:F1} ms (bar: below 100 ms)");
        Assert.NotNull(below);
        Assert.True(below <= TimeSpan.FromMilliseconds(1500), $"{below}");
        Assert.True(queue.Max < TimeSpan.FromMilliseconds(100), $"max {queue.Max}");
    }

    private static CongestionSimulation RecoveryRun(TimeSpan step)
    {
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            CapacityBitsPerSecond = 500_000,
            QueueLimit = TimeSpan.FromMilliseconds(750),
            CapacitySteps = [new CapacityStep(step, 2_500_000)],
        });
        sim.RunUntil(step + TimeSpan.FromSeconds(60));
        return sim;
    }

    [Fact]
    public void Recovery_500To2500kbit_Reaches1000kbitWithin15s_And2000kbitWithin25s()
    {
        // Amended bar (design section 16.1): GCC with the v1 loss rules grows by 8% per second (the 1.08 x sliding-minimum rule),
        // so from about 420 kbit/s 1.0 Mbit/s takes about 13 s and 2.0 Mbit/s about 22 s.
        TimeSpan step = TimeSpan.FromSeconds(30);
        using CongestionSimulation sim = RecoveryRun(step);
        long before = sim.Samples.Last(sample => sample.At < step).Target;
        TimeSpan oneMbit = FirstAtLeast(sim, 1_000_000, step);
        TimeSpan twoMbit = FirstAtLeast(sim, 2_000_000, step);
        output.WriteLine($"target before the step {before / 1000} kbit/s; 1.0 Mbit/s after {oneMbit.TotalSeconds:F2} s (bar 15 s); 2.0 Mbit/s after {twoMbit.TotalSeconds:F2} s (bar 25 s)");
        Assert.True(oneMbit <= TimeSpan.FromSeconds(15), $"{oneMbit}");
        Assert.True(twoMbit <= TimeSpan.FromSeconds(25), $"{twoMbit}");
    }

    [Fact]
    public void RandomLoss2Percent_DoesNotDecreaseTheTarget()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150), RandomLoss = 0.02, Seed = 3 });
        sim.RunUntil(TimeSpan.FromSeconds(60));
        SimulationSample[] steady = [.. sim.Samples.Where(sample => sample.At >= TimeSpan.FromSeconds(10))];
        long min = steady.Min(sample => sample.Target);
        long max = steady.Max(sample => sample.Target);
        double worstLoss = steady.Max(sample => sample.LossFraction);
        output.WriteLine($"2% random loss: target from 10 s to 60 s ranges {min / 1000}-{max / 1000} kbit/s; the loss estimate's worst fraction {worstLoss:P1} (the decrease rule starts above 10%); path losses {sim.PathLosses} of {sim.MediaPacketsSent} media packets");

        // The decrease rule works above 10% loss, so a loss-caused decrease would need that fraction; and the target holds the ramp level.
        Assert.True(worstLoss <= 0.10, $"worst loss {worstLoss}");
        Assert.True(min >= 1_500_000, $"min {min}");
    }

    [Fact]
    public void RandomLoss15Percent_DecreasesTheTarget_AudioHoldsItsMinimum_AndNoBreakerTrips()
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(150), RandomLoss = 0.15, Seed = 4 });
        sim.RunUntil(TimeSpan.FromSeconds(120));
        SimulationSample[] late = [.. sim.Samples.Where(sample => sample.At >= TimeSpan.FromSeconds(60))];
        output.WriteLine($"15% random loss: target at 60-120 s ranges {late.Min(sample => sample.Target) / 1000}-{late.Max(sample => sample.Target) / 1000} kbit/s; audio allocation {sim.Samples.Min(sample => sample.AudioBitrate) / 1000} kbit/s at the lowest; breaker events {sim.BreakerEvents.Count}");
        Assert.True(late.Max(sample => sample.Target) < 1_000_000);
        Assert.All(sim.Samples, sample => Assert.True(sample.AudioBitrate >= 6_000));
        Assert.Empty(sim.BreakerEvents);
        Assert.False(sim.Stopped);
    }

    private static double CompetingShare(int queueMs, int seed = 5, double jitterMs = 0)
    {
        using var sim = new CongestionSimulation(new SimulationOptions { QueueLimit = TimeSpan.FromMilliseconds(queueMs), CapacityBitsPerSecond = 2_500_000, CompetingFlow = true, Seed = seed, Jitter = TimeSpan.FromMilliseconds(jitterMs) });
        sim.RunUntil(TimeSpan.FromSeconds(30));
        long ourAt30 = sim.SenderBytesDelivered;
        long theirsAt30 = sim.CompetingBytesDelivered;
        sim.RunUntil(TimeSpan.FromSeconds(90));
        double ours = sim.SenderBytesDelivered - ourAt30;
        double theirs = sim.CompetingBytesDelivered - theirsAt30;
        return ours / (ours + theirs);
    }

    [Fact]
    public void CompetingAimdFlow_OurShareIsBetween25And75PercentAfter30s_AtA400msQueue()
    {
        double share = CompetingShare(400);
        output.WriteLine($"competing flow, Q = 400 ms: our share from 30 s to 90 s is {share:P1}");
        Assert.InRange(share, 0.25, 0.75);
    }

    [Fact]
    public void CompetingAimdFlow_QueuesOf300msAndLess_AreMeasuredNotBarred()
    {
        foreach (int queueMs in new[] { 100, 150, 200, 250, 300 })
        {
            output.WriteLine($"competing flow, Q = {queueMs} ms: our share from 30 s to 90 s is {CompetingShare(queueMs):P1}");
        }
    }

    [Fact]
    public void FeedbackBlackoutOf1500ms_HoldsAfter500ms_HalvesFrom1s_AndRecovers()
    {
        TimeSpan start = TimeSpan.FromSeconds(20);
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            QueueLimit = TimeSpan.FromMilliseconds(150),
            FeedbackBlackouts = [new Blackout(start, start + TimeSpan.FromMilliseconds(1500))],
        });
        sim.RunUntil(start + TimeSpan.FromSeconds(10));
        SimulationSample before = sim.Samples.Last(sample => sample.At < start);
        SimulationSample firstHold = sim.Samples.First(sample => sample.At >= start && sample.State == BandwidthState.NoFeedback);
        SimulationSample atOneSecond = sim.Samples.First(sample => sample.At >= start + TimeSpan.FromMilliseconds(1250));
        SimulationSample resumed = sim.Samples.First(sample => sample.At >= start + TimeSpan.FromMilliseconds(1500) && sample.State != BandwidthState.NoFeedback);
        SimulationSample after = sim.Samples[^1];
        output.WriteLine($"blackout at {start.TotalSeconds} s: target before {before.Target / 1000} kbit/s; NoFeedback {(firstHold.At - start).TotalMilliseconds:F0} ms after the start (bar: about 500 ms); target at +1.25 s {atOneSecond.Target / 1000} kbit/s (bar: halving from 1 s); feedback resumed, state {resumed.State} {(resumed.At - start).TotalMilliseconds:F0} ms after the start; target 10 s later {after.Target / 1000} kbit/s");
        Assert.InRange((firstHold.At - start).TotalMilliseconds, 450, 700);
        // The feedback already on its way keeps arriving for a while, so the target holds the value it had when the hold began, not the one before the blackout.
        Assert.Equal(firstHold.Target, sim.Samples.First(sample => sample.At >= start + TimeSpan.FromMilliseconds(800)).Target);
        Assert.True(atOneSecond.Target <= firstHold.Target / 2 + 1);
        Assert.True((resumed.At - start).TotalMilliseconds <= 1750);
        Assert.True(after.Target > atOneSecond.Target);
    }

    [Fact]
    public void RtcpBlackout_TripsTheRtcpTimeoutWithin3TdPlus1s_AndSendingStops()
    {
        TimeSpan start = TimeSpan.FromSeconds(20);
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            QueueLimit = TimeSpan.FromMilliseconds(150),
            RtcpBlackouts = [new Blackout(start, TimeSpan.FromMinutes(5))],
        });
        sim.RunUntil(start + TimeSpan.FromSeconds(40));
        Assert.True(sim.Stopped);
        BreakerEvent trip = Assert.Single(sim.BreakerEvents);
        TimeSpan after = trip.At - start;
        long sentAtTrip = sim.MediaPacketsSent;
        sim.RunUntil(start + TimeSpan.FromSeconds(60));
        output.WriteLine($"RTCP blackout: the RTCP timeout tripped {after.TotalSeconds:F2} s after the blackout began (bar: 3 x Td + 1 s = 16 s); reason {trip.Verdict.Reason}, action {trip.Verdict.Action}, restart interval {trip.Verdict.TriggeringInterval.TotalSeconds} s; packets sent after the trip: {sim.MediaPacketsSent - sentAtTrip}");
        Assert.Equal(CircuitBreakerReason.RtcpTimeout, trip.Verdict.Reason);
        Assert.Equal(CircuitBreakerAction.Stop, trip.Verdict.Action);
        Assert.InRange(after.TotalSeconds, 14.0, 16.0);
        Assert.Equal(sentAtTrip, sim.MediaPacketsSent);
    }

    private static SimulationOptions Extreme(SimulatedAudio audio, bool video) => new()
    {
        CapacityBitsPerSecond = 20_000,
        QueueLimit = TimeSpan.FromMilliseconds(800),
        OneWayDelay = TimeSpan.FromMilliseconds(250),
        ClosedLoop = false,
        FixedSendRate = 2_000_000,
        RtcpBypassesQueue = true,
        Audio = audio,
        Video = video,
        OpenLoopVideoBitrate = video ? 1_200_000 : 0,
        Seed = 9,
    };

    [Fact]
    public void ExtremeCongestion_20kbit_VideoPlusAudio_CutsToATenthThenStopsAfterTheSecondInterval()
    {
        using var sim = new CongestionSimulation(Extreme(SimulatedAudio.Opus, video: true));
        sim.RunUntil(TimeSpan.FromSeconds(120));
        output.WriteLine("extreme congestion, video plus audio: " + string.Join("; ", sim.BreakerEvents.Select(e => $"{e.At.TotalSeconds:F1} s {e.Verdict.Action} ({e.Verdict.Reason}, ssrc {e.Verdict.Ssrc}, cut to {e.Verdict.ReducedBitrate / 1000} kbit/s, interval {e.Verdict.TriggeringInterval.TotalSeconds:F0} s)")));
        Assert.Equal(2, sim.BreakerEvents.Count);
        BreakerEvent cut = sim.BreakerEvents[0];
        BreakerEvent stop = sim.BreakerEvents[1];
        Assert.Equal(CircuitBreakerAction.ReduceRate, cut.Verdict.Action);
        Assert.Equal(CircuitBreakerAction.Stop, stop.Verdict.Action);
        Assert.Equal(CircuitBreakerReason.Congestion, stop.Verdict.Reason);

        // A tenth of the 1.2 Mbit/s of video plus the audio, and the second trip a whole CB_INTERVAL of reports later.
        Assert.InRange(cut.Verdict.ReducedBitrate, 100_000, 140_000);
        Assert.True(stop.At - cut.At >= TimeSpan.FromSeconds(10), $"{stop.At - cut.At}");
        Assert.True(sim.Stopped);
    }

    [Fact]
    public void ExtremeCongestion_20kbit_G711AudioOnly_StopsAtOnce()
    {
        using var sim = new CongestionSimulation(Extreme(SimulatedAudio.G711, video: false));
        sim.RunUntil(TimeSpan.FromSeconds(120));
        output.WriteLine("extreme congestion, G.711 only: " + string.Join("; ", sim.BreakerEvents.Select(e => $"{e.At.TotalSeconds:F1} s {e.Verdict.Action} ({e.Verdict.Reason})")));
        BreakerEvent only = Assert.Single(sim.BreakerEvents);
        Assert.Equal(CircuitBreakerAction.Stop, only.Verdict.Action);
        Assert.Equal(CircuitBreakerReason.Congestion, only.Verdict.Reason);
        Assert.True(sim.Stopped);
    }

    [Fact]
    public void CongestionControlFeedbackRfc8888_RampUpAndDropBarsHold()
    {
        TimeSpan drop = TimeSpan.FromSeconds(20);
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            Feedback = SimulatedFeedback.CongestionControlFeedback,
            QueueLimit = TimeSpan.FromMilliseconds(150),
            CapacitySteps = [new CapacityStep(drop, 500_000)],
        });
        sim.RunUntil(TimeSpan.FromSeconds(40));
        TimeSpan reached = FirstAtLeast(sim, 2_000_000, TimeSpan.Zero);
        TimeSpan? below = FirstAtMost(sim, 600_000, drop);
        var queue = QueueStats(sim, drop + TimeSpan.FromSeconds(3), drop + TimeSpan.FromSeconds(15));
        output.WriteLine($"RFC 8888: 2.0 Mbit/s after {reached.TotalSeconds:F2} s; below 600 kbit/s {below?.TotalMilliseconds:F0} ms after the drop; queue max {queue.Max.TotalMilliseconds:F1} ms from 3 s to 15 s");
        Assert.True(reached <= TimeSpan.FromSeconds(5));
        Assert.NotNull(below);
        Assert.True(below <= TimeSpan.FromMilliseconds(1500));
        Assert.True(queue.Max < TimeSpan.FromMilliseconds(100));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AudioOnly_NeverSendsPaddingOrProbePackets(bool withDrop)
    {
        using var sim = new CongestionSimulation(new SimulationOptions
        {
            Video = false,
            QueueLimit = TimeSpan.FromMilliseconds(150),
            CapacitySteps = withDrop ? [new CapacityStep(TimeSpan.FromSeconds(10), 20_000)] : [],
        });
        sim.RunUntil(TimeSpan.FromSeconds(60));
        output.WriteLine($"audio only{(withDrop ? " with a drop to 20 kbit/s" : string.Empty)}: padding packets {sim.PaddingPacketsSent}, probe packets {sim.ProbePacketsSent}, media packets {sim.MediaPacketsSent}, probe clusters {sim.Controller.State.ProbeClustersIssued}");
        Assert.Equal(0, sim.PaddingPacketsSent);
        Assert.Equal(0, sim.ProbePacketsSent);
        Assert.Equal(0, sim.Controller.State.ProbeClustersIssued);
        Assert.True(sim.MediaPacketsSent > 2000);
    }

    [Fact]
    public void TheSameSeedGivesTheSameRun()
    {
        string Fingerprint()
        {
            using var sim = new CongestionSimulation(new SimulationOptions { RandomLoss = 0.03, Jitter = TimeSpan.FromMilliseconds(5), QueueLimit = TimeSpan.FromMilliseconds(150), Seed = 21 });
            sim.RunUntil(TimeSpan.FromSeconds(30));
            return string.Join(",", sim.Samples.Where((_, i) => i % 40 == 0).Select(sample => sample.Target)) + $"|{sim.PathLosses}|{sim.MediaPacketsSent}";
        }

        Assert.Equal(Fingerprint(), Fingerprint());
    }
}
