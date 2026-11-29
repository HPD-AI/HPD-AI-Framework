#nullable enable

using System.Collections.Concurrent;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>The per-dialog serial executor (design sections 7.6 and 11.2, decision 22).</summary>
public sealed class SipSerialExecutorTests
{
    private static SipSerialExecutor NewExecutor(int capacity = 256, TimeProvider? time = null, Action<Exception>? onError = null) =>
        new(capacity, time ?? TimeProvider.System, onError);

    [Fact]
    public async Task Items_from_concurrent_producers_run_one_at_a_time_in_per_producer_order()
    {
        await using SipSerialExecutor executor = NewExecutor(capacity: 8);
        const int producers = 8;
        const int perProducer = 500;
        var seen = new ConcurrentQueue<(int Producer, int Sequence)>();
        int running = 0;
        bool overlapped = false;

        await Task.WhenAll(Enumerable.Range(0, producers).Select(producer => Task.Run(async () =>
        {
            for (int i = 0; i < perProducer; i++)
            {
                int sequence = i;
                await executor.PostAsync(new TestItem(async _ =>
                {
                    if (Interlocked.Increment(ref running) != 1)
                    {
                        overlapped = true;
                    }

                    if (sequence % 50 == 0)
                    {
                        await Task.Yield();
                    }

                    seen.Enqueue((producer, sequence));
                    Interlocked.Decrement(ref running);
                }));
            }
        })));

        await DialogTestHelpers.FlushAsync(executor);

        Assert.False(overlapped);
        Assert.Equal(producers * perProducer, seen.Count);
        foreach (IGrouping<int, (int Producer, int Sequence)> group in seen.GroupBy(entry => entry.Producer))
        {
            Assert.Equal(Enumerable.Range(0, perProducer), group.Select(entry => entry.Sequence));
        }
    }

    [Fact]
    public async Task Order_is_queue_order_across_post_kinds()
    {
        await using SipSerialExecutor executor = NewExecutor(capacity: 4);
        var gate = new TaskCompletionSource();
        var order = new ConcurrentQueue<string>();
        Assert.True(executor.TryPost(new TestItem(async _ => await gate.Task)));
        Assert.True(executor.TryPost(new TestItem(_ => Record(order, "bounded-1"))));
        Assert.True(executor.PostRequired(new TestItem(_ => Record(order, "required-1"))));
        Task invoked = executor.InvokeAsync(_ => Record(order, "invoke"));
        Assert.True(executor.TryPost(new TestItem(_ => Record(order, "bounded-2"))));

        gate.SetResult();
        await invoked.WithTimeout();
        await DialogTestHelpers.FlushAsync(executor);

        Assert.Equal(["bounded-1", "required-1", "invoke", "bounded-2"], order);
    }

    [Fact]
    public async Task Bounded_queue_refuses_when_full_but_required_items_are_never_refused()
    {
        // Design section 11.2: a full dialog queue refuses new requests; responses and ACKs are never dropped for pressure.
        await using SipSerialExecutor executor = NewExecutor(capacity: 3);
        var gate = new TaskCompletionSource();
        int ran = 0;
        Assert.True(executor.TryPost(new TestItem(async _ => await gate.Task)));
        await DialogTestHelpers.WaitUntilAsync(() => executor.PendingBounded == 0);

        for (int i = 0; i < 3; i++)
        {
            Assert.True(executor.TryPost(new TestItem(_ => Count(ref ran))));
        }

        Assert.False(executor.TryPost(new TestItem(_ => Count(ref ran))));
        Assert.Equal(3, executor.PendingBounded);
        for (int i = 0; i < 100; i++)
        {
            Assert.True(executor.PostRequired(new TestItem(_ => Count(ref ran))));
        }

        gate.SetResult();
        await DialogTestHelpers.FlushAsync(executor);
        Assert.Equal(103, Volatile.Read(ref ran));
        Assert.True(executor.TryPost(new TestItem(_ => ValueTask.CompletedTask)));
    }

    [Fact]
    public async Task PostAsync_waits_for_room_then_runs_in_admission_order()
    {
        await using SipSerialExecutor executor = NewExecutor(capacity: 1);
        var gate = new TaskCompletionSource();
        var order = new ConcurrentQueue<int>();
        Assert.True(executor.TryPost(new TestItem(async _ => await gate.Task)));
        await DialogTestHelpers.WaitUntilAsync(() => executor.PendingBounded == 0);
        Assert.True(executor.TryPost(new TestItem(_ => Record(order, 1))));

        ValueTask waiting = executor.PostAsync(new TestItem(_ => Record(order, 2)));
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);

        gate.SetResult();
        await waiting;
        await DialogTestHelpers.FlushAsync(executor);
        Assert.Equal([1, 2], order);
    }

    [Fact]
    public async Task PostAsync_honours_its_cancellation_token_while_waiting()
    {
        await using SipSerialExecutor executor = NewExecutor(capacity: 1);
        var gate = new TaskCompletionSource();
        Assert.True(executor.TryPost(new TestItem(async _ => await gate.Task)));
        await DialogTestHelpers.WaitUntilAsync(() => executor.PendingBounded == 0);
        Assert.True(executor.TryPost(new TestItem(_ => ValueTask.CompletedTask)));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await executor.PostAsync(new TestItem(_ => ValueTask.CompletedTask), cancel.Token));

        gate.SetResult();
    }

    [Fact]
    public async Task InvokeAsync_returns_results_and_surfaces_exceptions_to_the_caller()
    {
        var reported = new ConcurrentQueue<Exception>();
        await using SipSerialExecutor executor = NewExecutor(onError: reported.Enqueue);

        int value = await executor.InvokeAsync(_ => ValueTask.FromResult(42));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.InvokeAsync<int>(_ => throw new InvalidOperationException("boom")));

        Assert.Equal(42, value);
        Assert.Equal("boom", failure.Message);
        Assert.Empty(reported);
        Assert.Equal(0, executor.FaultCount);
    }

    [Fact]
    public async Task Exceptions_of_posted_items_are_reported_and_the_loop_goes_on()
    {
        var reported = new ConcurrentQueue<Exception>();
        await using SipSerialExecutor executor = NewExecutor(onError: reported.Enqueue);
        int after = 0;

        Assert.True(executor.TryPost(new TestItem(_ => throw new InvalidOperationException("first"))));
        Assert.True(executor.PostRequired(new TestItem(async _ =>
        {
            await Task.Yield();
            throw new FormatException("second");
        })));
        Assert.True(executor.TryPost(new TestItem(_ => Count(ref after))));
        await DialogTestHelpers.FlushAsync(executor);

        Assert.Equal(["first", "second"], reported.Select(exception => exception.Message));
        Assert.Equal(2, executor.FaultCount);
        Assert.Equal(1, after);
    }

    [Fact]
    public async Task Work_items_see_IsCurrent_across_awaits_and_invoke_inline_without_deadlock()
    {
        await using SipSerialExecutor executor = NewExecutor(capacity: 1);
        bool before = true, inside = false, afterAwait = false, inlineRan = false;

        before = executor.IsCurrent;
        await executor.InvokeAsync(async _ =>
        {
            inside = executor.IsCurrent;
            await Task.Delay(1);
            afterAwait = executor.IsCurrent;

            // Re-entrant InvokeAsync runs inline: queuing it would wait for this very item.
            int result = await executor.InvokeAsync(_ =>
            {
                inlineRan = true;
                return ValueTask.FromResult(7);
            });
            Assert.Equal(7, result);
        }).WithTimeout();

        Assert.False(before);
        Assert.True(inside);
        Assert.True(afterAwait);
        Assert.True(inlineRan);
    }

    [Fact]
    public async Task Dispose_runs_queued_items_with_a_cancelled_token_and_refuses_new_ones()
    {
        SipSerialExecutor executor = NewExecutor(capacity: 2);
        var gate = new TaskCompletionSource();
        var tokens = new ConcurrentQueue<bool>();
        Assert.True(executor.TryPost(new TestItem(async _ => await gate.Task)));
        await DialogTestHelpers.WaitUntilAsync(() => executor.PendingBounded == 0);
        Assert.True(executor.TryPost(new TestItem(token => Record(tokens, token.IsCancellationRequested))));
        Assert.True(executor.PostRequired(new TestItem(token => Record(tokens, token.IsCancellationRequested))));
        Assert.True(executor.TryPost(new TestItem(token => Record(tokens, token.IsCancellationRequested))));
        ValueTask waiter = executor.PostAsync(new TestItem(_ => ValueTask.CompletedTask));

        ValueTask disposing = executor.DisposeAsync();
        Assert.True(executor.Stopping.IsCancellationRequested);
        Assert.False(executor.TryPost(new TestItem(_ => ValueTask.CompletedTask)));
        Assert.False(executor.PostRequired(new TestItem(_ => ValueTask.CompletedTask)));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waiter);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => executor.InvokeAsync(_ => ValueTask.CompletedTask));
        gate.SetResult();
        await disposing;

        Assert.Equal([true, true, true], tokens);
        Assert.True(executor.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Dispose_from_inside_a_work_item_does_not_wait_for_itself()
    {
        SipSerialExecutor executor = NewExecutor();

        await executor.InvokeAsync(async _ => await executor.DisposeAsync()).WithTimeout();
        await executor.Completion.WithTimeout();

        Assert.True(executor.IsDisposed);
    }

    [Fact]
    public async Task Timers_fire_on_the_executor_and_stale_expiries_are_dropped()
    {
        var time = new ConcurrentManualTime();
        await using SipSerialExecutor executor = NewExecutor(time: time);
        var fired = new ConcurrentQueue<string>();
        ITimer timer = executor.CreateTimer(_ =>
        {
            fired.Enqueue(executor.IsCurrent ? "on-executor" : "elsewhere");
            return ValueTask.CompletedTask;
        });

        timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        time.Advance(TimeSpan.FromMilliseconds(999));
        await DialogTestHelpers.FlushAsync(executor);
        Assert.Empty(fired);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await DialogTestHelpers.FlushAsync(executor);
        Assert.Equal(["on-executor"], fired);

        // An expiry queued behind a busy item, then superseded by Change, must not run.
        var gate = new TaskCompletionSource();
        Assert.True(executor.TryPost(new TestItem(async _ => await gate.Task)));
        timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        time.Advance(TimeSpan.FromSeconds(1));
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        gate.SetResult();
        await DialogTestHelpers.FlushAsync(executor);
        Assert.Single(fired);

        // Periodic expiries each run; disposal stops them, including one already queued.
        timer.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromSeconds(3));
        await DialogTestHelpers.FlushAsync(executor);
        Assert.Equal(4, fired.Count);
        gate = new TaskCompletionSource();
        Assert.True(executor.TryPost(new TestItem(async _ => await gate.Task)));
        time.Advance(TimeSpan.FromSeconds(1));
        timer.Dispose();
        gate.SetResult();
        time.Advance(TimeSpan.FromSeconds(5));
        await DialogTestHelpers.FlushAsync(executor);
        Assert.Equal(4, fired.Count);
        Assert.False(timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan));
    }

    [Fact]
    public async Task Disposing_the_executor_disposes_its_timers()
    {
        var time = new ConcurrentManualTime();
        SipSerialExecutor executor = NewExecutor(time: time);
        int fired = 0;
        ITimer timer = executor.CreateTimer(_ => Count(ref fired));
        timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);

        await executor.DisposeAsync();
        time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(0, fired);
        Assert.Throws<ObjectDisposedException>(() => executor.CreateTimer(_ => ValueTask.CompletedTask));
    }

    [Fact]
    public void Capacity_is_validated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipSerialExecutor(0, TimeProvider.System));
    }

    private static ValueTask Record<T>(ConcurrentQueue<T> queue, T value)
    {
        queue.Enqueue(value);
        return ValueTask.CompletedTask;
    }

    private static ValueTask Count(ref int counter)
    {
        Interlocked.Increment(ref counter);
        return ValueTask.CompletedTask;
    }

    private sealed class TestItem(Func<CancellationToken, ValueTask> work) : SipWorkItem
    {
        public override ValueTask RunAsync(CancellationToken cancellationToken) => work(cancellationToken);
    }
}
