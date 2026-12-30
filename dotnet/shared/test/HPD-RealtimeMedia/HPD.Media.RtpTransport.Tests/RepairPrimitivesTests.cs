#nullable enable

using System.Diagnostics;
namespace HPD.Media.RtpTransport.Tests;

/// <summary>The retransmission budget (design section 3.5, decision R14) and the coalescing work item (design section 10).</summary>
public sealed class RepairPrimitivesTests
{
    private const long Millisecond = TimeSpan.TicksPerMillisecond;

    [Fact]
    public void TheBudget_IsTheTargetRateTimes500Milliseconds_InABytesWindow()
    {
        var budget = new RtpRetransmissionBudget(TimeSpan.TicksPerSecond);

        // 800 kbit/s is 100,000 bytes/s: 50,000 bytes in 500 ms.
        Assert.True(budget.TryUse(50_000, 0, 800_000));
        Assert.False(budget.TryUse(1, 1 * Millisecond, 800_000));
        Assert.Equal(50_000, budget.UsedBytes);
    }

    [Fact]
    public void TheWindowSlides_BinByBin_AndTheRoomComesBack()
    {
        var budget = new RtpRetransmissionBudget(TimeSpan.TicksPerSecond);
        Assert.True(budget.TryUse(30_000, 0, 800_000));
        Assert.True(budget.TryUse(20_000, 250 * Millisecond, 800_000));
        Assert.False(budget.TryUse(1, 400 * Millisecond, 800_000));

        // At 520 ms the first 30,000 bytes (taken in the first 20 ms bin) have left the 500 ms window; the 20,000 of 250 ms remain.
        Assert.True(budget.TryUse(30_000, 520 * Millisecond, 800_000));
        Assert.False(budget.TryUse(1, 521 * Millisecond, 800_000));
        Assert.Equal(50_000, budget.UsedBytes);

        // After a silence of a whole window everything is free again.
        Assert.True(budget.TryUse(50_000, 5000 * Millisecond, 800_000));
        Assert.Equal(50_000, budget.UsedBytes);
    }

    [Fact]
    public void TheBudget_FollowsTheRateItIsGiven()
    {
        var budget = new RtpRetransmissionBudget(TimeSpan.TicksPerSecond);

        Assert.False(budget.TryUse(1000, 0, 8000));        // 8 kbit/s: 500 bytes
        Assert.True(budget.TryUse(500, 0, 8000));
        Assert.True(budget.TryUse(1000, 600 * Millisecond, 16_000));
    }

    [Fact]
    public async Task TheWorkItem_DeliversTheLatestValue_OnAPoolThread_OnceForManyRaises()
    {
        var delivered = new List<int>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new ManualResetEventSlim(false);
        var item = new RtpCoalescedWorkItem(value =>
        {
            lock (delivered)
            {
                delivered.Add(value);
            }

            if (value == 0)
            {
                started.TrySetResult();
                hold.Wait(TimeSpan.FromSeconds(10));
            }
            else
            {
                done.TrySetResult();
            }
        });

        item.Raise(0);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        item.Raise(1);
        item.Raise(2);
        item.Raise(3);                                    // all three arrive while the first call is still running
        hold.Set();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (delivered)
        {
            Assert.Equal([0, 3], delivered);
        }
    }

    [Fact]
    public async Task TheWorkItem_KeepsTheStrongestValue_WhenAskedTo()
    {
        var delivered = new List<int>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new ManualResetEventSlim(false);
        var item = new RtpCoalescedWorkItem(value =>
        {
            lock (delivered)
            {
                delivered.Add(value);
            }

            if (value == 0)
            {
                started.TrySetResult();
                hold.Wait(TimeSpan.FromSeconds(10));
            }
            else
            {
                done.TrySetResult();
            }
        });

        item.Raise(0, keepStrongest: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        item.Raise(2, keepStrongest: true);
        item.Raise(1, keepStrongest: true);
        hold.Set();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (delivered)
        {
            Assert.Equal([0, 2], delivered);
        }
    }

    [Fact]
    public async Task AStoppedWorkItem_RunsNothing()
    {
        int runs = 0;
        var item = new RtpCoalescedWorkItem(_ => Interlocked.Increment(ref runs));
        item.Stop();

        item.Raise(1);
        await Task.Delay(50);

        Assert.Equal(0, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task TheWorkItem_RaisedFromManyThreads_NeverRunsTheCallbackTwiceAtOnce()
    {
        int inside = 0;
        int overlaps = 0;
        int runs = 0;
        var item = new RtpCoalescedWorkItem(_ =>
        {
            if (Interlocked.Increment(ref inside) > 1)
            {
                Interlocked.Increment(ref overlaps);
            }

            Thread.SpinWait(200);
            Interlocked.Decrement(ref inside);
            Interlocked.Increment(ref runs);
        });

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 2000; i++)
            {
                item.Raise(i & 3);
            }
        })));

        // The callback runs on the thread pool: on a small machine the eight raisers can hold every worker past a fixed wait.
        for (int waited = 0; Volatile.Read(ref runs) == 0 && waited < 5000; waited += 10)
        {
            await Task.Delay(10);
        }

        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref overlaps));
        Assert.True(Volatile.Read(ref runs) >= 1);
    }

    [Fact]
    public void ARaiseAsTheCallbackEnds_IsNeverLost()
    {
        // Each round raises once, waits until the callback has that value, and raises again while the run that delivered it is ending: the
        // moment at which the run gives up its claim on the item and looks for a value once more. A raise lost there is never delivered.
        int seen = 0;
        var item = new RtpCoalescedWorkItem(value => Volatile.Write(ref seen, value));
        var random = new Random(1);
        var budget = Stopwatch.StartNew();
        int value = 0;
        while (budget.Elapsed < TimeSpan.FromSeconds(2))
        {
            item.Raise(++value);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref seen) == value, TimeSpan.FromSeconds(10)), $"The raise of {value} was lost.");
            Thread.SpinWait(random.Next(40));
        }
    }

    [Fact]
    public void RaisingTheWorkItem_AllocatesNothing()
    {
        var item = new RtpCoalescedWorkItem(static _ => { });
        for (int i = 0; i < 100; i++)
        {
            item.Raise(1);
        }

        Thread.Sleep(50);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            item.Raise(1, keepStrongest: true);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
