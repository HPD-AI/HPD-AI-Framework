#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>One captured log event: category, level, event id, the formatted message, the structured values, and the exception.</summary>
internal sealed record CapturedLog(
    string Category,
    LogLevel Level,
    EventId EventId,
    string Message,
    IReadOnlyList<KeyValuePair<string, object?>> State,
    Exception? Exception)
{
    /// <summary>Gets a structured value by name, or null.</summary>
    public object? this[string name] => State.FirstOrDefault(pair => pair.Key == name).Value;

    /// <summary>Gets everything the event would show a log sink: message, every structured value, and the exception.</summary>
    public string AllText
    {
        get
        {
            var text = new StringBuilder();
            text.Append(Category).Append(' ').Append(EventId.Name).Append(' ').AppendLine(Message);
            foreach (KeyValuePair<string, object?> pair in State)
            {
                text.Append(pair.Key).Append('=').AppendLine(Convert.ToString(pair.Value, CultureInfo.InvariantCulture));
            }

            if (Exception is not null)
            {
                text.AppendLine(Exception.ToString());
            }

            return text.ToString();
        }
    }
}

/// <summary>A logger factory that records every event at or above a minimum level, from every category, thread-safely.</summary>
internal sealed class CapturingLoggerFactory(LogLevel minimumLevel = LogLevel.Trace) : ILoggerFactory
{
    private readonly ConcurrentQueue<CapturedLog> entries = new();

    public IReadOnlyList<CapturedLog> Entries => [.. entries];

    public IReadOnlyList<CapturedLog> WithId(int eventId) => Entries.Where(entry => entry.EventId.Id == eventId).ToArray();

    public string AllText => string.Join(Environment.NewLine, Entries.Select(entry => entry.AllText));

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerFactory owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= owner.MinimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            IReadOnlyList<KeyValuePair<string, object?>> values = state is IReadOnlyList<KeyValuePair<string, object?>> list ? [.. list] : [];
            owner.entries.Enqueue(new CapturedLog(category, logLevel, eventId, formatter(state, exception), values, exception));
        }
    }

    public LogLevel MinimumLevel { get; } = minimumLevel;
}

/// <summary>An <see cref="IMeterFactory"/> whose meters are its own, so a listener sees only this test's measurements.</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly List<Meter> meters = [];

    /// <summary>Creates a meter, or returns the one already created with the name, as the DI factory does.</summary>
    public Meter Create(MeterOptions options)
    {
        lock (meters)
        {
            if (meters.Find(existing => existing.Name == options.Name) is { } cached)
            {
                return cached;
            }

            var meter = new Meter(new MeterOptions(options.Name) { Version = options.Version, Scope = this });
            meters.Add(meter);
            return meter;
        }
    }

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
}

/// <summary>One recorded measurement with its tags.</summary>
internal sealed record Measurement(string Instrument, long Value, IReadOnlyDictionary<string, object?> Tags);

/// <summary>Records the long measurements of every instrument on the meters of one <see cref="TestMeterFactory"/>.</summary>
internal sealed class MeasurementRecorder : IDisposable
{
    private readonly MeterListener listener = new();
    private readonly ConcurrentQueue<Measurement> measurements = new();

    public MeasurementRecorder(TestMeterFactory factory)
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, factory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                copy[tag.Key] = tag.Value;
            }

            measurements.Enqueue(new Measurement(instrument.Name, value, copy));
        });
        listener.Start();
    }

    public IReadOnlyList<Measurement> Of(string instrument) => measurements.Where(m => m.Instrument == instrument).ToArray();

    public void Dispose() => listener.Dispose();
}

/// <summary>
/// A thread-safe manual clock: timers are created from any thread while the test advances time; callbacks run on the
/// advancing thread, outside the lock, in due order.
/// </summary>
internal sealed class ConcurrentManualTime : TimeProvider
{
    private readonly object gate = new();
    private readonly List<ManualTimer> timers = [];
    private readonly DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long elapsedTicks;

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate)
        {
            return start + TimeSpan.FromTicks(elapsedTicks);
        }
    }

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return elapsedTicks;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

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

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (gate)
        {
            timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        long target;
        lock (gate)
        {
            target = elapsedTicks + by.Ticks;
        }

        while (true)
        {
            ManualTimer? next = null;
            lock (gate)
            {
                foreach (ManualTimer timer in timers)
                {
                    if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    elapsedTicks = target;
                    return;
                }

                elapsedTicks = Math.Max(elapsedTicks, next.Due!.Value);
                next.Due = next.Period > 0 ? next.Due + next.Period : null;
            }

            next.Fire();
        }
    }

    private sealed class ManualTimer(ConcurrentManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; set; }

        public long Period { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                if (!owner.timers.Contains(this))
                {
                    return false;
                }

                Period = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? 0 : period.Ticks;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.elapsedTicks + Math.Max(0, dueTime.Ticks);
                return true;
            }
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner.gate)
            {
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

/// <summary>Reads the library's source files, for scans of log events and leftover tracing.</summary>
internal static class SourceTree
{
    public static IReadOnlyList<string> Files(string project)
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "src", project);
            if (Directory.Exists(candidate))
            {
                return Directory.GetFiles(candidate, "*.cs", SearchOption.AllDirectories)
                    .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                   !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    .ToArray();
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"The source of {project} was not found above {AppContext.BaseDirectory}.");
    }
}
