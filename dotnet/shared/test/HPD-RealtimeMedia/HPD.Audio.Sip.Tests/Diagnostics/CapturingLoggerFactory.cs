#nullable enable

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Sip.Tests.Diagnostics;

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

/// <summary>
/// A logger factory for tests that records every event at or above a minimum level, from every category, thread-safely.
/// Scopes are accepted and ignored.
/// </summary>
internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<CapturedLog> entries = new();
    private readonly ConcurrentDictionary<string, CapturingLogger> loggers = new(StringComparer.Ordinal);

    public CapturingLoggerFactory(LogLevel minimumLevel = LogLevel.Trace)
    {
        MinimumLevel = minimumLevel;
    }

    public LogLevel MinimumLevel { get; }

    /// <summary>Gets a snapshot of the events captured so far, in order.</summary>
    public IReadOnlyList<CapturedLog> Entries => [.. entries];

    /// <summary>Gets the categories loggers were created for.</summary>
    public IReadOnlyCollection<string> Categories => [.. loggers.Keys];

    /// <summary>Gets the captured events with <paramref name="eventId"/>.</summary>
    public IReadOnlyList<CapturedLog> WithId(int eventId) => Entries.Where(entry => entry.EventId.Id == eventId).ToArray();

    public ILogger CreateLogger(string categoryName) => loggers.GetOrAdd(categoryName, name => new CapturingLogger(this, name));

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("The capturing factory has no providers.");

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
}
