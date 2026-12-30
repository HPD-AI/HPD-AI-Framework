#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// Turns sizes off when the processor cannot encode them in time, and back on (design V-S6 section 3.4). The largest size takes about
/// three quarters of the time, so a plain threshold would switch for ever: a size comes back only when the time now plus what it last took
/// fits, not before a wait, and the wait doubles each time it has to go again. Not safe for concurrent use.
/// </summary>
internal sealed class VideoCpuRule
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FirstReturnAfter = TimeSpan.FromSeconds(40);

    // video/adaptation/overuse_frame_detector.h:34-53: overuse from 85 % of the frame time, twice in a row.
    private const double Overuse = 0.85;
    private const int OveruseChecks = 2;
    private const double Underuse = 0.60;

    private readonly TimeProvider time;
    private readonly int[] off;
    private readonly TimeSpan[] took;
    private readonly bool[] returned;
    private int offCount;
    private TimeSpan spent;
    private TimeSpan available;
    private int frames;
    private long? windowStart;
    private int overused;
    private long offAt;
    private TimeSpan wait = FirstReturnAfter;

    public VideoCpuRule(TimeProvider time, int encodings)
    {
        this.time = time;
        off = new int[encodings];
        took = new TimeSpan[encodings];
        returned = new bool[encodings];
    }

    /// <summary>Counts a frame: how long all its sizes took, and how long there was for it.</summary>
    public void Note(TimeSpan taken, TimeSpan frameTime)
    {
        spent += taken;
        available += frameTime;
        frames++;
    }

    /// <summary>
    /// Looks, every 5 seconds, at the frames since the last look. Returns the encoding to turn off or on again, or -1 for no change.
    /// </summary>
    /// <param name="now">The time, in the provider's timestamps.</param>
    /// <param name="largestOn">The largest size that is on, or -1 when it is the only one: the last is never turned off.</param>
    /// <param name="largestTook">What that size took for its last frame.</param>
    /// <param name="turnOff">Whether the returned encoding is to be turned off.</param>
    public int Check(long now, int largestOn, TimeSpan largestTook, out bool turnOff)
    {
        turnOff = false;
        windowStart ??= now;
        if (time.GetElapsedTime(windowStart.Value, now) < CheckEvery || frames == 0 || available <= TimeSpan.Zero)
        {
            return -1;
        }

        double usage = spent / available;
        TimeSpan frame = spent / frames;
        TimeSpan frameTime = available / frames;
        windowStart = now;
        spent = available = TimeSpan.Zero;
        frames = 0;

        if (usage >= Overuse)
        {
            if (++overused < OveruseChecks || largestOn < 0)
            {
                return -1;
            }

            overused = 0;
            if (returned[largestOn])
            {
                returned[largestOn] = false;
                wait *= 2;
            }

            off[offCount++] = largestOn;
            took[largestOn] = largestTook;
            offAt = now;
            turnOff = true;
            return largestOn;
        }

        overused = 0;
        if (offCount == 0)
        {
            return -1;
        }

        // The size turned off last is the smallest of those off, and the first to come back.
        int back = off[offCount - 1];
        if (time.GetElapsedTime(offAt, now) < wait || (frame + took[back]) / frameTime >= Underuse)
        {
            return -1;
        }

        offCount--;
        returned[back] = true;

        // The next one to come back waits from now.
        offAt = now;
        return back;
    }
}
