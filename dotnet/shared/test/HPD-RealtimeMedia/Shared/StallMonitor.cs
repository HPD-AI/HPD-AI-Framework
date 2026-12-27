#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;

namespace HPD.Media.TestSupport;

/// <summary>
/// Watches for times when the machine ran nothing: a 5 ms timer on the thread pool, which is what the code under test runs on
/// too. A test in real time may then allow for what the machine did, and for nothing else.
/// </summary>
internal sealed class StallMonitor : IAsyncDisposable
{
    /// <summary>A timer that is later than this is a stall. Healthy ones, a coalescing macOS machine's included, are not.</summary>
    private static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(30);

    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentQueue<(long From, long To)> stalls = new();
    private readonly Task loop;

    public StallMonitor() => loop = Task.Run(WatchAsync);

    public int Count => stalls.Count;

    /// <summary>Gets the longest stall, or zero.</summary>
    public TimeSpan Longest => stalls.Select(Length).DefaultIfEmpty(TimeSpan.Zero).Max();

    public TimeSpan Total => During(long.MinValue, long.MaxValue);

    /// <summary>Gets how long the stalls were that touch a time between two timestamps of <see cref="Stopwatch"/>.</summary>
    public TimeSpan During(long from, long to) =>
        stalls.Where(stall => stall.To >= from && stall.From <= to).Aggregate(TimeSpan.Zero, static (sum, stall) => sum + Length(stall));

    public override string ToString() => $"stalls: {(stalls.IsEmpty ? "none" : string.Join(", ", stalls.Select(static stall => $"{Length(stall).TotalMilliseconds:F0} ms")))}";

    private static TimeSpan Length((long From, long To) stall) => Stopwatch.GetElapsedTime(stall.From, stall.To);

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await loop;
        stop.Dispose();
    }

    private async Task WatchAsync()
    {
        long last = Stopwatch.GetTimestamp();
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(5);
            long now = Stopwatch.GetTimestamp();
            if (Length((last, now)) > Threshold)
            {
                stalls.Enqueue((last, now));
            }

            last = now;
        }
    }
}
