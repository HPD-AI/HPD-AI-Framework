#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// The RTP timeline of the video sent (design section 6.1): a random offset plus the capture time at 90 kHz, started again
/// when the source's clock and ours part, and strictly rising. Not safe for concurrent use.
/// </summary>
internal sealed class VideoCaptureClock
{
    public const int ClockRate = 90_000;

    // A source whose capture time has moved this much against the clock has restarted.
    private static readonly TimeSpan RestartDrift = TimeSpan.FromSeconds(1);

    private readonly TimeProvider time;
    private long offset;
    private TimeSpan originCapture;
    private long originTicks;
    private DateTimeOffset originWall;
    private TimeSpan lastCapture;
    private bool started;

    // The last timestamp given to a frame that was sent, unwrapped, and when.
    private long lastRtp;
    private long lastRtpTicks;
    private bool sent;

    public VideoCaptureClock(TimeProvider time, uint randomOffset)
    {
        this.time = time;

        // Above 2^32, so a capture time before the origin does not take the unwrapped value below zero.
        offset = (1L << 32) + randomOffset;
    }

    /// <summary>
    /// Takes the capture time of a source frame written at <paramref name="now"/>. False when the frame is not later than
    /// the last one and the source has not restarted: it is dropped.
    /// </summary>
    public bool TryAccept(TimeSpan capture, long now, out bool restarted)
    {
        restarted = false;
        if (!started)
        {
            Start(capture, now);
            return true;
        }

        TimeSpan drift = capture - originCapture - time.GetElapsedTime(originTicks, now);
        if (drift.Duration() > RestartDrift)
        {
            // The next timestamp is the last one plus the elapsed clock time.
            long next = sent ? lastRtp + Math.Max(1, ToRtp(time.GetElapsedTime(lastRtpTicks, now))) : offset + ToRtp(capture);
            offset = next - ToRtp(capture);
            originCapture = capture;
            originTicks = now;
            originWall = time.GetUtcNow();
            lastCapture = capture;
            restarted = true;
            return true;
        }

        if (capture <= lastCapture)
        {
            return false;
        }

        lastCapture = capture;
        return true;
    }

    /// <summary>Gets a value indicating whether a timestamp was given to a frame yet.</summary>
    public bool HasSent => sent;

    /// <summary>The timestamp of a source frame sent for the first time.</summary>
    public uint Assign(TimeSpan capture, long now)
    {
        long rtp = offset + ToRtp(capture);
        return Commit(sent ? Math.Max(rtp, lastRtp + 1) : rtp, now);
    }

    /// <summary>The timestamp of a frame sent again: the last one plus the time since.</summary>
    public uint AssignRepeat(long now) => Commit(lastRtp + Math.Max(1, ToRtp(time.GetElapsedTime(lastRtpTicks, now))), now);

    /// <summary>The timestamp of the instant <paramref name="at"/>, for a sender report.</summary>
    public bool TryGetRtpTimestamp(DateTimeOffset at, out uint rtpTimestamp)
    {
        rtpTimestamp = started ? unchecked((uint)(offset + ToRtp(originCapture + (at - originWall)))) : 0;
        return started;
    }

    private void Start(TimeSpan capture, long now)
    {
        started = true;
        originCapture = capture;
        originTicks = now;
        originWall = time.GetUtcNow();
        lastCapture = capture;
    }

    private uint Commit(long rtp, long now)
    {
        lastRtp = rtp;
        lastRtpTicks = now;
        sent = true;
        return unchecked((uint)rtp);
    }

    // Whole ticks, so that no resolution is lost (libwebrtc rounds to 1 ms).
    private static long ToRtp(TimeSpan span) => (long)((Int128)span.Ticks * ClockRate / TimeSpan.TicksPerSecond);
}
