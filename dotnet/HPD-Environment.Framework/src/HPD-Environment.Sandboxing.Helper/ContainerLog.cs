using Microsoft.Extensions.Logging;

namespace HPD.Environment.Sandboxing.Helper;

/// <summary>Warnings and errors, in the container's own log.</summary>
internal sealed class ContainerLog : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel level) => level is >= LogLevel.Warning and < LogLevel.None;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(level))
            Console.Error.WriteLine($"hpd-sandbox-helper: {formatter(state, exception)}{(exception is null ? string.Empty : $" ({exception.Message})")}");
    }
}
