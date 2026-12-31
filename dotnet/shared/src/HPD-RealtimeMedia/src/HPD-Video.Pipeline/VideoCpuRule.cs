#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// Turns sizes off when the processor cannot encode them in time, and back on (design V-S6 section 3.4). The largest size takes about
/// three quarters of the time, so a plain threshold would switch for ever: a size comes back only when the time now plus what it would take
/// now fits, not before a wait, and the wait doubles each time it has to go again. A size that is off cannot be measured, so what it
/// would take is judged by the sizes still sent: what it took before it went, times how much slower or faster those have become since. Once
/// they take less than half, the machine was busy with something else then, and what was measured says nothing: that slows the largest size
/// far more than the others (30 times against 4, measured). It is then tried as soon as a second one like the costliest still sent would
/// fit, and the doubled wait keeps a failure from repeating often. Not safe for concurrent use.
/// </summary>
internal sealed class VideoCpuRule
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FirstReturnAfter = TimeSpan.FromSeconds(40);

    // video/adaptation/overuse_frame_detector.h:34-53: overuse from 85 % of the frame time, twice in a row.
    private const double Overuse = 0.85;
    private const int OveruseChecks = 2;
    private const double Underuse = 0.60;
    private const double AnotherMachine = 0.50;

    private readonly TimeProvider time;
    private readonly int[] off;

    // Of the frames since the last look, by encoding.
    private readonly TimeSpan[] took;
    private readonly int[] encoded;

    // What a frame of each encoding took on average when an encoding was turned off: a row for each of those, zero for one not encoded.
    private readonly TimeSpan[] tookThen;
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
        encoded = new int[encodings];
        tookThen = new TimeSpan[encodings * encodings];
        returned = new bool[encodings];
    }

    /// <summary>Counts what one encoding of a frame took, scaling included.</summary>
    public void NoteSize(int encoding, TimeSpan taken)
    {
        took[encoding] += taken;
        encoded[encoding]++;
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
    /// <param name="turnOff">Whether the returned encoding is to be turned off.</param>
    public int Check(long now, int largestOn, out bool turnOff)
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
        int changed = Decide(now, usage, frame, frameTime, largestOn, out turnOff);
        windowStart = now;
        spent = available = TimeSpan.Zero;
        frames = 0;
        Array.Clear(took);
        Array.Clear(encoded);
        return changed;
    }

    private int Decide(long now, double usage, TimeSpan frame, TimeSpan frameTime, int largestOn, out bool turnOff)
    {
        turnOff = false;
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
            for (int i = 0; i < took.Length; i++)
            {
                tookThen[(largestOn * took.Length) + i] = Average(i);
            }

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
        if (time.GetElapsedTime(offAt, now) < wait || (frame + WouldTake(back)) / frameTime >= Underuse)
        {
            return -1;
        }

        offCount--;
        returned[back] = true;

        // The next one to come back waits from now.
        offAt = now;
        return back;
    }

    private TimeSpan Average(int encoding) => encoded[encoding] == 0 ? TimeSpan.Zero : took[encoding] / encoded[encoding];

    // Compared by the sizes that were encoded both then and now.
    private TimeSpan WouldTake(int encoding)
    {
        ReadOnlySpan<TimeSpan> then = tookThen.AsSpan(encoding * took.Length, took.Length);
        TimeSpan before = TimeSpan.Zero;
        TimeSpan since = TimeSpan.Zero;
        TimeSpan costliest = TimeSpan.Zero;
        for (int i = 0; i < then.Length; i++)
        {
            if (i != encoding && then[i] > TimeSpan.Zero && encoded[i] > 0)
            {
                before += then[i];
                TimeSpan average = Average(i);
                since += average;
                costliest = average > costliest ? average : costliest;
            }
        }

        if (before == TimeSpan.Zero)
        {
            return then[encoding];
        }

        double speed = since / before;
        return speed < AnotherMachine ? costliest : then[encoding] * speed;
    }
}
