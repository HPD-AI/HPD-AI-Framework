#nullable enable

using HPD.Video.Primitives;

namespace HPD.Calls;

/// <summary>
/// The clock of one pair of sound and picture that are sent on a call: from a sound's <see cref="VideoFrame.CaptureTime"/> to
/// the moment it left, so that a picture can wait for the sound of its moment (design V-S8 section 4.4).
/// <see cref="Call.PlayAsync"/> and <see cref="Call.PlayScreenAsync"/> use it for their picture, a bridge for each pair it
/// passes on.
/// </summary>
/// <remarks>
/// Who writes the sound tells the clock where each piece ends (<see cref="Written"/>, <see cref="Dropped"/>), in the capture
/// times the pictures carry; the clock keeps where that end falls on the sound's playback timeline
/// (<see cref="AudioPlayback"/>). All members may be called from any thread; nothing is allocated after the constructor.
/// </remarks>
public sealed class PairClock
{
    /// <summary>How often a waiting picture looks whether its sound has left; far inside the 20 ms of one audio frame.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(5);

    /// <summary>A sound that has paused for longer, as with DTX or a mute, is not waited for.</summary>
    public static readonly TimeSpan SoundPause = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest a picture waits for its sound.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMilliseconds(500);

    // Pieces written and not yet left: the outbound path queues 200 ms, ten frames of 20 ms or twenty of 10.
    private const int Pending = 64;

    private readonly CallAudio sound;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();
    private readonly long[] timelineEnds = new long[Pending];
    private readonly long[] captureEnds = new long[Pending];
    private int head;
    private int count;
    private long left;
    private long newest;
    private long newestAt;
    private bool heard;

    /// <summary>Makes the clock of one pair.</summary>
    /// <param name="sound">The audio the pair's sound is written to.</param>
    /// <param name="clock">The clock the limits are measured with.</param>
    public PairClock(CallAudio sound, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(sound);
        ArgumentNullException.ThrowIfNull(clock);
        this.sound = sound;
        this.clock = clock;
    }

    /// <summary>Gets a value indicating whether what is written to the sound goes out; while it does not, nothing is waited for.</summary>
    public bool IsForwarding => sound.IsForwarding;

    /// <summary>
    /// Records a piece of sound just written to <see cref="CallAudio.Outbound"/>: its <paramref name="duration"/>, and the
    /// capture time it ends at, which is its own capture time and its duration.
    /// </summary>
    public void Written(TimeSpan captureEnd, TimeSpan duration) => Record(captureEnd, duration);

    /// <summary>
    /// Records a piece of sound that was not sent, such as one a bridge drops for latency or for a playback: it counts as left
    /// once what was written before it has.
    /// </summary>
    public void Dropped(TimeSpan captureEnd) => Record(captureEnd, TimeSpan.Zero);

    /// <summary>
    /// Gets the capture time up to which the sound has left. It never goes back, and stands still while the sound is not
    /// forwarded.
    /// </summary>
    public TimeSpan Left
    {
        get
        {
            // Read outside the gate: the outbound path's lock is taken for it, and a clear arrives under that lock.
            bool forwarding = sound.IsForwarding;
            long played = forwarding ? sound.Playback.Played.Ticks : 0;
            lock (gate)
            {
                if (forwarding)
                {
                    TakeLocked(played);
                }

                return TimeSpan.FromTicks(left);
            }
        }
    }

    /// <summary>
    /// Gets whether a picture of <paramref name="captureTime"/> that has waited since <paramref name="arrivedAt"/> (a timestamp
    /// of the clock) is to be sent now: the sound of its moment has left, or there is nothing to wait for (the sound is not
    /// sent, none with a capture time was written, or it has paused for <see cref="SoundPause"/> and all of it has left), or it
    /// has waited <see cref="MaxWait"/>. A picture later than its sound is due at once.
    /// </summary>
    public bool IsDue(TimeSpan captureTime, long arrivedAt)
    {
        if (!sound.IsForwarding || clock.GetElapsedTime(arrivedAt) >= MaxWait)
        {
            return true;
        }

        long reached = Left.Ticks;
        if (captureTime.Ticks < reached)
        {
            return true;
        }

        lock (gate)
        {
            // Its sound is still on the way: queued here, or not written yet by a sound that goes on.
            return !heard || (captureTime.Ticks >= newest && reached >= newest && clock.GetElapsedTime(newestAt) > SoundPause);
        }
    }

    /// <summary>
    /// The picture as it leaves: the same frame and lease, stamped with the time now on the machine's monotonic clock, which
    /// the sender's timestamps follow and the sound's were given by.
    /// </summary>
    public OwnedVideoFrame Stamp(in OwnedVideoFrame picture) => new()
    {
        Frame = picture.Frame with { CaptureTime = clock.GetElapsedTime(0, clock.GetTimestamp()) },
        Lease = picture.Lease
    };

    /// <summary>Forgets what was written and has not left, as when the sound goes on by another clock.</summary>
    public void Forget()
    {
        lock (gate)
        {
            count = 0;
        }
    }

    private void Record(TimeSpan captureEnd, TimeSpan duration)
    {
        bool forwarding = sound.IsForwarding;
        long timelineEnd = forwarding ? sound.Playback.Written.Ticks : 0;
        long played = forwarding ? sound.Playback.Played.Ticks : 0;
        lock (gate)
        {
            heard = true;
            newest = captureEnd.Ticks;
            newestAt = clock.GetTimestamp();
            if (!forwarding)
            {
                return;
            }

            // An end before an earlier one says the timeline went back (a pause or a clear took sound back, or the outbound
            // path was replaced): what was recorded there will not leave. A dropped piece ends where the one before it does.
            long half = duration.Ticks / 2;
            while (count > 0 && timelineEnds[(head + count - 1) % Pending] > timelineEnd - half)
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
            captureEnds[tail] = captureEnd.Ticks;
            count++;
            TakeLocked(played);
        }
    }

    private void TakeLocked(long played)
    {
        while (count > 0 && timelineEnds[head] <= played)
        {
            left = Math.Max(left, captureEnds[head]);
            head = (head + 1) % Pending;
            count--;
        }

        if (count > 0)
        {
            // Part of the oldest piece may have left, as with packets shorter than a frame.
            left = Math.Max(left, captureEnds[head] - (timelineEnds[head] - played));
        }
    }
}
