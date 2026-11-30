#nullable enable

namespace HPD.Audio.Calls;

/// <summary>
/// The playback timeline of an outbound sink that does not track its own (<see cref="IAudioPlaybackTracker"/>): audio
/// counts as played once the call hands it to the sink, with <see cref="AudioPlaybackAccuracy.Sent"/>. Audio starts when
/// a frame is handed over after silence, and drains once the audio handed over has had time to play out in real time
/// (plus 30 ms), on the call's clock.
/// </summary>
internal sealed class ForwardedPlaybackTracker : IAudioPlaybackTracker, IDisposable
{
    private static readonly TimeSpan DrainGrace = TimeSpan.FromMilliseconds(30);

    private readonly TimeProvider time;
    private readonly object gate = new();
    private IAudioPlaybackObserver? observer;
    private ITimer? timer;
    private long forwardedTicks;
    private long endTimestamp;
    private bool active;
    private bool armed;
    private bool disposed;

    public ForwardedPlaybackTracker(TimeProvider time) => this.time = time;

    public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

    public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written)
    {
        lock (gate)
        {
            played = written = TimeSpan.FromTicks(forwardedTicks);
        }
    }

    public TimeSpan MarkPlaybackPosition()
    {
        lock (gate)
        {
            return TimeSpan.FromTicks(forwardedTicks);
        }
    }

    public void SetPlaybackObserver(IAudioPlaybackObserver? next)
    {
        lock (gate)
        {
            observer = next;
        }
    }

    /// <summary>Counts a frame handed to the sink.</summary>
    public void OnForwarded(TimeSpan duration)
    {
        lock (gate)
        {
            if (disposed || duration <= TimeSpan.Zero)
            {
                return;
            }

            long now = time.GetTimestamp();
            if (!active)
            {
                active = true;
                endTimestamp = now;
                observer?.OnPlaybackStarted(TimeSpan.FromTicks(forwardedTicks));
            }
            else if (endTimestamp < now)
            {
                endTimestamp = now;
            }

            forwardedTicks += duration.Ticks;
            endTimestamp += (long)(duration.TotalSeconds * time.TimestampFrequency);
            observer?.OnPlaybackProgress(TimeSpan.FromTicks(forwardedTicks));
            ArmLocked(now);
        }
    }

    /// <summary>Reports a clear of the sink, which dropped <paramref name="discarded"/> of what it had been handed.</summary>
    public void OnCleared(TimeSpan discarded)
    {
        lock (gate)
        {
            if (!disposed)
            {
                observer?.OnPlaybackCleared(TimeSpan.FromTicks(forwardedTicks), discarded < TimeSpan.Zero ? TimeSpan.Zero : discarded);
            }
        }
    }

    public void Dispose()
    {
        ITimer? created;
        lock (gate)
        {
            disposed = true;
            observer = null;
            created = timer;
            timer = null;
        }

        created?.Dispose();
    }

    // One timer, re-armed only when it fires: steady playback changes it about once per drain grace, never per frame.
    private void ArmLocked(long now)
    {
        if (armed || disposed)
        {
            return;
        }

        timer ??= time.CreateTimer(static state => ((ForwardedPlaybackTracker)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        armed = true;
        long ticks = (endTimestamp - now) * TimeSpan.TicksPerSecond / time.TimestampFrequency;
        timer.Change(TimeSpan.FromTicks(Math.Max(0, ticks)) + DrainGrace, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (gate)
        {
            armed = false;
            if (disposed || !active)
            {
                return;
            }

            long now = time.GetTimestamp();
            long graceTimestamp = (long)(DrainGrace.TotalSeconds * time.TimestampFrequency);
            if (now - endTimestamp >= graceTimestamp)
            {
                active = false;
                observer?.OnPlaybackDrained(TimeSpan.FromTicks(forwardedTicks));
                return;
            }

            ArmLocked(now);
        }
    }
}
