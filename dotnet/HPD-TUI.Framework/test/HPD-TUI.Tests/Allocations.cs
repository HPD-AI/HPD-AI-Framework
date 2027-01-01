namespace HPD.TUI.Tests;

internal static class Allocations
{
    /// <summary>
    /// Fails when the action allocates on this thread. What it allocates itself it allocates in every round; the runtime may add
    /// something of its own once. The first round is the warm-up.
    /// </summary>
    public static void AssertNone(Action action)
    {
        var allocated = new long[5];
        for (var round = 0; round < allocated.Length; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            action();
            allocated[round] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.True(allocated.Skip(1).Count(static bytes => bytes != 0) <= 1, $"Bytes per round: {string.Join(", ", allocated)}");
    }
}
