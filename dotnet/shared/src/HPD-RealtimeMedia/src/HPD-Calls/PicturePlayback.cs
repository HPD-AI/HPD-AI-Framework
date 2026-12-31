#nullable enable

using HPD.Audio.Primitives;
using HPD.Video.Primitives;

namespace HPD.Calls;

/// <summary>
/// The picture of one <see cref="Call.PlayAsync"/> or <see cref="Call.PlayScreenAsync"/> (design V-S5 section 5.2). It reads the video source on a task of its own,
/// so that the voice never waits for it, and hands each frame to its <see cref="CallVideo"/> once the audio sample its
/// <see cref="VideoFrame.CaptureTime"/> names has left.
/// </summary>
/// <remarks>
/// The position is the run's own, not <see cref="AudioPlayback.Played"/>, which other writers move too: for each audio frame
/// written it keeps where the frame ends on the playback timeline and where it ends in the run's audio. While nothing forwards
/// the audio (the call does not send it, or the outbound path is not open) the position moves with the machine's clock instead,
/// never past the audio written and not while the playback is paused.
/// </remarks>
internal sealed class PicturePlayback
{
    // How often a waiting frame looks whether its sample has left; far inside the 20 ms of one audio frame.
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(5);

    // How long the end of a run waits for a read it cancelled, so that a source that honours the token is free again when the
    // result is there. A source that ignores the token is left behind; what it yields later is disposed.
    private static readonly TimeSpan CancelGrace = TimeSpan.FromMilliseconds(100);

    // Audio frames written and not yet left: the outbound path queues 200 ms, ten frames.
    private const int Pending = 64;

    private readonly CallAudio voice;
    private readonly CallVideo target;
    private readonly IVideoSource source;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stop = new();
    private readonly Lock gate = new();
    private readonly long[] timelineEnds = new long[Pending];
    private readonly long[] runEnds = new long[Pending];
    private AudioPlayback.PlaybackRun? run;
    private CancellationToken runToken;
    private ValueTask<OwnedVideoFrame?> first;
    private Task? pump;
    private int head;
    private int count;
    private long position;
    private long written;
    private bool clocking;
    private long anchorPosition;
    private long anchorTimestamp;
    private TimeSpan anchorPaused;
    private long finalPosition;
    private volatile bool ending;
    private volatile bool stopped;

    private PicturePlayback(Call call, CallAudio voice, CallVideo target, IVideoSource source)
    {
        this.voice = voice;
        this.target = target;
        this.source = source;
        clock = call.Clock;
    }

    /// <summary>Gets a value indicating whether no further frame of this run may be sent.</summary>
    public bool Stopped => stopped || run is { Cleared: true } || runToken.IsCancellationRequested;

    /// <summary>
    /// Starts the read of the first frame, on the caller's thread so that a frame already there is checked before any audio
    /// is queued.
    /// </summary>
    /// <exception cref="ArgumentException">The frame that was there has no capture time.</exception>
    public static PicturePlayback Open(Call call, CallAudio voice, CallVideo target, IVideoSource source)
    {
        var picture = new PicturePlayback(call, voice, target, source);
        ValueTask<OwnedVideoFrame?> read = source.ReadAsync(picture.stop.Token);
        if (read.IsCompletedSuccessfully)
        {
            OwnedVideoFrame? frame = read.Result;
            if (frame is { Frame.CaptureTime: null } untimed)
            {
                untimed.Dispose();
                throw Untimed();
            }

            read = new ValueTask<OwnedVideoFrame?>(frame);
        }

        picture.first = read;
        return picture;
    }

    private static ArgumentException Untimed() => new(
        "The first video frame has no CaptureTime; a frame's CaptureTime counts from the first audio sample of the playback.",
        nameof(source));

    /// <summary>Follows the audio run that started, and starts taking frames.</summary>
    public void Start(AudioPlayback.PlaybackRun audio)
    {
        run = audio;
        runToken = audio.Token;
        target.BeginPlayback();
        ValueTask<OwnedVideoFrame?> read = first;
        first = default;
        pump = Task.Run(() => PumpAsync(read));
    }

    /// <summary>Records an audio frame just written: the run's audio now ends at <paramref name="runEnd"/>.</summary>
    public void Written(long runEnd)
    {
        bool forwarding = voice.IsForwarding;
        long timelineEnd = forwarding ? voice.Playback.Written.Ticks : 0;

        // Before the new end is known, so that a clock that ran out of audio stops at the old one.
        _ = Position();
        lock (gate)
        {
            written = runEnd;
            if (!forwarding || clocking)
            {
                return;
            }

            // An end at or before an earlier one says the timeline went back (a pause took audio back, or the outbound path
            // was replaced): what was recorded there will not leave.
            long halfFrame = TimeSpan.TicksPerMillisecond * 10;
            while (count > 0 && timelineEnds[(head + count - 1) % Pending] >= timelineEnd - halfFrame)
            {
                count--;
            }

            if (count == Pending)
            {
                head = (head + 1) % Pending;
                count--;
            }

            int tail = (head + count) % Pending;
            timelineEnds[tail] = timelineEnd;
            runEnds[tail] = runEnd;
            count++;
        }
    }

    /// <summary>Waits, when the audio goes unheard, until the machine's clock has reached the end of what was written.</summary>
    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            long now = Position();
            TimeSpan left;
            lock (gate)
            {
                if (!clocking || now >= written)
                {
                    return;
                }

                left = TimeSpan.FromTicks(written - now);
            }

            await Task.Delay(left, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends the picture: with <paramref name="completed"/> a waiting frame whose sample has left still goes, else nothing
    /// does. The waiting frames are disposed and the read is cancelled.
    /// </summary>
    public async Task FinishAsync(bool completed)
    {
        if (completed)
        {
            finalPosition = Position();
        }
        else
        {
            stopped = true;
        }

        ending = true;
        try
        {
            // Inside the try: a source's cancellation callback runs here, and may throw.
            stop.Cancel();
            await pump!.WaitAsync(CancelGrace, clock).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!pump!.IsCompleted)
        {
            _ = pump.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }
        finally
        {
            // Before the video is the application's again: a frame that an abandoned read yields later is not sent.
            stopped = true;
            target.EndPlayback();
        }
    }

    // How much of the run's audio has left.
    private long Position()
    {
        bool forwarding = voice.IsForwarding;

        // Read outside the gate: the outbound path's lock is taken for it, and a clear arrives under that lock.
        long played = forwarding ? voice.Playback.Played.Ticks : 0;
        lock (gate)
        {
            if (!forwarding)
            {
                long now = clock.GetTimestamp();
                if (!clocking)
                {
                    clocking = true;
                    count = 0;
                    Anchor(now);
                }

                long reached = anchorPosition +
                    (clock.GetElapsedTime(anchorTimestamp, now) - (run!.PausedTime - anchorPaused)).Ticks;
                if (reached >= written)
                {
                    position = Math.Max(position, written);
                    Anchor(now);
                }
                else
                {
                    position = Math.Max(position, reached);
                }

                return position;
            }

            clocking = false;
            while (count > 0 && timelineEnds[head] <= played)
            {
                position = Math.Max(position, runEnds[head]);
                head = (head + 1) % Pending;
                count--;
            }

            if (count > 0)
            {
                // Part of the oldest frame may have left, as with packets shorter than a frame.
                position = Math.Max(position, runEnds[head] - (timelineEnds[head] - played));
            }

            return position;
        }
    }

    private void Anchor(long now)
    {
        anchorPosition = position;
        anchorTimestamp = now;
        anchorPaused = run!.PausedTime;
    }

    private bool IsDue(TimeSpan captureTime) =>
        !Stopped && captureTime.Ticks < (ending ? finalPosition : Position());

    // Holds at most one frame while it waits, and none while a read is pending.
    private async Task PumpAsync(ValueTask<OwnedVideoFrame?> read)
    {
        using var timer = new PeriodicTimer(Tick, clock);
        CancellationToken token = stop.Token;
        OwnedVideoFrame? held = null;
        try
        {
            held = await read.ConfigureAwait(false);
            if (held is { Frame.CaptureTime: null })
            {
                // The voice did not wait for it, so this is thrown as a failure of the source is: once the voice has played.
                throw Untimed();
            }

            while (held is { } frame)
            {
                if (frame.Frame.CaptureTime is not { } captureTime)
                {
                    held = null;
                    frame.Dispose();
                    if (ending)
                    {
                        return;
                    }

                    held = await source.ReadAsync(token).ConfigureAwait(false);
                    continue;
                }

                while (!ending && !IsDue(captureTime))
                {
                    try
                    {
                        await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ending)
                    {
                    }
                }

                if (!IsDue(captureTime))
                {
                    return;
                }

                // A late frame is skipped when a newer one that is due already waits.
                ValueTask<OwnedVideoFrame?> next = source.ReadAsync(token);
                if (next.IsCompletedSuccessfully)
                {
                    OwnedVideoFrame? newer = next.Result;
                    held = newer;
                    if (newer is { Frame.CaptureTime: { } newerTime } && IsDue(newerTime))
                    {
                        frame.Dispose();
                    }
                    else
                    {
                        Send(frame);
                    }
                }
                else
                {
                    held = null;
                    try
                    {
                        Send(frame);
                    }
                    catch
                    {
                        _ = DisposeWhenReadAsync(next);
                        throw;
                    }

                    held = await next.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            held?.Dispose();
        }
    }

    private static async Task DisposeWhenReadAsync(ValueTask<OwnedVideoFrame?> read) => (await read.ConfigureAwait(false))?.Dispose();

    // Stamped with the time it leaves, on the machine's clock, which the sender's timestamps follow.
    private void Send(in OwnedVideoFrame frame) => target.WritePlayback(
        new OwnedVideoFrame
        {
            Frame = frame.Frame with { CaptureTime = clock.GetElapsedTime(0, clock.GetTimestamp()) },
            Lease = frame.Lease
        },
        this);
}
