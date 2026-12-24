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
    private readonly ConcurrentQueue<TimeSpan> stalls = new();
    private readonly Task loop;

    public StallMonitor() => loop = Task.Run(WatchAsync);

    public int Count => stalls.Count;

    /// <summary>Gets the longest stall, or zero.</summary>
    public TimeSpan Longest => stalls.DefaultIfEmpty(TimeSpan.Zero).Max();

    public TimeSpan Total => stalls.Aggregate(TimeSpan.Zero, static (sum, stall) => sum + stall);

    public override string ToString() => $"stalls: {(stalls.IsEmpty ? "none" : string.Join(", ", stalls.Select(static stall => $"{stall.TotalMilliseconds:F0} ms")))}";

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
            TimeSpan gap = Stopwatch.GetElapsedTime(last);
            last = Stopwatch.GetTimestamp();
            if (gap > Threshold)
            {
                stalls.Enqueue(gap);
            }
        }
    }
}
