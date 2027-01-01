#nullable enable

using HPD.Media.Congestion.Simulation;
using HPD.Video.Primitives;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>A picture of one size: when it was delivered, which source frame it shows, and how like that frame scaled to its size.</summary>
internal readonly record struct SizePicture(TimeSpan At, int Index, uint Rtp, int Width, int Height, double Psnr);

/// <summary>Compares every picture of one size with its source frame scaled to the picture's size.</summary>
internal sealed class SizePictures(SimulatedSource reference) : IOwnedVideoFrameSink
{
    private readonly VideoFrame whole = TestPattern.Create(SimulatedSource.Width, SimulatedSource.Height);
    private VideoFrame? small;

    public CongestionSimulation? Simulation { get; set; }

    public List<SizePicture> Frames { get; } = [];

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        VideoFrame picture = frame.Frame;
        int width = picture.Format.Width;
        int height = picture.Format.Height;

        // The index is read from the picture brought to the source's size, the likeness taken at the picture's own.
        VideoFrameTransform.Scale(new VideoFrameView(picture), whole);
        int index = SimulatedSource.ReadIndex(whole);
        VideoFrame expected = reference.Draw(index);
        if (small is not { } held || held.Format.Width != width || held.Format.Height != height)
        {
            small = TestPattern.Create(width, height);
        }

        VideoFrame scaled = small.Value;
        VideoFrameTransform.Scale(new VideoFrameView(expected), scaled);
        long sum = 0;
        for (int row = 0; row < height; row++)
        {
            ReadOnlySpan<byte> a = scaled.Y.Data.Span.Slice(row * scaled.Y.Stride, width);
            ReadOnlySpan<byte> b = picture.Y.Data.Span.Slice(row * picture.Y.Stride, width);
            for (int column = 0; column < width; column++)
            {
                int d = a[column] - b[column];
                sum += d * d;
            }
        }

        double mse = (double)sum / (width * height);
        Frames.Add(new SizePicture(Simulation!.Elapsed, index, frame.Frame.RtpTimestamp ?? 0, width, height, mse == 0 ? 100 : 10 * Math.Log10(255.0 * 255.0 / mse)));
        frame.Dispose();
        return true;
    }
}

/// <summary>Design V-S6 sections 3.3 to 3.5: one 1280x720 source sent in three sizes between two transports over the simulated link.</summary>
[Collection(VideoMeasurementCollection.Name)]
public sealed class SimulatedSizesTests(ITestOutputHelper output)
{
    private const int Sizes = 3;

    private sealed class Call : IDisposable
    {
        public Call(int seed, Func<SimulationOptions, SimulationOptions> scenario, int stillAfter = int.MaxValue, bool keepSizesAlive = false)
        {
            var source = new SimulatedSource();
            Codecs = new SimulatedCodecs(h264: false);
            Pictures = [.. Enumerable.Range(0, Sizes).Select(_ => new SizePictures(source))];
            Simulation = new CongestionSimulation(scenario(new SimulationOptions
            {
                Seed = seed,
                Jitter = TimeSpan.FromMilliseconds(2),
                Repair = true,
                QueueLimit = TimeSpan.FromMilliseconds(300),
                CapacityBitsPerSecond = 3_000_000,
                VideoPipelines = new SimulatedVideoPipelines
                {
                    Codecs = Codecs,
                    Source = (input, index) =>
                    {
                        if (index <= stillAfter)
                        {
                            input.TryWrite(source.Draw(index));
                        }
                    },
                    Sink = Pictures[0],
                    LargerSizeSinks = [Pictures[1], Pictures[2]],
                    KeepSizesAlive = keepSizesAlive,
                },
            }));
            foreach (SizePictures pictures in Pictures)
            {
                pictures.Simulation = Simulation;
            }

            Codecs.Now = () => Simulation.Elapsed;
        }

        public CongestionSimulation Simulation { get; }

        public SimulatedCodecs Codecs { get; }

        public SizePictures[] Pictures { get; }

        /// <summary>The longest time between two pictures of a size in a window, its ends included.</summary>
        public TimeSpan LongestGap(int size, double from, double to)
        {
            TimeSpan last = TimeSpan.FromSeconds(from);
            TimeSpan longest = TimeSpan.Zero;
            foreach (SizePicture frame in Pictures[size].Frames.Where(frame => frame.At >= last && frame.At < TimeSpan.FromSeconds(to)))
            {
                longest = frame.At - last > longest ? frame.At - last : longest;
                last = frame.At;
            }

            return TimeSpan.FromSeconds(to) - last > longest ? TimeSpan.FromSeconds(to) - last : longest;
        }

        public void Dispose()
        {
            Simulation.Dispose();
            Codecs.Dispose();
        }
    }

    // 3 Mbit/s for 20 s, 500 kbit/s for 30 s, 3 Mbit/s again.
    [LibVpxFact]
    public void ThreeSizes_AllOnAt3Megabits_OnlyWhatFitsAt500Kilobits_AndBack_TheSmallOneNeverFreezing()
    {
        var failures = new List<string>();
        foreach (int seed in new[] { 1, 2 })
        {
            using var call = new Call(seed, static options => options with
            {
                CapacitySteps = [new CapacityStep(TimeSpan.FromSeconds(20), 500_000), new CapacityStep(TimeSpan.FromSeconds(50), 3_000_000)],
            });
            call.Simulation.RunUntil(TimeSpan.FromSeconds(100));

            int[] Widths() => [320, 640, 1280];

            // Each size has its dimensions, shows the source's frame scaled, and a source frame is one timestamp in all of them.
            for (int size = 0; size < Sizes; size++)
            {
                Assert.All(call.Pictures[size].Frames, frame => Assert.Equal((Widths()[size], Widths()[size] * 9 / 16), (frame.Width, frame.Height)));
            }

            Dictionary<int, uint> stamps = call.Pictures[0].Frames.GroupBy(static frame => frame.Index).ToDictionary(static group => group.Key, static group => group.First().Rtp);
            int shared = 0;
            for (int size = 1; size < Sizes; size++)
            {
                foreach (SizePicture frame in call.Pictures[size].Frames)
                {
                    if (stamps.TryGetValue(frame.Index, out uint rtp))
                    {
                        shared++;
                        if (rtp != frame.Rtp)
                        {
                            failures.Add($"seed {seed}: frame {frame.Index} is {rtp} in the smallest size and {frame.Rtp} in size {size}");
                            break;
                        }
                    }
                }
            }

            string Window(double from, double to) => string.Join(", ", Enumerable.Range(0, Sizes).Select(size =>
            {
                SizePicture[] frames = [.. call.Pictures[size].Frames.Where(frame => frame.At >= TimeSpan.FromSeconds(from) && frame.At < TimeSpan.FromSeconds(to))];
                return $"{frames.Length / (to - from):F1}/s {(frames.Length == 0 ? 0 : frames.Min(static f => f.Psnr)):F1}..{(frames.Length == 0 ? 0 : frames.Average(static f => f.Psnr)):F1} dB gap {call.LongestGap(size, from, to).TotalMilliseconds:F0} ms";
            }));
            TimeSpan After(int size, double from) => call.Pictures[size].Frames.Where(frame => frame.At >= TimeSpan.FromSeconds(from)).Select(frame => frame.At - TimeSpan.FromSeconds(from)).DefaultIfEmpty(TimeSpan.MaxValue).First();
            double largeStops = call.Pictures[2].Frames.Where(static frame => frame.At < TimeSpan.FromSeconds(50)).Max(static frame => frame.At.TotalSeconds);
            TimeSpan first = After(2, 0);
            TimeSpan back = After(2, 50);
            output.WriteLine($"seed {seed}: at 3 Mbit/s [{Window(10, 20)}]");
            output.WriteLine($"seed {seed}: at 500 kbit/s [{Window(30, 50)}]; largest last delivered at {largeStops:F1} s");
            output.WriteLine($"seed {seed}: largest first after {first.TotalSeconds:F1} s, back {back.TotalSeconds:F1} s after the link; after {Window(80, 100)}; {shared} frames compared by timestamp");

            // All three at 3 Mbit/s.
            for (int size = 0; size < Sizes; size++)
            {
                if (call.LongestGap(size, 10, 20) > TimeSpan.FromSeconds(0.5) || call.LongestGap(size, 80, 100) > TimeSpan.FromSeconds(0.5))
                {
                    failures.Add($"seed {seed}: size {size} has gaps at 3 Mbit/s");
                }
            }

            // At 500 kbit/s the largest (600 kbit/s at least) stops and stays off.
            if (largeStops > 30)
            {
                failures.Add($"seed {seed}: the largest was still sent at {largeStops} s");
            }

            if (back > TimeSpan.FromSeconds(25))
            {
                failures.Add($"seed {seed}: the largest is back after {back}");
            }

            // The small one never freezes, from its first picture on.
            TimeSpan freeze = call.LongestGap(0, 3, 100);
            output.WriteLine($"seed {seed}: the smallest size's longest gap from 3 s on: {freeze.TotalMilliseconds:F0} ms");
            if (freeze > TimeSpan.FromSeconds(1))
            {
                failures.Add($"seed {seed}: the smallest size froze for {freeze}");
            }

            // The same picture in every size.
            for (int size = 0; size < Sizes; size++)
            {
                double average = call.Pictures[size].Frames.Average(static frame => frame.Psnr);
                if (average < 28)
                {
                    failures.Add($"seed {seed}: size {size} averages {average:F1} dB");
                }
            }
        }

        Assert.Empty(failures);
    }

    // Design V-S6 section 4.4: a source that goes still for 60 s, its sizes kept from going quiet.
    [LibVpxFact]
    public void AStillSource_KeepsEachSizeAt15PicturesASecond_UnderItsRate()
    {
        using var call = new Call(1, static options => options, stillAfter: 300, keepSizesAlive: true);
        call.Simulation.RunUntil(TimeSpan.FromSeconds(75));

        var fewest = new int[Sizes];
        for (int size = 0; size < Sizes; size++)
        {
            fewest[size] = Enumerable.Range(15, 60).Min(second => call.Pictures[size].Frames.Count(frame => frame.At >= TimeSpan.FromSeconds(second) && frame.At < TimeSpan.FromSeconds(second + 1)));
        }

        double[] rates = [.. call.Simulation.SendingPipeline!.Statistics.Send!.Encodings.Select(static encoding => (double)encoding.TargetBitrate)];
        double[] sent = new double[Sizes];
        for (int size = 0; size < Sizes; size++)
        {
            int width = 320 << size;
            sent[size] = call.Codecs.Encoded.Where(frame => frame.Width == width && frame.At >= TimeSpan.FromSeconds(15)).Sum(static frame => (long)frame.Bytes) * 8 / 60.0;
            output.WriteLine($"{width} wide: fewest {fewest[size]} pictures in a second, {sent[size] / 1000:F0} kbit/s encoded of {rates[size] / 1000:F0} given to the encoder");
        }

        Assert.All(fewest, static count => Assert.True(count >= 15, $"{count} pictures in a second"));
        for (int size = 0; size < Sizes; size++)
        {
            Assert.True(sent[size] < rates[size], $"size {size}: {sent[size]} bit/s of {rates[size]}");
        }
    }
}
