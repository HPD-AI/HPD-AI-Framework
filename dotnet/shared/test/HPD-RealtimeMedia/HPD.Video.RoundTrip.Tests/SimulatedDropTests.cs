#nullable enable

using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>Design V-S4 section 10, in the simulator: the path drops from 2.5 Mbit/s to 400 kbit/s.</summary>
public sealed class SimulatedDropTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Drop = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan End = TimeSpan.FromSeconds(32);

    // The sender learns of the drop 0.5 s to 0.8 s after it, from the feedback of packets that waited in the queue, and its lower rate shows a queue later. Until
    // then the full queue drops audio with the video.
    private static readonly TimeSpan AudioSettled = Drop + TimeSpan.FromSeconds(2);
    private const int MostAudioLost = 15; // Of the 100 packets of those 2 s.

    /// <summary>The bottleneck holds 300 ms, at whatever its rate is.</summary>
    [LibVpxFact]
    public void ADropTo400Kilobits_DrainsTheQueueIn3Seconds_KeepsTheVideoMoving_AndSparesTheAudio() =>
        Run(queueFollowsCapacity: true, settledAfter: TimeSpan.FromSeconds(3));

    /// <summary>
    /// The bottleneck holds 93,750 bytes, which were 300 ms and become 1.9 s. When the sender learns of the drop, 1.8 s are queued: with no video sent at all the
    /// queue would be under 150 ms no sooner than 2.2 s to 2.5 s after the drop.
    /// </summary>
    [LibVpxFact]
    public void ADropTo400Kilobits_BehindADeepQueue_DrainsItIn5Seconds_AndTheVideoComesBack() =>
        Run(queueFollowsCapacity: false, settledAfter: TimeSpan.FromSeconds(5));

    private void Run(bool queueFollowsCapacity, TimeSpan settledAfter)
    {
        TimeSpan settled = Drop + settledAfter;
        var failures = new List<string>();
        foreach (int seed in SimulatedCall.Seeds)
        {
            using var call = new SimulatedCall(seed, options => options with
            {
                CapacityBitsPerSecond = 2_500_000,
                CapacitySteps = [new CapacityStep(Drop, 400_000)],
                QueueLimitFollowsCapacity = queueFollowsCapacity,
            });
            call.RunUntil(End);
            CongestionSimulation simulation = call.Simulation;

            double queue = simulation.Samples.Where(sample => sample.At >= settled).Max(static sample => sample.QueueDelay.TotalMilliseconds);
            TimeSpan lastOver = simulation.Samples.Where(static sample => sample.QueueDelay >= TimeSpan.FromMilliseconds(150) && sample.At >= Drop).Select(static sample => sample.At - Drop).DefaultIfEmpty().Max();
            int fewest = call.FewestFramesInASecond(settled);
            int audioBefore = AudioLosses(simulation, TimeSpan.Zero, AudioSettled);
            int audioAfter = AudioLosses(simulation, AudioSettled, End);
            output.WriteLine($"seed {seed}: last at 150 ms or more {lastOver.TotalSeconds:F2} s after the drop; from {settledAfter.TotalSeconds:F0} s after it, queue at most {queue:F0} ms and at least {fewest} frames in a second; audio lost {audioBefore} up to 2 s after the drop, {audioAfter} later");
            output.WriteLine("  s: target kbit/s, queue ms, pacer ms, frames: " + string.Join("; ", Enumerable.Range(20, 12).Select(second =>
            {
                CallSample sample = call.Samples[(second * 100) + 99];
                double delay = simulation.Samples.Last(s => s.At <= sample.At).QueueDelay.TotalMilliseconds;
                return $"{second + 1}: {sample.Target / 1000}, {delay:F0}, {sample.PacerQueue.TotalMilliseconds:F0}, {call.Frames.Count(f => f.At >= TimeSpan.FromSeconds(second) && f.At < TimeSpan.FromSeconds(second + 1))}";
            })));

            if (queue >= 150)
            {
                failures.Add($"seed {seed}: queue {queue:F0} ms from {settledAfter.TotalSeconds:F0} s after the drop (bar: under 150 ms)");
            }

            if (fewest < 10)
            {
                failures.Add($"seed {seed}: {fewest} frames in a second (bar: at least 10)");
            }

            if (audioBefore > MostAudioLost || audioAfter > 0)
            {
                failures.Add($"seed {seed}: audio lost {audioBefore} up to 2 s after the drop (bar: at most {MostAudioLost}), {audioAfter} later (bar: 0)");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static int AudioLosses(CongestionSimulation simulation, TimeSpan from, TimeSpan to) =>
        simulation.Losses.Count(loss => loss.Ssrc == CongestionSimulation.AudioSsrc && loss.At >= from && loss.At < to);

    /// <summary>A camera that comes on 3 s after the call connected: the start probes wait for it, and find the path within its first second.</summary>
    [LibVpxFact]
    public void ACameraThatStartsLate_IsProbedWhenItStarts_NotBefore()
    {
        using var call = new SimulatedCall(1, options =>
        {
            SimulatedVideoPipelines video = options.VideoPipelines!;
            return options with
            {
                VideoPipelines = video with
                {
                    Source = (input, index) =>
                    {
                        if (index >= 90)
                        {
                            video.Source(input, index);
                        }
                    }
                }
            };
        });

        call.RunUntil(TimeSpan.FromSeconds(2.9));
        Assert.Equal(0, call.Simulation.Sender.Statistics.PaddingPacketsSent);
        Assert.Equal(0, call.Simulation.Controller.State.ProbeClustersIssued);

        call.RunUntil(TimeSpan.FromSeconds(4));
        Assert.True(call.Simulation.ProbePacketsSent > 5);
        Assert.True(call.Simulation.Sender.Bandwidth.TargetBitrate > 1_000_000, $"{call.Simulation.Sender.Bandwidth.TargetBitrate}");
    }
}
