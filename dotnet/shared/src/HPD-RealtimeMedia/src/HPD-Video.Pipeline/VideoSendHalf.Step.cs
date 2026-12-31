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

    // Design V-S6 section 4.4: a server drops a size that goes quiet. Each of several sizes then has 16 pictures a second, which keeps it
    // above the 15 the server was measured to need, and the smallest alone a little over 4.
    private static readonly TimeSpan SizeAliveRepeat = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 16);
    private static readonly TimeSpan LoneSizeAliveRepeat = TimeSpan.FromMilliseconds(240);

    // How often a wait that nothing signals is looked at again: the keys of the transport, a keyframe leaving the pacer.
    private static readonly TimeSpan PausedPoll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan QueuedKeyFramePoll = TimeSpan.FromMilliseconds(10);

    private bool paused;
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
            stepping = false;

            // Without a thread nobody else closes a half that was stopped from its own step.
            if (closed && stepped)
            {
                Close();
            }
        }
    }

    private long? Run()
    {
        long now = time.GetTimestamp();
        ApplyMap();
        RtpSenderAllocation? allocation = sender.Allocation;
        bool pause = allocation is not { Paused: false } || !sender.CanSend;
        if (Several)
        {
            int width = 0;
            int height = 0;
            lock (gate)
            {
                if (kept is { } waiting)
                {
                    (width, height) = (waiting.Frame.Format.Width, waiting.Frame.Format.Height);
                }
            }

            if (width != 0)
            {
                SuspendTooSmall(width, height);
            }
        }

        bool changed;
        lock (gate)
        {
            changed = pause != paused && kept is not null;
            if (changed)
            {
                paused = pause;
            }
        }

        int smallestOn = FollowLayers(allocation);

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

            long next = DueLocked(now);
            if (next > now)
            {
                return next;
            }
        }

        // The smallest size that is on goes on while the pacer holds more of a larger one.
        TimeSpan queued = sender.QueuedDuration(smallestOn);
        OwnedVideoFrame frame = default;
        long rtp = 0;
        bool first = false;
        bool taken = false;
        bool skipped = false;
        long due;
        lock (gate)
        {
            if (kept is not { } waiting)
            {
                return null;
            }

            bool needed = KeyFrameNeededLocked();
            if (!needed && queued > options.MaxSendQueue)
            {
                if (fresh)
                {
                    fresh = false;
                    statistics.FramesSkippedQueue++;
                    skipped = true;
                    repeatAt = now + Ticks(RepeatAfter(true));
                }
                else
                {
                    // Only the repeat waits: a new frame or a keyframe does not.
                    repeatAt = now + Ticks(Longer(queued - options.MaxSendQueue, QueuedKeyFramePoll));
                }
            }
            else if (fresh && !admitted && !TakeAtFrameRateLocked(keptPace))
            {
                fresh = false;
                statistics.FramesSkippedFrameRate++;
                skipped = true;
                repeatAt = now + Ticks(RepeatAfter(true));
            }
            else
            {
                admitted = true;
                frame = waiting;
                rtp = keptRtp;
                first = fresh;
                kept = null;
                fresh = false;
                taken = true;
                encodingPicture = picture;
            }

            due = DueLocked(now);
        }

        if (!taken)
        {
            if (skipped)
            {
                metrics.SendDropped();
            }

            return due;
        }

        // What stays when the encoding throws, from a call of the application's or of the transport.
        Outcome outcome = Outcome.Failed;
        try
        {
            outcome = Encode(frame.Frame, first, rtp, allocation!.Value, now);
        }
        finally
        {
            Return(frame, first, outcome, now);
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
            if (KeyFrameNeededLocked())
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
    private void Return(in OwnedVideoFrame frame, bool first, Outcome outcome, long now)
    {
        bool keep;
        lock (gate)
        {
            // The peer may have part of it: a keyframe follows, made from this frame if no new one comes.
            if (outcome == Outcome.Failed)
            {
                foreach (VideoSendLayer layer in layers)
                {
                    layer.Broken = true;
                }

                attemptedAt = now;
                repeatAt = now + Ticks(RepeatAfter(false));
            }

            // A frame in the encoder while the half is stopped is still the newest picture, for who takes it.
            keep = outcome != Outcome.Unusable && kept is null && encodingPicture == picture && (!closed || (handOver && !released));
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

    // Says which sizes are sent now, and returns the first of them, the smallest.
    private int FollowLayers(RtpSenderAllocation? allocation)
    {
        int first = -1;
        foreach (VideoSendLayer layer in layers)
        {
            // A lone encoding is on whenever the sender is not paused, which the step has seen to.
            bool on = !Several ||
                (allocation is { } given && layer.Index < given.EncodingCount && !given.GetEncoding(layer.Index).Paused && !sender.IsSuspended(layer.Index));
            uint current = sender.CurrentEncoding(layer.Index).Ssrc!.Value;
            lock (gate)
            {
                // A size that comes back starts with a key frame: a server switches to it at one only.
                if (on && !layer.On && Several)
                {
                    layer.Broken = true;
                }

                layer.On = on;

                // A replaced SSRC discarded what was queued: nothing before is there to refer to.
                if (current != layer.Ssrc)
                {
                    layer.Broken |= layer.Ssrc != 0;
                    layer.Ssrc = current;
                }
            }

            first = on && first < 0 ? layer.Index : first;
        }

        return Math.Max(first, 0);
    }

    private bool KeyFrameNeededLocked()
    {
        foreach (VideoSendLayer layer in layers)
        {
            if (layer.On && !layer.Unusable && layer.NeedsKeyFrame)
            {
                return true;
            }
        }

        return false;
    }

    // Whether repeats are made to keep the sizes alive, and how far apart.
    private bool KeepingSizesAlive(out TimeSpan repeat)
    {
        repeat = default;
        if (!keepSizesAlive || !Several)
        {
            return false;
        }

        int on = 0;
        lock (gate)
        {
            foreach (VideoSendLayer layer in layers)
            {
                on += layer.On ? 1 : 0;
            }
        }

        repeat = on > 1 ? SizeAliveRepeat : LoneSizeAliveRepeat;
        return on > 0;
    }

    private TimeSpan RepeatAfter(bool soon) => KeepingSizesAlive(out TimeSpan repeat) ? repeat : soon ? FirstRepeatAfter : NextRepeatAfter;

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

        /// <summary>The step threw; the frame stays.</summary>
        Failed,
    }
}
