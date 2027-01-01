#nullable enable

using System.Numerics;
using HPD.Media.Congestion.Simulation;
using HPD.Video.Primitives;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>A frame the receiving pipeline delivered.</summary>
internal readonly record struct DeliveredFrame(TimeSpan At, int Index, int Width, int Height, double Psnr);

/// <summary>Compares every delivered frame with the source frame it shows, at the source's size.</summary>
internal sealed class DeliveredPictures : IOwnedVideoFrameSink
{
    private readonly SimulatedSource reference;
    private readonly VideoFrame scaled = TestPattern.Create(SimulatedSource.Width, SimulatedSource.Height);

    public DeliveredPictures(SimulatedSource reference) => this.reference = reference;

    public CongestionSimulation? Simulation { get; set; }

    public List<DeliveredFrame> Frames { get; } = [];

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        VideoFrameFormat format = frame.Frame.Format;
        VideoFrame picture = frame.Frame;
        if (format.Width != SimulatedSource.Width || format.Height != SimulatedSource.Height)
        {
            VideoFrameTransform.Scale(new VideoFrameView(picture), scaled);
            picture = scaled;
        }

        int index = SimulatedSource.ReadIndex(picture);
        double psnr = LumaPsnr(reference.Draw(index), picture);
        Frames.Add(new DeliveredFrame(Simulation!.Elapsed, index, format.Width, format.Height, psnr));
        frame.Dispose();
        return true;
    }

    // TestPattern.LumaPsnr, vectorized: a scenario compares thousands of 720p frames.
    private static double LumaPsnr(in VideoFrame expected, in VideoFrame actual)
    {
        long sum = 0;
        for (int row = 0; row < expected.Format.Height; row++)
        {
            ReadOnlySpan<byte> first = expected.Y.Data.Span.Slice(row * expected.Y.Stride, expected.Format.Width);
            ReadOnlySpan<byte> second = actual.Y.Data.Span.Slice(row * actual.Y.Stride, expected.Format.Width);
            var squares = Vector<uint>.Zero;
            int column = 0;
            for (; column <= first.Length - Vector<byte>.Count; column += Vector<byte>.Count)
            {
                var a = new Vector<byte>(first[column..]);
                var b = new Vector<byte>(second[column..]);
                Vector<byte> difference = Vector.Max(a, b) - Vector.Min(a, b);
                Vector.Widen(difference, out Vector<ushort> low, out Vector<ushort> high);
                Vector.Widen(low * low, out Vector<uint> first16, out Vector<uint> second16);
                squares += first16 + second16;
                Vector.Widen(high * high, out first16, out second16);
                squares += first16 + second16;
            }

            sum += Vector.Sum(squares);
            for (; column < first.Length; column++)
            {
                int d = first[column] - second[column];
                sum += d * d;
            }
        }

        double mse = (double)sum / ((long)expected.Format.Width * expected.Format.Height);
        return mse == 0 ? 100 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }
}

/// <summary>The sender's state at one moment of a run, taken every 10 ms.</summary>
internal readonly record struct CallSample(TimeSpan At, TimeSpan PacerQueue, long Target, long OctetsSent);

/// <summary>
/// One simulated call of the scenarios of design V-S4 section 10: a 1280x720 source at 30 frames per second, encoded by the sending
/// <c>VideoPipeline</c>, over a bottleneck with a 300 ms drop-tail queue and 2 ms of path jitter (so that the seed changes the run), with NACK, RTX
/// and, unless the scenario says not, transport-cc, decoded by the receiving pipeline. Audio runs beside it.
/// </summary>
internal sealed class SimulatedCall : IDisposable
{
    public static readonly int[] Seeds = [1, 2, 3, 4, 5];

    private readonly List<CallSample> samples = [];
    private TimeSpan ran;

    public SimulatedCall(int seed, Func<SimulationOptions, SimulationOptions> scenario, bool h264 = false)
    {
        var source = new SimulatedSource();
        Codecs = new SimulatedCodecs(h264);
        Pictures = new DeliveredPictures(source);
        var options = new SimulationOptions
        {
            Seed = seed,
            Jitter = TimeSpan.FromMilliseconds(2),
            Repair = true,
            QueueLimit = TimeSpan.FromMilliseconds(300),
            CapacityBitsPerSecond = 3_000_000,
            VideoPipelines = new SimulatedVideoPipelines
            {
                Codecs = Codecs,
                MimeType = h264 ? "video/H264" : "video/VP8",
                FmtpLine = h264 ? "profile-level-id=42e01f;packetization-mode=1" : null,
                Source = (input, index) => input.TryWrite(source.Draw(index)),
                Sink = Pictures,
            },
        };
        Simulation = new CongestionSimulation(scenario(options));
        Pictures.Simulation = Simulation;
        Codecs.Now = () => Simulation.Elapsed;
    }

    public CongestionSimulation Simulation { get; }

    public SimulatedCodecs Codecs { get; }

    public DeliveredPictures Pictures { get; }

    public IReadOnlyList<CallSample> Samples => samples;

    public IReadOnlyList<DeliveredFrame> Frames => Pictures.Frames;

    public void RunUntil(TimeSpan until)
    {
        while (ran < until)
        {
            ran += TimeSpan.FromMilliseconds(10);
            Simulation.RunUntil(ran);
            samples.Add(new CallSample(ran, Simulation.VideoSender!.QueuedDuration(0), Simulation.Sender.Bandwidth.TargetBitrate, Simulation.VideoSender.GetStatistics(0).OctetCount));
        }
    }

    /// <summary>The fewest frames delivered in any second that starts at a tenth of a second from <paramref name="from"/> to the end.</summary>
    public int FewestFramesInASecond(TimeSpan from)
    {
        int fewest = int.MaxValue;
        for (TimeSpan start = from; start + TimeSpan.FromSeconds(1) <= ran; start += TimeSpan.FromMilliseconds(100))
        {
            fewest = Math.Min(fewest, Frames.Count(frame => frame.At >= start && frame.At < start + TimeSpan.FromSeconds(1)));
        }

        return fewest;
    }

    /// <summary>The longest time without a delivered frame, from the start of the run to its end.</summary>
    public TimeSpan LongestGap()
    {
        TimeSpan last = TimeSpan.Zero;
        TimeSpan longest = TimeSpan.Zero;
        foreach (DeliveredFrame frame in Frames)
        {
            longest = frame.At - last > longest ? frame.At - last : longest;
            last = frame.At;
        }

        return ran - last > longest ? ran - last : longest;
    }

    public void Dispose()
    {
        Simulation.Dispose();
        Codecs.Dispose();
    }
}
