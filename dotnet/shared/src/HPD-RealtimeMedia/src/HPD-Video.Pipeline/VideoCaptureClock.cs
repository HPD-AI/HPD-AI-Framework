#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// The RTP timeline of the video sent. It has two parts that are kept apart (design V-S5 section 5.1). The <em>line</em>, which
/// sender reports are written from, is RTP time against the machine's monotonic clock: a random offset plus the time since the
/// first frame, at 90 kHz. It is fixed with the first frame and never moves, since a receiver fits a line through several reports
/// and reads a correction as another clock rate (RFC 3550 section 6.4.1). Only the <em>frame timestamps</em> follow the source:
/// they keep the spacing of its capture times and are held near the line. Not safe for concurrent use.
/// </summary>
internal sealed class VideoCaptureClock
{
    public const int ClockRate = 90_000;

    // A frame whose source timestamp is further from the line than this is not corrected: the source is mapped anew.
    private const long MaxErrorUnits = ClockRate / 10;

    // The part of the time since the last frame that is taken out of the error with each frame: 2 percent, which removes
    // 100 ms in about 5 s of video and is far more than any clock drifts.
    private const long SlewDivisor = 50;

    private readonly TimeProvider time;

    // Above 2^32, so a capture time before the origin does not take the unwrapped value below zero.
    private readonly long offset;
    private long originTicks;
    private bool started;

    // The source's mapping: the capture time that goes with a timestamp.
    private bool mapped;
    private TimeSpan sourceOrigin;
    private long sourceRtp;
    private long lastLine;

    // The last timestamp given to a frame that was sent, unwrapped.
    private long lastRtp;
    private bool sent;

    /// <summary>Creates the clock.</summary>
    /// <param name="time">The clock of the transport that sends: reports ask with its timestamps.</param>
    /// <param name="randomOffset">The random part of the first timestamp (RFC 3550 section 5.1).</param>
    public VideoCaptureClock(TimeProvider time, uint randomOffset)
    {
        this.time = time;
        offset = (1L << 32) + randomOffset;
    }

    /// <summary>Gets a value indicating whether a timestamp was given to a frame yet.</summary>
    public bool HasSent => sent;

    /// <summary>
    /// Gives a source frame written now its timestamp, unwrapped. A frame without a capture time was captured now. Every frame
    /// gets one, whatever its capture time does.
    /// </summary>
    public long Map(TimeSpan? capture)
    {
        long now = time.GetTimestamp();
        if (!started)
        {
            started = true;
            originTicks = now;
        }

        long line = Line(now);
        if (capture is not { } captured)
        {
            mapped = false;
            lastLine = line;
            return line;
        }

        long target = mapped ? sourceRtp + ToRtp(captured - sourceOrigin) : line;
        long error = line - target;
        if (!mapped || Math.Abs(error) > MaxErrorUnits)
        {
            // The source starts, or starts again, at the line's present.
            mapped = true;
            sourceOrigin = captured;
            sourceRtp = line;
            lastLine = line;
            return line;
        }

        long step = Math.Max(1, (line - lastLine) / SlewDivisor);
        long correction = Math.Clamp(error, -step, step);
        sourceRtp += correction;
        lastLine = line;
        return target + correction;
    }

    /// <summary>The timestamp of a source frame sent for the first time: its own, at least one tick after the last.</summary>
    public uint Assign(long rtp) => Commit(sent ? Math.Max(rtp, lastRtp + 1) : rtp);

    /// <summary>The timestamp of a frame sent again, which shows what the source shows now: the line's present.</summary>
    public uint AssignRepeat() => Assign(Line(time.GetTimestamp()));

    /// <summary>The timestamp of the line at <paramref name="timestamp"/>, for a sender report.</summary>
    public bool TryGetRtpTimestamp(long timestamp, out uint rtpTimestamp)
    {
        rtpTimestamp = started ? unchecked((uint)Line(timestamp)) : 0;
        return started;
    }

    private long Line(long timestamp) => offset + ToRtp(time.GetElapsedTime(originTicks, timestamp));

    private uint Commit(long rtp)
    {
        lastRtp = rtp;
        sent = true;
        return unchecked((uint)rtp);
    }

    // Whole ticks, so that no resolution is lost (libwebrtc rounds to 1 ms).
    private static long ToRtp(TimeSpan span) => (long)((Int128)span.Ticks * ClockRate / TimeSpan.TicksPerSecond);
}
