#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Pipeline;

/// <summary>A picture size.</summary>
internal readonly record struct VideoSize(int Width, int Height)
{
    public long Pixels => (long)Width * Height;
}

/// <summary>
/// The size of the picture that is encoded (design section 6.5): the source scaled by the encoding's factor, reduced to the
/// peer's limits, then stepped down and up with the bitrate, with hysteresis. Not safe for concurrent use.
/// </summary>
internal sealed class VideoSizeLadder
{
    /// <summary>The smallest width and height of a source that is encoded.</summary>
    public const int MinSourceSide = 16;

    private const double UpFactor = 1.3;
    private const long FloorPixels = 320 * 180;

    private static readonly TimeSpan DownAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan UpAfter = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan BetweenChanges = TimeSpan.FromSeconds(5);

    // HPD's table: the minimums of libwebrtc's simulcast table, except 480x270.
    private static readonly (long Pixels, long Bitrate)[] Table =
    [
        (320 * 180, 30_000),
        (480 * 270, 100_000),
        (640 * 360, 150_000),
        (960 * 540, 350_000),
        (1280 * 720, 600_000),
        (1920 * 1080, 800_000),
    ];

    private static readonly (int Numerator, int Denominator)[] Fractions = [(1, 1), (3, 4), (1, 2), (3, 8), (1, 4)];

    private readonly TimeProvider time;
    private readonly VideoSize[] steps = new VideoSize[5];
    private int count;
    private int index;
    private long belowSince;
    private long aboveSince;
    private bool below;
    private bool above;
    private long changedAt;

    public VideoSizeLadder(TimeProvider time) => this.time = time;

    /// <summary>Gets the size the steps are taken from: what is encoded when the bitrate does not limit it.</summary>
    public VideoSize Base => count == 0 ? default : steps[0];

    /// <summary>Gets a value indicating whether the bitrate holds the size below <see cref="Base"/>.</summary>
    public bool Lowered => index > 0;

    /// <summary>The least bitrate of a size: linear in pixels between the table's rows, and lower below 30 frames a second.</summary>
    public static long LeastBitrate(long pixels, double frameRate)
    {
        double bitrate = Table[0].Bitrate;
        for (int i = 1; i < Table.Length && pixels > Table[i - 1].Pixels; i++)
        {
            (long lowPixels, long low) = Table[i - 1];
            (long highPixels, long high) = Table[i];
            bitrate = low + (double)(high - low) * (Math.Min(pixels, highPixels) - lowPixels) / (highPixels - lowPixels);
        }

        return (long)(bitrate * Math.Clamp(frameRate / 30, 0.5, 1));
    }

    /// <summary>Forgets the base and the step: the next base starts anew.</summary>
    public void Reset()
    {
        count = 0;
        index = 0;
    }

    /// <summary>Takes the base size; a new one has its step chosen again at once.</summary>
    public void SetBase(VideoSize size)
    {
        if (count > 0 && steps[0] == size)
        {
            return;
        }

        steps[0] = size;
        count = 1;
        for (int i = 1; i < Fractions.Length; i++)
        {
            (int numerator, int denominator) = Fractions[i];
            var step = new VideoSize((size.Width * numerator / denominator) & ~1, (size.Height * numerator / denominator) & ~1);
            if (step.Pixels < FloorPixels || step.Width < MinSourceSide || step.Height < MinSourceSide)
            {
                break;
            }

            steps[count++] = step;
        }

        index = -1;
    }

    /// <summary>The size for the encoder rate <paramref name="bitrate"/>.</summary>
    public VideoSize Select(long bitrate, double frameRate, long now)
    {
        if (index < 0)
        {
            index = Highest(0, bitrate, frameRate);
            Changed(now);
        }
        else if (index < count - 1 && bitrate < LeastBitrate(steps[index].Pixels, frameRate))
        {
            above = false;
            if (!below)
            {
                below = true;
                belowSince = now;
            }

            if (time.GetElapsedTime(belowSince, now) >= DownAfter)
            {
                index = Highest(index + 1, bitrate, frameRate);
                Changed(now);
            }
        }
        else if (index > 0 && bitrate >= UpFactor * LeastBitrate(steps[index - 1].Pixels, frameRate))
        {
            below = false;
            if (!above)
            {
                above = true;
                aboveSince = now;
            }

            // Every change costs a keyframe, so an upward one comes some time after any other.
            if (time.GetElapsedTime(aboveSince, now) >= UpAfter && time.GetElapsedTime(changedAt, now) >= BetweenChanges)
            {
                index--;
                Changed(now);
            }
        }
        else
        {
            below = false;
            above = false;
        }

        return steps[index];
    }

    /// <summary>
    /// A source of this size as it is taken in: even, divided by <paramref name="scale"/>, and reduced until the peer can
    /// receive it at <paramref name="frameRate"/>. False when it is too small to encode.
    /// </summary>
    public static bool TryFit(
        int sourceWidth,
        int sourceHeight,
        double scale,
        in EncodedVideoFormat format,
        in VideoEncoderLimits limits,
        double frameRate,
        out VideoSize scaled,
        out VideoSize fitted)
    {
        int width = sourceWidth & ~1;
        int height = sourceHeight & ~1;
        scaled = fitted = default;
        if (width < MinSourceSide || height < MinSourceSide)
        {
            return false;
        }

        width = (int)(width / scale) & ~1;
        height = (int)(height / scale) & ~1;
        if (width < MinSourceSide || height < MinSourceSide)
        {
            return false;
        }

        scaled = new VideoSize(width, height);
        for (int candidate = width; candidate >= MinSourceSide; candidate -= 2)
        {
            int rows = (int)((long)height * candidate / width) & ~1;
            if (rows < MinSourceSide)
            {
                break;
            }

            var configuration = new VideoEncoderConfiguration
            {
                Format = format,
                Width = candidate,
                Height = rows,
                MaxFrameRate = frameRate,
            };
            if (limits.Validate(configuration, out _))
            {
                fitted = new VideoSize(candidate, rows);
                return true;
            }
        }

        return false;
    }

    private int Highest(int from, long bitrate, double frameRate)
    {
        for (int i = from; i < count; i++)
        {
            if (bitrate >= LeastBitrate(steps[i].Pixels, frameRate))
            {
                return i;
            }
        }

        return count - 1;
    }

    private void Changed(long now)
    {
        changedAt = now;
        below = false;
        above = false;
    }
}
