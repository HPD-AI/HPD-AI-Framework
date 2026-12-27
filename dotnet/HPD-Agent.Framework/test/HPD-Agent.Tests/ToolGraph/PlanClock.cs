namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// The clock of a plan's deadline in a test: it moves only when a test, or a fake call that "takes" some time, moves it. Safe to use
/// from the calls of one layer at the same time.
/// </summary>
internal sealed class PlanClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<PlanTimer> _timers = [];
    private long _now;

    /// <summary>How far the clock has moved.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks(GetTimestamp());

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate) return _now;
    }

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Elapsed;

    /// <summary>Moves the clock, firing the timers that come due.</summary>
    public void Advance(TimeSpan by)
    {
        List<PlanTimer> due;
        lock (_gate)
        {
            _now += by.Ticks;
            due = _timers.Where(timer => timer.Due <= _now).ToList();
            foreach (var timer in due)
                timer.Due = null;
        }
        foreach (var timer in due)
            timer.Fire();
    }

    /// <summary>A call that takes <paramref name="time"/> of the plan's time, unless <paramref name="token"/> stops it on the way.</summary>
    public void Spend(TimeSpan time, CancellationToken token)
    {
        Advance(time);
        token.ThrowIfCancellationRequested();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new PlanTimer(this, callback, state);
        lock (_gate) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class PlanTimer(PlanClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime.Ticks;
            return true;
        }

        public void Dispose()
        {
            lock (clock._gate) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
