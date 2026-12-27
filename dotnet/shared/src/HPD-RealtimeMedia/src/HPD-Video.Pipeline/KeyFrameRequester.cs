#nullable enable

namespace HPD.Video.Pipeline;

/// <summary>
/// The one state of design section 5.5: the picture needs a keyframe, and why. It says when a picture loss indication is
/// due and when to look again. Only a decoded keyframe ends it, or, when a missing packet was the only reason, the repair
/// of that packet. It has no thread and no clock: every call that depends on time carries it. Not safe for concurrent use.
/// </summary>
internal sealed class KeyFrameRequester
{
    // Before a round trip is measured, and the bounds of the wait for repair: three round trips let a NACK be answered twice.
    public static readonly TimeSpan UnmeasuredRepairWait = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan MinRepairWait = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaxRepairWait = TimeSpan.FromSeconds(1);

    // The transport sends one indication at most this often, or every round trip when that is longer.
    public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(200);

    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan StallTime = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan SilenceTime = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan KeyFrameGap = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan MaxKeyFrameArrival = TimeSpan.FromSeconds(3);

    // When the transport sent nothing for a request that is due: its limit, or no source yet.
    private static readonly TimeSpan RetryAfterRefusal = TimeSpan.FromMilliseconds(50);

    private int reasons;
    private VideoKeyFrameRequestReason latest;

    private long? blocker;
    private TimeSpan blockedSince;
    private TimeSpan? undecodedSince;

    private TimeSpan? lastPacket;
    private TimeSpan? lastKeyFramePacket;
    private long keyFrameNumber;
    private TimeSpan keyFrameStarted;
    private long endedKeyFrame;

    private TimeSpan? lastSent;
    private TimeSpan retryAt;
    private TimeSpan backoff;

    private bool oversize;
    private int refusedWidth;
    private int refusedHeight;

    /// <summary>Gets or sets whether the peer can be asked at all: it negotiated <c>nack pli</c>.</summary>
    public bool CanAsk { get; set; } = true;

    /// <summary>Gets a value indicating whether the picture needs a keyframe.</summary>
    public bool IsNeeded => reasons != 0;

    /// <summary>Gets a value indicating whether the stream is beyond what the decoder takes, so that nothing is asked.</summary>
    public bool IsOversize => oversize;

    public bool Has(VideoKeyFrameRequestReason reason) => (reasons & Bit(reason)) != 0;

    /// <summary>Forgets everything about the stream; what was sent still limits the next request.</summary>
    public void Reset()
    {
        reasons = 0;
        blocker = null;
        undecodedSince = null;
        lastPacket = null;
        lastKeyFramePacket = null;
        keyFrameNumber = 0;
        endedKeyFrame = 0;
        backoff = TimeSpan.Zero;
        oversize = false;
        retryAt = TimeSpan.Zero;
    }

    public void Need(VideoKeyFrameRequestReason reason)
    {
        reasons |= Bit(reason);
        latest = reason;
    }

    /// <summary>Takes note of a packet of the stream.</summary>
    /// <param name="now">The time.</param>
    /// <param name="awaited">Whether it holds media that was not decoded yet; padding and old packets are not.</param>
    /// <param name="keyFrame">The number of the keyframe it belongs to, or zero.</param>
    /// <returns>True when a deadline may have changed.</returns>
    public bool OnPacket(TimeSpan now, bool awaited, long keyFrame)
    {
        bool changed = lastPacket is not { } last || (reasons != 0 && now - last >= SilenceTime);
        lastPacket = now;
        if (awaited && undecodedSince is null)
        {
            undecodedSince = now;
            changed = true;
        }

        if (keyFrame != 0 && keyFrame != endedKeyFrame)
        {
            if (keyFrame != keyFrameNumber)
            {
                keyFrameNumber = keyFrame;
                keyFrameStarted = now;
            }

            lastKeyFramePacket = now;
        }

        return changed;
    }

    /// <summary>
    /// The keyframe that was arriving is whole, or was given up: there is nothing to wait for any more, whatever more of it
    /// comes.
    /// </summary>
    public void KeyFrameEnded()
    {
        endedKeyFrame = keyFrameNumber;
        lastKeyFramePacket = null;
    }

    /// <summary>A keyframe began to arrive: one that is not known to be too large ends the oversize state.</summary>
    public void OnKeyFrameBegan(int width, int height)
    {
        if (oversize && !(width >= refusedWidth && height >= refusedHeight))
        {
            oversize = false;
        }
    }

    /// <summary>The decoder refused a size. Nothing is asked until a keyframe that may fit begins.</summary>
    public void RefuseSize(int width, int height)
    {
        oversize = true;

        // A size that is not said is never known to be too large.
        refusedWidth = width > 0 ? width : int.MaxValue;
        refusedHeight = height > 0 ? height : int.MaxValue;
    }

    /// <summary>
    /// A keyframe arrived and could not be decoded: the indications after the last one are spaced further apart, so that a
    /// sender whose keyframes never decode is not asked without end.
    /// </summary>
    public void OnKeyFrameUndecodable() =>
        backoff = backoff == TimeSpan.Zero ? FirstBackoff : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));

    /// <summary>A frame was decoded.</summary>
    public void OnDecoded(bool keyFrame)
    {
        undecodedSince = null;
        backoff = TimeSpan.Zero;
        if (keyFrame)
        {
            reasons = 0;
            oversize = false;
        }
    }

    /// <summary>
    /// Says what keeps the next frame from being decoded now: the first missing sequence number, or a negative number for a
    /// keyframe that waits for its parameter sets; null for neither.
    /// </summary>
    public void OnBlocked(long? blocking, TimeSpan now)
    {
        if (blocking == blocker)
        {
            return;
        }

        // The packet that was waited for is no longer in the way. A wait that was only for it ends with it.
        blocker = blocking;
        blockedSince = now;
        if (reasons == Bit(VideoKeyFrameRequestReason.MissingPackets))
        {
            reasons = 0;
        }
    }

    /// <summary>Turns the waits that have run out into reasons, and says whether an indication is due.</summary>
    public bool IsDue(TimeSpan now, TimeSpan? roundTrip, out VideoKeyFrameRequestReason reason)
    {
        if (blocker is not null && !Has(VideoKeyFrameRequestReason.MissingPackets) && now - blockedSince >= RepairWait(roundTrip))
        {
            Need(VideoKeyFrameRequestReason.MissingPackets);
        }

        if (undecodedSince is { } since && !Has(VideoKeyFrameRequestReason.Stalled) && now - since >= StallTime)
        {
            Need(VideoKeyFrameRequestReason.Stalled);
        }

        reason = latest;
        return DueAt(roundTrip) is { } due && now >= due && !IsPaused(now, out _);
    }

    public void Sent(TimeSpan now)
    {
        lastSent = now;
        retryAt = TimeSpan.Zero;
    }

    public void NotSent(TimeSpan now) => retryAt = now + RetryAfterRefusal;

    /// <summary>Returns when to look again, after <see cref="IsDue"/> at this time; null when only a packet can change anything.</summary>
    public TimeSpan? NextAt(TimeSpan now, TimeSpan? roundTrip)
    {
        TimeSpan? next = null;
        if (blocker is not null && !Has(VideoKeyFrameRequestReason.MissingPackets))
        {
            next = blockedSince + RepairWait(roundTrip);
        }

        if (undecodedSince is { } since && !Has(VideoKeyFrameRequestReason.Stalled))
        {
            next = Earlier(next, since + StallTime);
        }

        if (DueAt(roundTrip) is { } due)
        {
            if (!IsPaused(now, out TimeSpan? until))
            {
                next = Earlier(next, due);
            }
            else if (until is { } end)
            {
                next = Earlier(next, due > end ? due : end);
            }
        }

        return next;
    }

    public static TimeSpan RepairWait(TimeSpan? roundTrip) => roundTrip is { } rtt
        ? TimeSpan.FromTicks(Math.Clamp(3 * rtt.Ticks, MinRepairWait.Ticks, MaxRepairWait.Ticks))
        : UnmeasuredRepairWait;

    private static TimeSpan Earlier(TimeSpan? a, TimeSpan b) => a is { } value && value < b ? value : b;

    private static int Bit(VideoKeyFrameRequestReason reason) => 1 << (int)reason;

    // When the next indication may go, when one is wanted at all.
    private TimeSpan? DueAt(TimeSpan? roundTrip)
    {
        if (reasons == 0 || oversize || !CanAsk)
        {
            return null;
        }

        TimeSpan due = retryAt;
        if (lastSent is { } sent)
        {
            TimeSpan interval = roundTrip is { } rtt && rtt > MinInterval ? rtt : MinInterval;
            due = sent + interval > due ? sent + interval : due;
        }

        if (backoff > TimeSpan.Zero && lastSent is { } last)
        {
            due = last + backoff > due ? last + backoff : due;
        }

        return due;
    }

    // Design section 5.5: not while a keyframe is arriving, and not while nothing arrives at all.
    private bool IsPaused(TimeSpan now, out TimeSpan? until)
    {
        until = null;
        if (lastPacket is not { } last || now - last >= SilenceTime)
        {
            return true;
        }

        if (lastKeyFramePacket is { } key && now - key < KeyFrameGap && now - keyFrameStarted < MaxKeyFrameArrival)
        {
            TimeSpan gapEnd = key + KeyFrameGap;
            TimeSpan limit = keyFrameStarted + MaxKeyFrameArrival;
            until = gapEnd < limit ? gapEnd : limit;
            return true;
        }

        return false;
    }
}
