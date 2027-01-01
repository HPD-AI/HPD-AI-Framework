using System.Collections.Concurrent;

namespace HPDOS.ToolHarnesses.Middleware;

/// <summary>What a language server says it works on. It is told by the thread that reads the server, and looked at by others meanwhile.</summary>
internal sealed class LanguageServerWork
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _open = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _announced = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<(DateTimeOffset Began, DateTimeOffset Ended)> _done = [];

    /// <summary>When each piece of work began that has not ended; the minimum for one whose beginning was not told.</summary>
    public IEnumerable<DateTimeOffset> Open => _open.Values;

    /// <summary>The last pieces that have ended, the newest last. What was found in one is published right after it.</summary>
    public IReadOnlyList<(DateTimeOffset Began, DateTimeOffset Ended)> Done => _done;

    public void Announce(string token) => _announced[token] = DateTimeOffset.UtcNow;

    public void Begin(string token) => _open[token] = DateTimeOffset.UtcNow;

    public void Report(string token) => _open.TryAdd(token, DateTimeOffset.MinValue);

    public void End(string token)
    {
        _open.TryGetValue(token, out var began);
        // First that it is done: between the two, whoever looks would see a server that has had nothing to do for long.
        _done = [.. _done.TakeLast(15), (_announced.TryRemove(token, out var announced) ? announced : began, DateTimeOffset.UtcNow)];
        _open.TryRemove(token, out _);
    }

    public void Clear() => _open.Clear();
}
