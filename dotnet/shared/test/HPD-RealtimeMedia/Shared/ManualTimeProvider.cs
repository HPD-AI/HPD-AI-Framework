#nullable enable

namespace HPD.Media.Tests.Shared;

/// <summary>
/// A clock that moves only when told to, with timers that fire in due order as it moves. Timestamps
/// are in <see cref="TimeSpan"/> ticks.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly List<ManualTimer> timers = [];
    private DateTimeOffset now;
    private long elapsedTicks;

    public ManualTimeProvider(DateTimeOffset start, bool timersFire = true)
    {
        now = start;
        TimersFire = timersFire;
    }

    /// <summary>Gets a value indicating whether timers fire; false leaves only the per-packet checks.</summary>
    public bool TimersFire { get; }

    /// <summary>Gets how much later than asked every timer fires, as the timers of a real system do.</summary>
    public TimeSpan TimerLateness { get; init; }

    /// <summary>Gets the number of timers created.</summary>
    public int TimersCreated { get; private set; }

    /// <summary>Gets the number of timers currently scheduled to fire.</summary>
    public int ArmedTimers => timers.Count(timer => timer.Due is not null);

    public override DateTimeOffset GetUtcNow() => now;

    public override long GetTimestamp() => elapsedTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timers.Add(timer);
        TimersCreated++;
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Sets the wall clock forward or back, as a host's clock correction does: timestamps and timers do not move.</summary>
    public void StepWallClock(TimeSpan by) => now += by;

    public void Advance(TimeSpan by)
    {
        long target = elapsedTicks + by.Ticks;
        while (TimersFire)
        {
            ManualTimer? next = null;
            foreach (ManualTimer timer in timers)
            {
                if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                {
                    next = timer;
                }
            }

            if (next is null)
            {
                break;
            }

            Move(next.Due!.Value);
            next.Fire();
        }

        Move(target);
    }

    private void Move(long ticks)
    {
        now += TimeSpan.FromTicks(ticks - elapsedTicks);
        elapsedTicks = ticks;
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private long period;

        public long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                Due = null;
                this.period = 0;
                return true;
            }

            Due = owner.elapsedTicks + dueTime.Ticks + owner.TimerLateness.Ticks;
            this.period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
            return true;
        }

        public void Fire()
        {
            Due = period > 0 ? Due + period : null;
            callback(state);
        }

        public void Dispose()
        {
            Due = null;
            owner.timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
