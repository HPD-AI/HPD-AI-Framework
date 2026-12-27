#nullable enable

using HPD.Media.Congestion.Simulation;
using HPD.Video.Pipeline;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>Design V-S4 section 10, in the simulator: 5% loss at 100 ms round trip for 60 s, and its bars.</summary>
internal static class SimulatedLoss
{
    private static readonly TimeSpan End = TimeSpan.FromSeconds(60);

    public static SimulationOptions Path(SimulationOptions options) => options with { OneWayDelay = TimeSpan.FromMilliseconds(50), RandomLoss = 0.05 };

    public static void Run(ITestOutputHelper output, bool h264, Func<SimulationOptions, SimulationOptions> scenario, Action<SimulatedCall, List<string>, string>? more = null)
    {
        var failures = new List<string>();
        foreach (int seed in SimulatedCall.Seeds)
        {
            using var call = new SimulatedCall(seed, scenario, h264);
            call.RunUntil(End);
            double rate = call.Frames.Count / End.TotalSeconds;
            double lowest = call.Frames.Min(static frame => frame.Psnr);
            TimeSpan gap = call.LongestGap();
            VideoReceiveStatistics received = call.Simulation.ReceivingPipeline!.Statistics.Receive!;
            long discarded = call.Simulation.Sender.Statistics.SendDroppedPackets;
            output.WriteLine($"seed {seed}: {rate:F1} frames per second delivered (fewest in a second {call.FewestFramesInASecond(TimeSpan.FromSeconds(1))}), lowest PSNR {lowest:F1} dB, longest gap {gap.TotalMilliseconds:F0} ms; {call.Simulation.PathLosses} packets lost, {received.KeyFrameRequests} PLIs, {received.KeyFramesDecoded} keyframes decoded, {discarded} packets discarded by the sender");
            if (rate < 20 || lowest < 30 || gap > TimeSpan.FromSeconds(1))
            {
                failures.Add($"seed {seed}: {rate:F1} frames per second, {lowest:F1} dB, gap {gap.TotalMilliseconds:F0} ms");
            }

            // Delivered in the source's order, and never a frame twice as far as the pictures say.
            for (int i = 1; i < call.Frames.Count; i++)
            {
                if (call.Frames[i].Index <= call.Frames[i - 1].Index)
                {
                    failures.Add($"seed {seed}: frame {call.Frames[i].Index} after {call.Frames[i - 1].Index}");
                    break;
                }
            }

            more?.Invoke(call, failures, $"seed {seed}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}

public sealed class SimulatedVp8LossTests(ITestOutputHelper output)
{
    [LibVpxFact]
    public void At5PercentLoss_Vp8Delivers20FramesASecondAt30Decibels_WithoutAGapOfASecond() =>
        SimulatedLoss.Run(output, h264: false, SimulatedLoss.Path);
}

public sealed class SimulatedH264LossTests(ITestOutputHelper output)
{
    [OpenH264Fact]
    public void At5PercentLoss_H264Delivers20FramesASecondAt30Decibels_WithoutAGapOfASecond() =>
        SimulatedLoss.Run(output, h264: true, SimulatedLoss.Path);
}

/// <summary>The same loss without transport-cc, and what a pipeline does when nothing estimates the path.</summary>
public sealed class SimulatedWithoutTransportCcTests(ITestOutputHelper output)
{
    private static SimulationOptions Without(SimulationOptions options) => options with { Feedback = SimulatedFeedback.None };

    [LibVpxFact]
    public void At5PercentLossWithoutTransportCc_Vp8MeetsTheSameBars_AndTheDiscardedQueuesCutNoRate() =>
        SimulatedLoss.Run(output, h264: false, static options => Without(SimulatedLoss.Path(options)), (call, failures, seed) =>
        {
            // The minute itself discards nothing: nothing queues. So that the check below has discards to judge, the sender is then given what
            // makes it discard: a delta far larger than the pacer sends at once, and a key frame asked for while most of it waits.
            call.Codecs.FillNextDeltaTo = 200_000;
            call.RunUntil(TimeSpan.FromSeconds(60.1));
            call.Simulation.ReceivingPipeline!.RequestKeyFrame();
            call.RunUntil(TimeSpan.FromSeconds(65));

            long highest = 0;
            CallSample? fell = null;
            foreach (CallSample sample in call.Samples)
            {
                if (sample.Target < highest)
                {
                    fell = sample;
                    break;
                }

                highest = sample.Target;
            }

            long discarded = call.Simulation.Sender.Statistics.SendDroppedPackets;
            string cuts = string.Join(", ", call.Simulation.BreakerEvents.Select(static e => $"{e.Verdict.Action}/{e.Verdict.Reason} at {e.At.TotalSeconds:F2} s"));
            output.WriteLine($"{seed}: target {call.Samples[0].Target / 1000} kbit/s at the start, highest before any fall {highest / 1000}, first fall {(fell is { } f ? $"to {f.Target / 1000} at {f.At.TotalSeconds:F2} s" : "none")}; {discarded} packets discarded; circuit breaker: {(cuts.Length == 0 ? "no event" : cuts)}");
            if (discarded == 0)
            {
                failures.Add($"{seed}: nothing was discarded, so the run does not show that discards cut no rate");
            }

            if (fell is { } cut)
            {
                failures.Add($"{seed}: the target fell from {highest} to {cut.Target} at {cut.At}");
            }
        });

    [LibVpxFact]
    public void WithoutTransportCc_Vp8VideoFlows_FromTheStartRate_AndIsNotPaused()
    {
        foreach (int seed in SimulatedCall.Seeds)
        {
            using var call = new SimulatedCall(seed, Without);
            call.RunUntil(TimeSpan.FromSeconds(1));
            long first = call.Simulation.VideoSender!.Allocation!.Value.Bitrate;
            Assert.False(call.Simulation.SendingPipeline!.IsSendPaused);
            call.RunUntil(TimeSpan.FromSeconds(10));
            long later = call.Simulation.VideoSender.Allocation!.Value.Bitrate;
            output.WriteLine($"seed {seed}: allocation {first / 1000} kbit/s at 1 s, {later / 1000} kbit/s at 10 s, IsSendPaused {call.Simulation.SendingPipeline.IsSendPaused}, {call.Frames.Count} frames delivered, the last {call.Frames[^1].Width}x{call.Frames[^1].Height}");
            Assert.False(call.Simulation.SendingPipeline.IsSendPaused);
            Assert.InRange(first, 200_000, 320_000);
            Assert.True(later >= first);
            Assert.True(call.Frames.Count > 250, $"{call.Frames.Count} frames delivered in 10 s.");
        }
    }
}
