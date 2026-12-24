#nullable enable

using System.Diagnostics;
using HPD.Video.Primitives;
using Xunit.Abstractions;
using static HPD.Video.Primitives.Tests.TestPictures;

namespace HPD.Video.Primitives.Tests;

/// <summary>A test of speed, which means something in Release only.</summary>
public sealed class ReleaseFactAttribute : FactAttribute
{
    public ReleaseFactAttribute()
    {
#if DEBUG
        Skip = "Speed is measured in Release.";
#endif
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class VideoTimingCollection
{
    public const string Name = "VideoTiming";
}

[Collection(VideoTimingCollection.Name)]
public sealed class VideoFrameScaleTimingTests(ITestOutputHelper output)
{
    private const int Runs = 201;

    /// <summary>
    /// 1280x720 to 960x540, the step a sender takes down its resolution ladder, takes under 3 ms on one core (design section
    /// 10). The median of many runs is held to it: a run that the machine interrupted says nothing of the scaler.
    /// </summary>
    [ReleaseFact]
    public void Scaling720pTo540p_TakesUnder3Milliseconds()
    {
        var random = new Random(8);
        VideoFrame source = Create(Format(VideoPixelFormat.I420, 1280, 720), random);
        VideoFrame destination = Create(Format(VideoPixelFormat.I420, 960, 540), random);
        var view = new VideoFrameView(source);
        for (int i = 0; i < 50; i++)
        {
            VideoFrameTransform.Scale(view, destination);
        }

        double[] milliseconds = new double[Runs];
        for (int i = 0; i < Runs; i++)
        {
            long start = Stopwatch.GetTimestamp();
            VideoFrameTransform.Scale(view, destination);
            milliseconds[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Array.Sort(milliseconds);
        output.WriteLine($"1280x720 to 960x540: median {milliseconds[Runs / 2]:F3} ms, fastest {milliseconds[0]:F3}, p99 {milliseconds[Runs * 99 / 100]:F3}.");
        Assert.InRange(milliseconds[Runs / 2], 0, 3);
    }
}
