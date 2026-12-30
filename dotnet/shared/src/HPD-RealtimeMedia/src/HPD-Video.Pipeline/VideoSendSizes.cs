#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>One of the sizes a video is sent in (simulcast, RFC 8853).</summary>
/// <param name="Rid">The encoding's rid: <c>q</c>, <c>h</c> or <c>f</c>, or null when the video has one size.</param>
/// <param name="ScaleResolutionDownBy">What the source's width and height are divided by.</param>
/// <param name="Width">The width of the source so divided, made even.</param>
/// <param name="Height">The height of the source so divided, made even.</param>
/// <param name="MinBitrate">The least at which the size is worth sending, in bit/s.</param>
/// <param name="TargetBitrate">What the size is given before a larger one gets anything, in bit/s.</param>
/// <param name="MaxBitrate">What the size may use while it is the largest that is sent, in bit/s.</param>
public readonly record struct VideoSendSize(
    string? Rid, double ScaleResolutionDownBy, int Width, int Height, long MinBitrate, long TargetBitrate, long MaxBitrate);

/// <summary>
/// Which sizes a source is sent in, for who negotiates or publishes them: by the long side of the source, three from 960 pixels, two from
/// 480, else one; a screen at most two; never more than <see cref="VideoSendOptions.MaxEncodings"/>.
/// </summary>
public static class VideoSendSizes
{
    private const int ThreeFromLongSide = 960;
    private const int TwoFromLongSide = 480;

    // The long side under which a size is not worth making: half of TwoFromLongSide and a quarter of ThreeFromLongSide.
    private const int SmallestLongSide = 240;

    private static readonly string[][] Rids = [["q", "h"], ["q", "h", "f"]];

    // libwebrtc video/config/simulcast.cc:82-180, the VP8 and H.264 rows: pixels, minimum, target and maximum in bit/s. Between two rows the
    // values are linear in the pixels; below the first and above the last they are those of that row.
    private static readonly (long Pixels, long Min, long Target, long Max)[] Table =
    [
        (320 * 180, 30_000, 150_000, 200_000),
        (480 * 270, 150_000, 350_000, 450_000),
        (640 * 360, 150_000, 500_000, 700_000),
        (960 * 540, 350_000, 1_200_000, 1_200_000),
        (1280 * 720, 600_000, 2_500_000, 2_500_000),
        (1920 * 1080, 800_000, 4_000_000, 5_000_000),
    ];

    /// <summary>Gets the number of sizes a source is sent in.</summary>
    /// <param name="width">The source's width.</param>
    /// <param name="height">The source's height.</param>
    /// <param name="options">How the video is sent.</param>
    public static int Count(int width, int height, VideoSendOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        int longSide = Math.Max(width, height);
        int count = longSide >= ThreeFromLongSide ? 3 : longSide >= TwoFromLongSide ? 2 : 1;

        // A screen is what is not motion (VideoSendOptions.ContentHint): two sizes at most.
        return Math.Min(Math.Min(count, options.IsScreenContent ? 2 : 3), options.MaxEncodings);
    }

    /// <summary>Gets the sizes a source is sent in, the smallest first.</summary>
    /// <param name="width">The source's width.</param>
    /// <param name="height">The source's height.</param>
    /// <param name="options">How the video is sent.</param>
    /// <exception cref="ArgumentOutOfRangeException">A side is under 2.</exception>
    public static IReadOnlyList<VideoSendSize> For(int width, int height, VideoSendOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 2);
        int count = Count(width, height, options);
        var sizes = new VideoSendSize[count];
        for (int i = 0; i < count; i++)
        {
            int scale = 1 << (count - 1 - i);
            int scaledWidth = (width / scale) & ~1;
            int scaledHeight = (height / scale) & ~1;
            long pixels = (long)scaledWidth * scaledHeight;
            (long min, long target, long max) = count == 1 ? Lone(pixels) : Bitrates(pixels);
            sizes[i] = new VideoSendSize(count == 1 ? null : Rids[count - 2][i], scale, scaledWidth, scaledHeight, min, target, max);
        }

        return sizes;
    }

    /// <summary>A lone size keeps the ladder's range: it is scaled down rather than paused, and takes what its size asks.</summary>
    private static (long Min, long Target, long Max) Lone(long pixels)
    {
        long max = VideoSendRate.DefaultMaximum(pixels);
        return (VideoSendRate.MinBitrate, max, max);
    }

    /// <summary>The range of one of several sizes, by its pixels.</summary>
    internal static (long Min, long Target, long Max) Bitrates(long pixels)
    {
        if (pixels <= Table[0].Pixels)
        {
            return (Table[0].Min, Table[0].Target, Table[0].Max);
        }

        for (int i = 1; i < Table.Length; i++)
        {
            if (pixels <= Table[i].Pixels)
            {
                (long lowPixels, long lowMin, long lowTarget, long lowMax) = Table[i - 1];
                (long highPixels, long highMin, long highTarget, long highMax) = Table[i];
                double at = (double)(pixels - lowPixels) / (highPixels - lowPixels);
                long Between(long low, long high) => low + (long)((high - low) * at);
                return (Between(lowMin, highMin), Between(lowTarget, highTarget), Between(lowMax, highMax));
            }
        }

        return (Table[^1].Min, Table[^1].Target, Table[^1].Max);
    }

    /// <summary>Whether a size of this source is too small to be worth sending beside a larger one.</summary>
    internal static bool IsTooSmall(int width, int height, double scale) => Math.Max(width, height) / scale < SmallestLongSide;
}
