#nullable enable

namespace HPD.Video.Pipeline.Tests;

/// <summary>The thread that runs one direction, when its step throws.</summary>
public sealed class RunnerTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>One timer that the test fires, and what it was set to after each step.</summary>
    private sealed class HandTimer : TimeProvider, ITimer
    {
        private readonly SemaphoreSlim set = new(0);
        private TimerCallback? callback;
        private object? state;
        private TimeSpan due;
        private long now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref now);

        public void Advance(TimeSpan by) => Interlocked.Add(ref now, by.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            (this.callback, this.state) = (callback, state);
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            due = dueTime;
            set.Release();
            return true;
        }

        public async Task<TimeSpan> NextSettingAsync()
        {
            Assert.True(await set.WaitAsync(Limit), "The timer was not set.");
            return due;
        }

        public void Fire() => callback!(state);

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Step : IVideoPipelineStep
    {
        public int Calls;
        public volatile bool Throws = true;

        long? IVideoPipelineStep.Step()
        {
            Interlocked.Increment(ref Calls);
            return Throws ? throw new InvalidOperationException() : null;
        }
    }

    [Fact]
    public async Task AStepThatThrows_IsTriedAgainLater_AndOnlySooRarely()
    {
        var timer = new HandTimer();
        var step = new Step();
        int failures = 0;
        int closed = 0;
        var thread = new VideoPipelineThread(step, timer, "test", () => closed++, _ => Interlocked.Increment(ref failures));
        thread.Start();
        Assert.Equal(TimeSpan.FromMilliseconds(10), await timer.NextSettingAsync());

        // After one failure a signal still counts: what it brings may be what was missing.
        thread.Signal();
        Assert.Equal(TimeSpan.FromMilliseconds(20), await timer.NextSettingAsync());

        // After more, only the time does, however often it is signalled.
        for (int milliseconds = 40; milliseconds <= 640; milliseconds *= 2)
        {
            thread.Signal();
            await Task.Delay(20);
            int calls = Volatile.Read(ref step.Calls);
            timer.Fire();
            Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), await timer.NextSettingAsync());
            Assert.Equal(calls + 1, Volatile.Read(ref step.Calls));
        }

        for (int i = 0; i < 2; i++)
        {
            timer.Fire();
            Assert.Equal(TimeSpan.FromSeconds(1), await timer.NextSettingAsync());
        }

        Assert.Equal(1, failures);

        // A step that succeeds ends the run: a signal counts again, and the retries start over. It is not told of again
        // until ten seconds have passed.
        step.Throws = false;
        timer.Fire();
        Assert.Equal(Timeout.InfiniteTimeSpan, await timer.NextSettingAsync());
        step.Throws = true;
        thread.Signal();
        Assert.Equal(TimeSpan.FromMilliseconds(10), await timer.NextSettingAsync());
        Assert.Equal(1, failures);
        timer.Advance(TimeSpan.FromSeconds(10));
        timer.Fire();
        Assert.Equal(TimeSpan.FromMilliseconds(20), await timer.NextSettingAsync());
        Assert.Equal(2, failures);

        thread.Stop();
        await thread.Ended.WaitAsync(Limit);
        Assert.Equal(1, closed);
    }
}
