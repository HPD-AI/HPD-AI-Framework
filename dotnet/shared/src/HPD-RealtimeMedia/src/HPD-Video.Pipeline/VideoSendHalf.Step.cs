#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

// When a frame is taken, skipped or sent again (design sections 6.1 and 6.2).
internal sealed partial class VideoSendHalf
{
    private static readonly TimeSpan KeyFrameFromKeptAfter = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan FirstRepeatAfter = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan NextRepeatAfter = TimeSpan.FromSeconds(1);

    // How often a wait that nothing signals is looked at again: the keys of the transport, a keyframe leaving the pacer.
    private static readonly TimeSpan PausedPoll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan QueuedKeyFramePoll = TimeSpan.FromMilliseconds(10);

    private bool paused;
    private uint ssrc;
    private long repeatAt;
    private long holdUntil;
    private long? attemptedAt;

    // The frame rate held: the next frame is taken from this capture time on.
    private TimeSpan? frameDue;
    private TimeSpan? takenCapture;
    private TimeSpan? takenInterval;

    /// <inheritdoc />
    public long? Step()
    {
        lock (gate)
        {
            if (closed)
            {
                return null;
            }

            stepping = true;
        }

        try
        {
            return Run();
        }
        finally
        {
            TaskCompletionSource? end;
            lock (gate)
            {
                stepping = false;
                end = stopped;
            }

            end?.SetResult();
        }
    }

    private long? Run()
    {
        long now = time.GetTimestamp();
        ApplyMap();
        RtpSenderAllocation? allocation = sender.Allocation;
        bool pause = allocation is not { Paused: false } || !sender.CanSend;
        uint current = sender.Ssrc;
        bool changed;
        lock (gate)
        {
            changed = pause != paused && kept is not null;
            if (changed)
            {
                paused = pause;
            }

            // A replaced SSRC discarded what was queued: nothing before is there to refer to.
            if (current != ssrc)
            {
                broken |= ssrc != 0;
                ssrc = current;
            }
        }

        if (changed)
        {
            if (pause)
            {
                VideoPipelineLog.SendPaused(logger);
            }
            else
            {
                VideoPipelineLog.SendResumed(logger);
            }
        }

        if (!map.CanSend)
        {
            return null;
        }

        lock (gate)
        {
            if (kept is null)
            {
                return null;
            }

            if (pause)
            {
                return now + Ticks(PausedPoll);
            }

            long due = DueLocked(now);
            if (due > now)
            {
                return due;
            }
        }

        TimeSpan queued = sender.QueuedDuration;
        OwnedVideoFrame frame;
        TimeSpan capture;
        bool first;
        lock (gate)
        {
            if (kept is not { } waiting)
            {
                return null;
            }

            bool needed = broken || requested || forced;
            if (!needed && queued > options.MaxSendQueue)
            {
                if (fresh)
                {
                    fresh = false;
                    statistics = statistics with { FramesSkippedQueue = statistics.FramesSkippedQueue + 1 };
                    repeatAt = now + Ticks(FirstRepeatAfter);
                }
                else
                {
                    // Only the repeat waits: a new frame or a keyframe does not.
                    repeatAt = now + Ticks(Longer(queued - options.MaxSendQueue, QueuedKeyFramePoll));
                }

                return DueLocked(now);
            }

            if (fresh && !admitted && !TakeAtFrameRateLocked(keptCapture))
            {
                fresh = false;
                statistics = statistics with { FramesSkippedFrameRate = statistics.FramesSkippedFrameRate + 1 };
                repeatAt = now + Ticks(FirstRepeatAfter);
                return DueLocked(now);
            }

            admitted = true;
            frame = waiting;
            capture = keptCapture;
            first = fresh;
            kept = null;
            fresh = false;
        }

        Outcome outcome = Outcome.Unusable;
        try
        {
            outcome = Encode(frame.Frame, first, capture, allocation!.Value, now);
        }
        finally
        {
            Return(frame, first, outcome);
        }

        lock (gate)
        {
            return kept is null ? null : DueLocked(now);
        }
    }

    // When the kept frame is next to be encoded; now or earlier when at once.
    private long DueLocked(long now)
    {
        long due = now;
        if (!fresh)
        {
            due = repeatAt;
            if (broken || requested || forced)
            {
                // The keyframe is made from the kept frame when no new one comes.
                due = sourceAt + Ticks(KeyFrameFromKeptAfter);
                if (attemptedAt is { } last)
                {
                    due = Math.Max(due, last + Ticks(KeyFrameFromKeptAfter));
                }
            }
        }

        return Math.Max(due, holdUntil);
    }

    // A newer frame may have come meanwhile; it takes the place of this one.
    private void Return(in OwnedVideoFrame frame, bool first, Outcome outcome)
    {
        bool keep;
        lock (gate)
        {
            keep = outcome != Outcome.Unusable && kept is null && !closed;
            if (keep)
            {
                kept = frame;
                fresh = first && outcome == Outcome.Deferred;
            }
        }

        if (!keep)
        {
            frame.Dispose();
        }
    }

    private bool TakeAtFrameRateLocked(TimeSpan capture)
    {
        TimeSpan interval = TimeSpan.FromSeconds(1 / targetFrameRate);
        if (frameDue is { } due && capture + (interval / 4) < due)
        {
            return false;
        }

        // A source that fell behind starts its pace again; one that keeps it is held to the average.
        frameDue = (frameDue is { } planned && capture - planned < interval ? planned : capture) + interval;
        if (takenCapture is { } last)
        {
            takenInterval = Smooth(takenInterval, capture - last);
        }

        takenCapture = capture;
        return true;
    }

    private void ResetPaceLocked()
    {
        frameDue = null;
        takenCapture = null;
    }

    private static TimeSpan Longer(TimeSpan left, TimeSpan right) => left > right ? left : right;

    private long Ticks(TimeSpan span) => (long)((Int128)span.Ticks * time.TimestampFrequency / TimeSpan.TicksPerSecond);

    private enum Outcome
    {
        /// <summary>The frame was given to the encoder.</summary>
        Encoded,

        /// <summary>A queued keyframe has to leave first; the frame waits.</summary>
        Deferred,

        /// <summary>The frame cannot be encoded and is not kept.</summary>
        Unusable,
    }
}
