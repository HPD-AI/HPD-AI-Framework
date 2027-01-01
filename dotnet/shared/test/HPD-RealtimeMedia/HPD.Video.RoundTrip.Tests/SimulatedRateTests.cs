#nullable enable

using HPD.Media.Congestion.Simulation;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>Design V-S4 section 10, in the simulator: start at 300 kbit/s on a 3 Mbit/s path.</summary>
public sealed class SimulatedStartTests(ITestOutputHelper output)
{
    [LibVpxFact]
    public void FromTheStartRate_Vp8ReachesTwoMegabitsAndFullSizeWithin15Seconds()
    {
        var failures = new List<string>();
        foreach (int seed in SimulatedCall.Seeds)
        {
            using var call = new SimulatedCall(seed, static options => options);
            call.RunUntil(TimeSpan.FromSeconds(17));

            // What the sender sent in the second before each sample.
            double Sent(int i) => (call.Samples[i].OctetsSent - call.Samples[i - 100].OctetsSent) * 8.0;
            int fast = Enumerable.Range(100, call.Samples.Count - 100).FirstOrDefault(i => Sent(i) >= 2_000_000, -1);
            TimeSpan atRate = fast < 0 ? TimeSpan.MaxValue : call.Samples[fast].At;
            TimeSpan fullSize = call.Frames.Where(static frame => frame.Width == SimulatedSource.Width).Select(static frame => frame.At).DefaultIfEmpty(TimeSpan.MaxValue).First();

            // The source fills what the encoder is given, up to 2.5 Mbit/s and more.
            double steady = Sent(call.Samples.Count - 1);
            long asked = call.Simulation.SendingPipeline!.Statistics.Send!.Encodings[0].TargetBitrate;
            output.WriteLine($"seed {seed}: 2 Mbit/s sent after {atRate.TotalSeconds:F2} s, 1280x720 delivered after {fullSize.TotalSeconds:F2} s; in the last second {steady / 1000:F0} kbit/s sent of {asked / 1000} asked of the encoder");
            if (atRate > TimeSpan.FromSeconds(15) || fullSize > TimeSpan.FromSeconds(15))
            {
                failures.Add($"seed {seed}: {atRate} and {fullSize}");
            }

            if (steady < 2_400_000 || steady < 0.9 * asked)
            {
                failures.Add($"seed {seed}: the source does not fill the rate: {steady:F0} of {asked}");
            }
        }

        Assert.Empty(failures);
    }
}

/// <summary>Design V-S4 section 10, in the simulator: a 30 KB delta after a rate raise at 500 kbit/s.</summary>
public sealed class SimulatedLargeDeltaTests(ITestOutputHelper output)
{
    [LibVpxFact]
    public void A30KilobyteDeltaAfterARateRaise_LeavesThePacerWithinASecond_AndDeliveryGoesOn()
    {
        var failures = new List<string>();
        foreach (int seed in SimulatedCall.Seeds)
        {
            using var call = new SimulatedCall(seed, static options => options with { CapacityBitsPerSecond = 500_000 });
            call.RunUntil(TimeSpan.FromSeconds(8));
            SetVideoMaximum(call.Simulation, 160_000);
            call.RunUntil(TimeSpan.FromSeconds(13));
            SetVideoMaximum(call.Simulation, null);
            call.RunUntil(TimeSpan.FromSeconds(13.2));
            call.Codecs.FillNextDeltaTo = 30_000;
            call.RunUntil(TimeSpan.FromSeconds(17));

            EncodedSize large = Assert.Single(call.Codecs.Encoded, static frame => frame.Bytes == 30_000);
            CallSample[] after = [.. call.Samples.Where(sample => sample.At >= large.At)];
            TimeSpan peak = after.Where(sample => sample.At < large.At + TimeSpan.FromSeconds(1)).Max(static sample => sample.PacerQueue);
            TimeSpan over = after.SkipWhile(static sample => sample.PacerQueue < TimeSpan.FromMilliseconds(250)).FirstOrDefault().At;
            TimeSpan under = after.Where(sample => sample.At > over).SkipWhile(static sample => sample.PacerQueue >= TimeSpan.FromMilliseconds(250)).Select(sample => sample.At - large.At).DefaultIfEmpty(TimeSpan.MaxValue).First();
            TimeSpan lastOver = after.Where(static sample => sample.PacerQueue >= TimeSpan.FromMilliseconds(250)).Select(sample => sample.At - large.At).DefaultIfEmpty().Max();
            int fewest = call.Frames.Where(frame => frame.At >= large.At).Count();
            TimeSpan gap = call.LongestGap();
            long skipped = call.Simulation.SendingPipeline!.Statistics.Send!.FramesSkippedQueue;
            double lowest = call.Frames.Min(static frame => frame.Psnr);
            output.WriteLine($"seed {seed}: 30,000-byte delta at {large.At.TotalSeconds:F2} s; pacer video queue at most {peak.TotalMilliseconds:F0} ms, first under 250 ms again {under.TotalMilliseconds:F0} ms after it, still at 250 ms or more at times until {lastOver.TotalMilliseconds:F0} ms after it; {skipped} frames skipped for the queue; {fewest} frames delivered after it, longest gap of the run {gap.TotalMilliseconds:F0} ms, lowest PSNR {lowest:F1} dB");

            // The frame has to be large enough to matter, and gone within a second.
            if (peak < TimeSpan.FromMilliseconds(250) || under > TimeSpan.FromSeconds(1) || gap > TimeSpan.FromSeconds(1) || skipped == 0)
            {
                failures.Add($"seed {seed}: peak {peak}, under again after {under}, gap {gap}, skipped {skipped}");
            }
        }

        Assert.Empty(failures);
    }

    // The application's own lever for the rate: the encoding's maximum. Lifting it raises the encoder's rate at once.
    private static void SetVideoMaximum(CongestionSimulation simulation, int? maximum)
    {
        var parameters = simulation.VideoSender!.GetParameters();
        simulation.VideoSender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { MaxBitrate = maximum }] });
    }
}
