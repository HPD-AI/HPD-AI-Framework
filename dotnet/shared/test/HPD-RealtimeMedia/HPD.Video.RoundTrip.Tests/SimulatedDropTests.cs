#nullable enable

using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>
/// Design V-S4 section 10, in the simulator: the path drops from 2.5 Mbit/s to 400 kbit/s. The sender climbs until the path is full, backs off and climbs again,
/// some 10 s to 20 s a turn, and what a drop does depends on where in the turn it comes. So ten calls drop at ten moments spread over 20 s, and the
/// typical call and the worst one have a bar each.
/// </summary>
public sealed class SimulatedDropTests(ITestOutputHelper output)
{
    private const int Calls = 10;
    private const double OverMilliseconds = 150;

    // Long enough to see the reports from after the drop judged by the circuit breaker, which come 5 s apart.
    private static readonly TimeSpan Watched = TimeSpan.FromSeconds(15);

    // The sender learns of the drop 0.5 s to 0.8 s after it, from the feedback of packets that waited in the queue, and its lower rate shows a queue later. Until
    // then the full queue drops audio with the video.
    private static readonly TimeSpan AudioSettled = TimeSpan.FromSeconds(2);

    /// <summary>The bottleneck holds 300 ms, at whatever its rate is.</summary>
    [LibVpxFact]
    public void ADropTo400Kilobits_DrainsTheQueue_KeepsTheVideoMoving_AndSparesTheAudio() =>
        Run(queueFollowsCapacity: true, new Bars(TypicalDrain: 3, WorstDrain: 5, VideoBackAfter: 5, TypicalAudioLost: 15, WorstAudioLost: 60));

    /// <summary>
    /// The bottleneck holds 93,750 bytes, which were 300 ms and become 1.9 s. When the sender learns of the drop, 1.8 s are queued: with no video sent at all the
    /// queue would be under 150 ms no sooner than 2.2 s to 2.5 s after the drop.
    /// </summary>
    [LibVpxFact]
    public void ADropTo400Kilobits_BehindADeepQueue_DrainsIt_AndTheVideoComesBackForGood() =>
        Run(queueFollowsCapacity: false, new Bars(TypicalDrain: 5.25, WorstDrain: 6, VideoBackAfter: 6, TypicalAudioLost: 15, WorstAudioLost: 20));

    private void Run(bool queueFollowsCapacity, Bars bars)
    {
        var results = new Result[Calls];
        Parallel.For(0, Calls, index => results[index] = Drop(index, queueFollowsCapacity, bars));
        foreach (Result result in results)
        {
            output.WriteLine(result.ToString());
        }

        var failures = new List<string>();
        Check(Median(results, static result => result.Drained) <= bars.TypicalDrain, $"the queue of the typical call is under 150 ms after {Median(results, static result => result.Drained):F2} s (bar: {bars.TypicalDrain} s)");
        Check(Median(results, static result => result.AudioLost) <= bars.TypicalAudioLost, $"the typical call loses {Median(results, static result => result.AudioLost)} audio packets in 2 s (bar: {bars.TypicalAudioLost} of 100)");
        foreach (Result result in results)
        {
            Check(result.Drained <= bars.WorstDrain, $"seed {result.Seed}: the queue is under 150 ms after {result.Drained:F2} s (bar: {bars.WorstDrain} s)");
            Check(result.OverLater <= 1, $"seed {result.Seed}: the queue is over 150 ms again for {result.OverLater:F2} s (bar: 1 s)");
            Check(result.FewestFrames >= 10, $"seed {result.Seed}: {result.FewestFrames} frames in a second from {bars.VideoBackAfter} s on (bar: at least 10)");
            Check(result.AudioLost <= bars.WorstAudioLost, $"seed {result.Seed}: {result.AudioLost} audio packets lost in 2 s (bar: {bars.WorstAudioLost} of 100)");
            Check(result.AudioLostLater == 0, $"seed {result.Seed}: {result.AudioLostLater} audio packets lost later (bar: 0)");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));

        void Check(bool met, string failure)
        {
            if (!met)
            {
                failures.Add(failure);
            }
        }
    }

    private static Result Drop(int index, bool queueFollowsCapacity, Bars bars)
    {
        // Multiples of the golden ratio spread evenly over the 20 s, however many there are.
        TimeSpan drop = TimeSpan.FromSeconds(20 + (20 * (index * 0.6180339887 % 1)));
        using var call = new SimulatedCall(index + 1, options => options with
        {
            CapacityBitsPerSecond = 2_500_000,
            CapacitySteps = [new CapacityStep(drop, 400_000)],
            QueueLimitFollowsCapacity = queueFollowsCapacity,
        });
        call.RunUntil(drop + Watched);

        // The queue has drained when it stays under 150 ms for a second. The first second and a half it may not have filled yet.
        SimulationSample[] after = [.. call.Simulation.Samples.Where(sample => sample.At >= drop)];
        TimeSpan drained = Watched;
        TimeSpan lastOver = TimeSpan.Zero;
        foreach (SimulationSample sample in after)
        {
            TimeSpan at = sample.At - drop;
            if (sample.QueueDelay.TotalMilliseconds >= OverMilliseconds)
            {
                lastOver = at;
            }
            else if (at - lastOver >= TimeSpan.FromSeconds(1) && at >= TimeSpan.FromSeconds(1.5))
            {
                drained = lastOver;
                break;
            }
        }

        double overLater = after.Count(sample => sample.At - drop > drained && sample.QueueDelay.TotalMilliseconds >= OverMilliseconds) * Watched.TotalSeconds / after.Length;
        return new Result(
            index + 1,
            drop.TotalSeconds,
            drained.TotalSeconds,
            overLater,
            call.FewestFramesInASecond(drop + TimeSpan.FromSeconds(bars.VideoBackAfter)),
            AudioLosses(call.Simulation, drop, drop + AudioSettled),
            AudioLosses(call.Simulation, drop + AudioSettled, drop + Watched));
    }

    private static double Median(Result[] results, Func<Result, double> value)
    {
        double[] sorted = [.. results.Select(value).Order()];
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private static int AudioLosses(CongestionSimulation simulation, TimeSpan from, TimeSpan to) =>
        simulation.Losses.Count(loss => loss.Ssrc == CongestionSimulation.AudioSsrc && loss.At >= from && loss.At < to);

    private sealed record Bars(double TypicalDrain, double WorstDrain, double VideoBackAfter, int TypicalAudioLost, int WorstAudioLost);

    private sealed record Result(int Seed, double Drop, double Drained, double OverLater, int FewestFrames, int AudioLost, int AudioLostLater);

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
