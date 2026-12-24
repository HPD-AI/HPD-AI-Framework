#nullable enable

using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>Design V-S4 section 10, in the simulator: the path drops from 2.5 Mbit/s to 400 kbit/s.</summary>
public sealed class SimulatedDropTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Drop = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan End = TimeSpan.FromSeconds(32);

    private static SimulationOptions Path(SimulationOptions options) => options with
    {
        CapacityBitsPerSecond = 2_500_000,
        CapacitySteps = [new CapacityStep(Drop, 400_000)],
    };

    [LibVpxFact]
    public void ADropTo400Kilobits_Vp8DrainsTheQueueAndKeeps10FramesASecond_AndAudioIsUnharmed()
    {
        TimeSpan settled = Drop + TimeSpan.FromSeconds(3);
        TimeSpan audioSettled = Drop + TimeSpan.FromSeconds(1.5);
        var failures = new List<string>();
        foreach (int seed in SimulatedCall.Seeds)
        {
            using var call = new SimulatedCall(seed, Path);
            call.RunUntil(End);
            CongestionSimulation simulation = call.Simulation;

            // The same run with the synthetic source of V-S2, for what the drop costs audio before the controller has seen it.
            using var synthetic = new CongestionSimulation(Path(new SimulationOptions
            {
                Seed = seed,
                Jitter = TimeSpan.FromMilliseconds(2),
                Repair = true,
                QueueLimit = TimeSpan.FromMilliseconds(300),
                DropFramesAbove = TimeSpan.FromMilliseconds(250),
                VideoMinBitrate = 30_000,
                VideoMaxBitrate = 2_500_000,
            }));
            synthetic.RunUntil(End);

            double queue = simulation.Samples.Where(sample => sample.At >= settled).Max(static sample => sample.QueueDelay.TotalMilliseconds);
            TimeSpan lastOver = simulation.Samples.Where(static sample => sample.QueueDelay >= TimeSpan.FromMilliseconds(150) && sample.At >= Drop).Select(static sample => sample.At - Drop).DefaultIfEmpty().Max();
            int fewest = call.FewestFramesInASecond(settled);
            int audioBefore = AudioLosses(simulation, TimeSpan.Zero, audioSettled);
            int audioAfter = AudioLosses(simulation, audioSettled, End);
            int syntheticBefore = AudioLosses(synthetic, TimeSpan.Zero, audioSettled);
            double syntheticQueue = synthetic.Samples.Where(sample => sample.At >= settled).Max(static sample => sample.QueueDelay.TotalMilliseconds);
            output.WriteLine($"seed {seed}: from 3 s after the drop, queue at most {queue:F0} ms (synthetic {syntheticQueue:F0} ms), last at 150 ms or more {lastOver.TotalSeconds:F2} s after the drop; fewest frames in a second {fewest}; audio lost in the first 1.5 s and before {audioBefore} (synthetic {syntheticBefore}), after {audioAfter}");
            output.WriteLine("  s: target kbit/s, queue ms, pacer ms, frames: " + string.Join("; ", Enumerable.Range(20, 12).Select(second =>
            {
                CallSample sample = call.Samples[(second * 100) + 99];
                double delay = simulation.Samples.Last(s => s.At <= sample.At).QueueDelay.TotalMilliseconds;
                return $"{second + 1}: {sample.Target / 1000}, {delay:F0}, {sample.PacerQueue.TotalMilliseconds:F0}, {call.Frames.Count(f => f.At >= TimeSpan.FromSeconds(second) && f.At < TimeSpan.FromSeconds(second + 1))}";
            })));

            if (queue >= 150)
            {
                failures.Add($"seed {seed}: queue {queue:F0} ms from 3 s after the drop (bar: under 150 ms)");
            }

            if (fewest < 10)
            {
                failures.Add($"seed {seed}: {fewest} frames in a second (bar: at least 10)");
            }

            if (audioAfter > 0 || audioBefore > syntheticBefore)
            {
                failures.Add($"seed {seed}: audio lost {audioBefore} before 1.5 s (synthetic {syntheticBefore}), {audioAfter} after");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static int AudioLosses(CongestionSimulation simulation, TimeSpan from, TimeSpan to) =>
        simulation.Losses.Count(loss => loss.Ssrc == CongestionSimulation.AudioSsrc && loss.At >= from && loss.At < to);
}
