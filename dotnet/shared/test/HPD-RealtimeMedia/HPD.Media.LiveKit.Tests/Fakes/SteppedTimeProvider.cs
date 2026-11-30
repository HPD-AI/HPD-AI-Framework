#nullable enable

using System.Diagnostics.Metrics;

namespace HPD.Media.LiveKit.Tests.Fakes;

/// <summary>
/// A clock for the room client's timers (reconnect back-off, deadline, settle timeout) that moves only when the test
/// advances it; timers fire in due order, outside the lock, on the advancing thread. Thread-safe: the room's loop creates
/// and disposes timers while the test advances. Timestamps are in <see cref="TimeSpan"/> ticks.
/// </summary>
internal sealed class SteppedTimeProvider : TimeProvider
{
    private readonly object gate = new();
    private readonly List<SteppedTimer> timers = [];
    private DateTimeOffset now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private long elapsed;

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate)
        {
            return now;
        }
    }

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return elapsed;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Gets the number of timers scheduled to fire.</summary>
    public int ArmedTimers
    {
        get
        {
            lock (gate)
            {
                return timers.Count(timer => timer.Due is not null);
            }
        }
    }

    /// <summary>Gets how long from now each armed timer fires, soonest first.</summary>
    public IReadOnlyList<TimeSpan> DueIn
    {
        get
        {
            lock (gate)
            {
                return [.. timers.Where(timer => timer.Due is not null).Select(timer => TimeSpan.FromTicks(timer.Due!.Value - elapsed)).Order()];
            }
        }
    }

    /// <summary>Gets the time advanced so far.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new SteppedTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock forward, firing every timer that falls due, in order.</summary>
    public void Advance(TimeSpan by)
    {
        long target;
        lock (gate)
        {
            target = elapsed + by.Ticks;
        }

        while (true)
        {
            SteppedTimer? next = null;
            lock (gate)
            {
                foreach (SteppedTimer timer in timers)
                {
                    if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    Move(target);
                    return;
                }

                Move(next.Due!.Value);
                next.Due = next.Period > 0 ? next.Due + next.Period : null;
            }

            next.Fire();
        }
    }

    private void Move(long ticks)
    {
        now += TimeSpan.FromTicks(ticks - elapsed);
        elapsed = ticks;
    }

    private sealed class SteppedTimer(SteppedTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; set; }

        public long Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                if (!owner.timers.Contains(this))
                {
                    owner.timers.Add(this);
                }

                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.elapsed + dueTime.Ticks;
                Period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                return true;
            }
        }

        public void Fire() => callback(state);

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

/// <summary>A meter factory whose meters a test listens to alone, so instruments of parallel tests do not mix in.</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly List<Meter> meters = [];

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
        lock (meters)
        {
            meters.Add(meter);
        }

        return meter;
    }

    /// <summary>Records the measurements of one counter of this factory's meters, with their tags.</summary>
    public CounterRecorder Record(string instrument) => new(this, instrument);

    public void Dispose()
    {
        lock (meters)
        {
            foreach (Meter meter in meters)
            {
                meter.Dispose();
            }

            meters.Clear();
        }
    }

    internal sealed class CounterRecorder : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly List<IReadOnlyDictionary<string, object?>> measurements = [];

        public CounterRecorder(TestMeterFactory factory, string instrument)
        {
            listener.InstrumentPublished = (published, l) =>
            {
                if (published.Name == instrument && ReferenceEquals(published.Meter.Scope, factory))
                {
                    l.EnableMeasurementEvents(published);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    copy[tag.Key] = tag.Value;
                }

                lock (measurements)
                {
                    for (long i = 0; i < value; i++)
                    {
                        measurements.Add(copy);
                    }
                }
            });
            listener.Start();
        }

        /// <summary>Counts the measurements whose tags match.</summary>
        public int Count(string kind, string outcome)
        {
            lock (measurements)
            {
                return measurements.Count(m => Equals(m.GetValueOrDefault("kind"), kind) && Equals(m.GetValueOrDefault("outcome"), outcome));
            }
        }

        public void Dispose() => listener.Dispose();
    }
}
