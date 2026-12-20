#nullable enable

namespace HPD.Media.Congestion.Simulation;

/// <summary>
/// The clock of a simulation: it moves only when the simulation moves it, and it knows when its next timer is due, so the simulation can move
/// straight to the next moment something happens. Timers fire on the thread that calls <see cref="FireDue"/>, never by themselves.
/// </summary>
internal sealed class SimulationClock : TimeProvider
{
    private readonly object gate = new();
    private readonly List<SimulationTimer> timers = [];
    private readonly DateTimeOffset start;
    private long ticks;

    public SimulationClock(DateTimeOffset start) => this.start = start;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref ticks);

    public override DateTimeOffset GetUtcNow() => start + TimeSpan.FromTicks(Volatile.Read(ref ticks));

    /// <summary>Gets the time the earliest armed timer is due, or null.</summary>
    public long? NextDue
    {
        get
        {
            lock (gate)
            {
                long? next = null;
                foreach (SimulationTimer timer in timers)
                {
                    if (timer.Due is { } due && (next is null || due < next))
                    {
                        next = due;
                    }
                }

                return next;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SimulationTimer(this, callback, state);
        lock (gate)
        {
            timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock to <paramref name="to"/>; timers are not fired.</summary>
    public void MoveTo(long to)
    {
        if (to > Volatile.Read(ref ticks))
        {
            Volatile.Write(ref ticks, to);
        }
    }

    /// <summary>Fires the earliest timer that is due now.</summary>
    /// <returns>True when a timer fired.</returns>
    public bool FireOneDue()
    {
        SimulationTimer? next = null;
        lock (gate)
        {
            long now = Volatile.Read(ref ticks);
            foreach (SimulationTimer timer in timers)
            {
                if (timer.Due is { } due && due <= now && (next is null || due < next.Due))
                {
                    next = timer;
                }
            }
        }

        if (next is null)
        {
            return false;
        }

        next.Fire();
        return true;
    }

    private sealed class SimulationTimer(SimulationClock owner, TimerCallback callback, object? state) : ITimer
    {
        private long period;

        public long? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
        {
            lock (owner.gate)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    Due = null;
                    period = 0;
                    return true;
                }

                Due = Volatile.Read(ref owner.ticks) + dueTime.Ticks;
                period = newPeriod == Timeout.InfiniteTimeSpan ? 0 : newPeriod.Ticks;
                return true;
            }
        }

        public void Fire()
        {
            lock (owner.gate)
            {
                Due = period > 0 ? Due + period : null;
            }

            callback(state);
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                Due = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
