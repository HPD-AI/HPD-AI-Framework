#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Media.Congestion.Tests;

/// <summary>
/// The receive-side estimator and the REMB rules against a model of a LiveKit server over a bottleneck (V-S6 group video design sections 5
/// and 9), on the simulation's clock. The bottleneck holds two seconds, so that the queue a run builds is measured and not cut off by the
/// drop.
/// </summary>
public sealed class ReceiveSideSimulationTests(ITestOutputHelper output)
{
    private static ReceiveSimulation Run(ReceiveScenario scenario, int seconds)
    {
        var simulation = new ReceiveSimulation(scenario);
        simulation.Run(TimeSpan.FromSeconds(seconds));
        return simulation;
    }

    public static TheoryData<long, int> SmallLinks()
    {
        var data = new TheoryData<long, int>();
        foreach (long capacity in (long[])[300_000, 500_000, 700_000, 1_000_000, 1_200_000])
        {
            data.Add(capacity, 2000);
            data.Add(capacity, 300);
        }

        return data;
    }

    // Design section 9, over 30 s. Until the server has seen the fall it sends its largest size into the small link, so the queue is as long
    // as the path allows; its probes add to it later. The estimate is low because after an overload the rate control holds 0.85 of what
    // arrived, and it cannot grow past one and a half times what the server then sends. At 700 kbit/s behind a queue of 2 s the size that is
    // left drains the queue at only 200 kbit/s: the design's known exception.
    [Theory]
    [MemberData(nameof(SmallLinks))]
    public void OnASmallLink_TheServerFallsWithinFiveSeconds_TheQueueStaysShortAfterIt_AndTheEstimateIsNeverHigh(long capacity, int queueLimitMs)
    {
        for (int seed = 1; seed <= 5; seed++)
        {
            ReceiveSimulation simulation = Run(
                new ReceiveScenario { Capacity = capacity, Seed = seed, QueueLimit = TimeSpan.FromMilliseconds(queueLimitMs) }, 30);

            double mean = simulation.Samples.Where(static s => s.Estimate is not null).Average(static s => (double)s.Estimate!.Value);
            TimeSpan fall = simulation.SizeChanges[0].At;
            output.WriteLine(
                $"{capacity / 1000} kbit/s, queue {queueLimitMs} ms, seed {seed}: estimate {mean / capacity - 1:P1}; first fall {fall.TotalSeconds:F1} s; " +
                $"queue peak/median/95th before it {Queue(simulation.Samples.Where(s => s.At < fall))}, after it " +
                $"{Queue(simulation.Samples.Where(s => s.At >= fall))}, after it while no probe sends {Queue(simulation.Samples.Where(s => s.At >= fall && !s.Probing))}");

            Assert.InRange(fall, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            Assert.InRange(mean, capacity * 0.80, capacity);
            if (capacity != 700_000 || queueLimitMs != 2000)
            {
                Assert.InRange(Median(simulation.Samples.Where(s => s.At >= fall)), 0, 300);
            }
        }
    }

    private static double Median(IEnumerable<ReceiveSample> samples)
    {
        double[] queue = [.. samples.Select(static s => s.QueueDelay.TotalMilliseconds).Order()];
        return queue[queue.Length / 2];
    }

    private static string Queue(IEnumerable<ReceiveSample> samples)
    {
        double[] queue = [.. samples.Select(static s => s.QueueDelay.TotalMilliseconds).Order()];
        return $"{queue[^1]:F0}/{queue[queue.Length / 2]:F0}/{queue[queue.Length * 95 / 100]:F0} ms";
    }

    public static TheoryData<string> HealthyPaths => new()
    {
        "jitter", "spike", "keyframes", "wrap", "reorder", "loss", "pause", "silence", "drift fast", "drift slow"
    };

    private static ReceiveScenario Path(long capacity, string what)
    {
        var path = new ReceiveScenario { Capacity = capacity };
        return what switch
        {
            "jitter" => path with { Jitter = TimeSpan.FromMilliseconds(30) },
            "spike" => path with { Spikes = [new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20.4))] },
            "keyframes" => path with { KeyframeFactor = 10 },
            "wrap" => path with { SendTimeOrigin = TimeSpan.FromSeconds(50) },
            "reorder" => path with { Reorder = 0.05 },
            "loss" => path with { Loss = 0.10 },
            "pause" => path with { Pauses = [new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30))] },
            "silence" => path with { Silences = [new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30))] },
            "drift fast" => path with { DriftPpm = 200 },
            "drift slow" => path with { DriftPpm = -200 },
            _ => throw new ArgumentOutOfRangeException(nameof(what))
        };
    }

    [Theory]
    [MemberData(nameof(HealthyPaths))]
    public void AHealthyLink_GetsOnlyTheHighValue(string what)
    {
        ReceiveSimulation simulation = Run(Path(5_000_000, what), 60);

        Assert.NotEmpty(simulation.Rembs);
        Assert.All(simulation.Rembs, static r => Assert.Equal(RembPolicy.UnlimitedBitrate, r.Value));
        Assert.Empty(simulation.SizeChanges);
    }

    [Theory]
    [InlineData("jitter")]
    [InlineData("spike")]
    [InlineData("keyframes")]
    [InlineData("wrap")]
    [InlineData("reorder")]
    [InlineData("loss")]
    [InlineData("pause")]
    [InlineData("silence")]
    [InlineData("drift fast")]
    [InlineData("drift slow")]
    public void ASmallLink_TakesTheServerToTheSmallSize_AndItStaysThere(string what)
    {
        ReceiveSimulation simulation = Run(Path(300_000, what), 60);

        output.WriteLine(string.Join(' ', simulation.SizeChanges.Select(static c => $"{c.At.TotalSeconds:F1}s:{c.Size}")));
        Assert.Equal(0, simulation.Samples[^1].Size);
        Assert.DoesNotContain(simulation.SizeChanges, static c => c.Size > 0);
        Assert.InRange(simulation.Estimator.Estimate!.Value, 100_000, 400_000);
    }

    // The design's acceptance step 4: the size falls within 10 s of the limit, and the largest is back within 15 s of its end. How soon it
    // is back depends on when the server probes next (see the model); this frees the link at 15 s.
    [Fact]
    public void ALinkSmallFromTheStart_BringsTheSmallSizeWithinTenSeconds_AndFreed_TheLargestWithinFifteen()
    {
        ReceiveSimulation simulation = Run(
            new ReceiveScenario { Capacity = 300_000, Steps = [new(TimeSpan.FromSeconds(15), 5_000_000)] },
            40);

        output.WriteLine(string.Join(' ', simulation.SizeChanges.Select(static c => $"{c.At.TotalSeconds:F1}s:{c.Size}")));
        Assert.True(simulation.SizeChanges[0].At <= TimeSpan.FromSeconds(10) && simulation.SizeChanges[0].Size == 0);
        TimeSpan back = simulation.SizeChanges.First(static c => c.Size == 2).At;
        Assert.InRange(back, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30));
        Assert.False(simulation.Policy.IsLimited);
    }

    // At 100 kbit/s even the small size does not fit. A server that may stop the video, as HPD asks for, stops it and leaves it stopped:
    // the settling values reach it before it has seen the video stopped and the path congested for 5 s and started over, also when a queue
    // of 1 or 2 s holds the media back. One that may not stop it sends the small size. Either way the receiver still says limited. No shorter
    // queue is run: at this rate a queue of half a second is full from the first moment, its delay never changes and the estimator, which
    // reads changes of delay, sees no overload.
    [Theory]
    [InlineData(true, -1, 1000)]
    [InlineData(true, -1, 2000)]
    [InlineData(false, 0, 1000)]
    [InlineData(false, 0, 2000)]
    public void ALinkUnderTheSmallestSize_StopsTheVideoWhereItMay_AndItStaysSo(bool allowPause, int size, int queueLimitMs)
    {
        for (int seed = 1; seed <= 5; seed++)
        {
            ReceiveSimulation simulation = Run(
                new ReceiveScenario { Capacity = 100_000, AllowPause = allowPause, Seed = seed, QueueLimit = TimeSpan.FromMilliseconds(queueLimitMs) }, 60);

            output.WriteLine($"seed {seed}: " + string.Join(' ', simulation.SizeChanges.Select(static c => $"{c.At.TotalSeconds:F1}s:{c.Size}")));
            int first = simulation.Samples.FindIndex(s => s.Size == size);
            Assert.InRange(simulation.Samples[first].At, TimeSpan.Zero, TimeSpan.FromSeconds(10));
            Assert.All(simulation.Samples.Skip(first), s => Assert.Equal(size, s.Size));
            Assert.True(simulation.Policy.IsLimited);

            if (allowPause)
            {
                // Six values that rise again after one a little under: the settling series, whole.
                TimeSpan paused = simulation.SizeChanges[^1].At;
                List<TimeSpan> rises =
                [
                    .. simulation.Rembs.Zip(simulation.Rembs.Skip(1)).Where(pair => pair.First.At > paused && pair.Second.Value > pair.First.Value)
                        .Select(static pair => pair.Second.At)
                ];
                output.WriteLine($"settled {(rises[5] - paused).TotalSeconds:F1} s after the pause");
                Assert.InRange(rises[5] - paused, TimeSpan.Zero, TimeSpan.FromSeconds(5));
            }
        }
    }
}
