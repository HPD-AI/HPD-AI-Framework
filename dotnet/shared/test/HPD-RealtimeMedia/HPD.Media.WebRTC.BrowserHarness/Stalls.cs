// When this process stood still: a thread that sleeps 5 ms at a time and writes down each time it woke more than 50 ms late. Frames,
// feedback and the relay's packets waited too, so a gap in a call at such a moment is the machine's.

using System.Diagnostics;

internal static class Stalls
{
    private static readonly List<double[]> Found = [];

    public static void Watch() => new Thread(() =>
    {
        while (true)
        {
            long from = Stopwatch.GetTimestamp();
            Thread.Sleep(5);
            double ms = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
            if (ms > 55)
            {
                lock (Found)
                {
                    Found.Add([Math.Round((DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds), Math.Round(ms)]);
                }
            }
        }
    })
    { IsBackground = true, Name = "stalls" }.Start();

    /// <summary>[when it ended (Unix ms), how long it was (ms)] of each stall since a time.</summary>
    public static double[][] Since(double from)
    {
        lock (Found)
        {
            return [.. Found.Where(stall => stall[0] >= from)];
        }
    }
}
