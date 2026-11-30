#nullable enable

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.LiveKit.Tests;

/// <summary>One captured log line with the scope values active when it was written.</summary>
internal sealed record CapturedLog(string Category, LogLevel Level, EventId Event, string Message, IReadOnlyDictionary<string, object?> Scope);

/// <summary>A logger factory that keeps every line with its scope values (an <see cref="AsyncLocal{T}"/> scope stack).</summary>
internal sealed class LogCapture : ILoggerFactory
{
    private readonly AsyncLocal<ScopeNode?> current = new();

    public ConcurrentQueue<CapturedLog> Entries { get; } = new();

    public IReadOnlyList<CapturedLog> WithEvent(int id) => [.. Entries.Where(entry => entry.Event.Id == id)];

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed record ScopeNode(object State, ScopeNode? Parent);

    private sealed class Logger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            ScopeNode? parent = owner.current.Value;
            owner.current.Value = new ScopeNode(state, parent);
            return new Pop(owner, parent);
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scope = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (ScopeNode? node = owner.current.Value; node is not null; node = node.Parent)
            {
                if (node.State is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach ((string key, object? value) in pairs)
                    {
                        scope.TryAdd(key, value);
                    }
                }
            }

            owner.Entries.Enqueue(new CapturedLog(category, logLevel, eventId, formatter(state, exception), scope));
        }
    }

    private sealed class Pop(LogCapture owner, ScopeNode? parent) : IDisposable
    {
        public void Dispose() => owner.current.Value = parent;
    }
}
