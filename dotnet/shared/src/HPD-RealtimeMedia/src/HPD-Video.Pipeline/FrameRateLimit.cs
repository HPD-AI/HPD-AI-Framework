#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// Chooses which frames of a source to take when at most so many a second are wanted: held to the average by the source's own
/// clock, not to the spacing of two frames. Not thread-safe; a mutable struct, so never read-only or copied.
/// </summary>
internal struct FrameRateLimit
{
    /// <summary>
    /// How far a source that was late may catch up. After a gap the frames that come on time again are not too many; what was
    /// left unused longer ago is gone, so that a pause is not followed by a burst.
    /// </summary>
    public static readonly TimeSpan Credit = TimeSpan.FromMilliseconds(250);

    private TimeSpan? due;

    /// <summary>Starts again with the next frame.</summary>
    public void Reset() => due = null;

    /// <summary>
    /// Whether the frame of <paramref name="at"/> is taken, with a quarter of an interval for the jitter of its time. One taken
    /// <paramref name="always"/> counts as well.
    /// </summary>
    public bool Take(TimeSpan at, double rate, bool always = false)
    {
        TimeSpan interval = TimeSpan.FromSeconds(1 / rate);

        // A plan further ahead is from before the clock jumped back, or from a lower rate.
        if (due is not { } planned || planned - at > 2 * interval)
        {
            due = at + interval;
            return true;
        }

        if (!always && at + (interval / 4) < planned)
        {
            return false;
        }

        TimeSpan oldest = at - (interval > Credit ? interval : Credit);
        due = (planned > oldest ? planned : oldest) + interval;
        return true;
    }
}
