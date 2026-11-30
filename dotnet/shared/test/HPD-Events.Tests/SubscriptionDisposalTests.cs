using HPD.Events;
using HPD.Events.Core;

namespace HPD.Events.Tests;

public class SubscriptionDisposalTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private sealed record Ping(int Number) : Event;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHandlerCanUnsubscribeItself(bool afterAnAwait)
    {
        using var coordinator = new EventCoordinator();
        var returned = Signal();
        var ready = Signal();
        IDisposable? subscription = null;
        subscription = coordinator.Subscribe<Ping>(async _ =>
        {
            await ready.Task;
            if (afterAnAwait)
                await Task.Yield();
            subscription!.Dispose();
            returned.TrySetResult();
        });

        coordinator.Emit(new Ping(1));
        ready.TrySetResult();

        await returned.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task CodeThatContinuesOnTheHandlersOwnCall_CanUnsubscribe()
    {
        using var coordinator = new EventCoordinator();
        // Completed by the handler, so what awaits it continues inside the handler's call.
        var received = new TaskCompletionSource();
        var done = Signal();
        var subscription = coordinator.Subscribe<Ping>(_ =>
        {
            received.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var listener = Listen();

        coordinator.Emit(new Ping(1));

        await done.Task.WaitAsync(Wait);
        await listener.WaitAsync(Wait);

        async Task Listen()
        {
            await received.Task.ConfigureAwait(false);
            subscription.Dispose();
            done.TrySetResult();
        }
    }

    [Fact]
    public async Task AfterAHandlerUnsubscribesItself_WaitingEventsAreNotDelivered()
    {
        using var coordinator = new EventCoordinator();
        var seen = new List<int>();
        var emitted = Signal();
        var returned = Signal();
        IDisposable? subscription = null;
        subscription = coordinator.Subscribe<Ping>(async ping =>
        {
            await emitted.Task;
            lock (seen) seen.Add(ping.Number);
            subscription!.Dispose();
            returned.TrySetResult();
        });

        coordinator.Emit(new Ping(1));
        coordinator.Emit(new Ping(2));
        coordinator.Emit(new Ping(3));
        emitted.TrySetResult();
        await returned.Task.WaitAsync(Wait);
        await Task.Delay(100);

        lock (seen) Assert.Equal([1], seen);
    }

    [Fact]
    public async Task UnsubscribingFromOutside_StillWaitsForTheRunningHandler()
    {
        using var coordinator = new EventCoordinator();
        var entered = Signal();
        var release = Signal();
        var finished = false;
        var subscription = coordinator.Subscribe<Ping>(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            finished = true;
        });
        coordinator.Emit(new Ping(1));
        await entered.Task.WaitAsync(Wait);

        var disposing = Task.Run(subscription.Dispose);
        await Task.Delay(100);
        Assert.False(disposing.IsCompleted);
        release.TrySetResult();
        await disposing.WaitAsync(Wait);

        Assert.True(finished);
    }
}
