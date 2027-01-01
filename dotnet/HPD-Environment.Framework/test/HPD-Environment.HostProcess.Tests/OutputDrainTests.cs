namespace HPD.Environment.HostProcess.Tests;

public sealed class OutputDrainTests
{
    /// <summary>The whole time is over at once, as for an application that stood still, and the output takes a few turns to read.</summary>
    [Fact]
    public async Task OutputThatIsThere_IsRead_HoweverMuchTimeWentByMeanwhile() =>
        Assert.True(await OutputDrain.WaitAsync(ReadAsync(turns: 5), TimeSpan.FromSeconds(2), new Hurrying()));

    [Fact]
    public async Task OutputThatNeverEnds_IsNotWaitedForForEver() =>
        Assert.False(await OutputDrain.WaitAsync(new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(100)));

    [Fact]
    public async Task ATimeWithoutAnEnd_HasNone()
    {
        var read = new TaskCompletionSource();
        var waiting = OutputDrain.WaitAsync(read.Task, Timeout.InfiniteTimeSpan);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        read.SetResult();
        Assert.True(await waiting);
    }

    [Fact]
    public async Task AVeryShortTime_IsNotNone()
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.False(await OutputDrain.WaitAsync(new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(5)));
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(5));
    }

    [Fact]
    public async Task WhatFailedWhileReading_IsSaid() =>
        await Assert.ThrowsAsync<IOException>(() => OutputDrain.WaitAsync(Task.FromException(new IOException()), TimeSpan.FromSeconds(2)));

    private static async Task ReadAsync(int turns)
    {
        for (int i = 0; i < turns; i++)
            await Task.Delay(1);
    }

    /// <summary>Each wait is over after a moment, whatever it was for.</summary>
    private sealed class Hurrying : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(5), period);
    }
}
