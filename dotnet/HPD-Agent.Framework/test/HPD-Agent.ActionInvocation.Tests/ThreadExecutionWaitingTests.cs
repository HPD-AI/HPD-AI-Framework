using HPD.Agent;
using HPD.Agent.Serialization;

namespace HPD.Agent.ActionInvocation.Tests;

/// <summary>Waiting for a busy thread, shared by every agent that uses the same store.</summary>
public sealed class ThreadExecutionWaitingTests
{
    private static readonly ThreadExecutionTerminalResult Succeeded = new(ThreadExecutionOutcome.Succeeded);

    [Fact]
    public async Task WaiterForAnotherAgentStartsWhenTheThreadIsReleased()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Controller.AcquireAsync(fixture.Request("execution-1", fixture.AgentA));

        string? waitedBehind = null;
        var second = fixture.Controller.AcquireAsync(
            fixture.Request("execution-2", fixture.AgentB),
            active => waitedBehind = active).AsTask();

        Assert.Equal("execution-1", waitedBehind);
        Assert.False(second.IsCompleted);

        await fixture.Controller.ReleaseAsync(first, Succeeded);
        var lease = await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("execution-2", lease.ThreadExecutionId);
        Assert.Same(fixture.AgentB, lease.Agent);
        var active = await fixture.Controller.FindActiveAsync(fixture.Thread);
        Assert.Equal("execution-2", active.ThreadExecutionId);
        Assert.Equal("agent-b", active.AgentId);
        await fixture.Controller.ReleaseAsync(lease, Succeeded);

        Assert.Equal(["execution-1", "execution-2"], await fixture.StartedExecutionsAsync());
    }

    [Fact]
    public async Task WaitersRunInArrivalOrder()
    {
        await using var fixture = await Fixture.CreateAsync();
        var lease = await fixture.Controller.AcquireAsync(fixture.Request("execution-0", fixture.AgentA));
        var waiting = Enumerable.Range(1, 4)
            .Select(i => fixture.Controller.AcquireAsync(
                fixture.Request($"execution-{i}", i % 2 == 0 ? fixture.AgentA : fixture.AgentB)).AsTask())
            .ToList();

        foreach (var next in waiting)
        {
            await fixture.Controller.ReleaseAsync(lease, Succeeded);
            lease = await next.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await fixture.Controller.ReleaseAsync(lease, Succeeded);

        Assert.Equal(
            ["execution-0", "execution-1", "execution-2", "execution-3", "execution-4"],
            await fixture.StartedExecutionsAsync());
    }

    [Fact]
    public async Task CancelledWaiterLeavesTheLine()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Controller.AcquireAsync(fixture.Request("execution-1", fixture.AgentA));
        using var cancel = new CancellationTokenSource();
        var leaving = fixture.Controller.AcquireAsync(
            fixture.Request("execution-2", fixture.AgentB), cancellationToken: cancel.Token).AsTask();
        var staying = fixture.Controller.AcquireAsync(fixture.Request("execution-3", fixture.AgentB)).AsTask();

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);

        await fixture.Controller.ReleaseAsync(first, Succeeded);
        var third = await staying.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("execution-3", third.ThreadExecutionId);
        await fixture.Controller.ReleaseAsync(third, Succeeded);

        Assert.Equal(["execution-1", "execution-3"], await fixture.StartedExecutionsAsync());
    }

    [Fact]
    public async Task TryAcquireDoesNotJumpTheLine()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Controller.AcquireAsync(fixture.Request("execution-1", fixture.AgentA));
        var waiting = fixture.Controller.AcquireAsync(fixture.Request("execution-2", fixture.AgentB)).AsTask();

        await fixture.Controller.ReleaseAsync(first, Succeeded);
        var tried = await fixture.Controller.TryAcquireAsync(fixture.Request("execution-3", fixture.AgentA));

        Assert.False(tried.Acquired);
        Assert.Equal("execution-2", tried.ActiveThreadExecutionId);
        await fixture.Controller.ReleaseAsync(await waiting.WaitAsync(TimeSpan.FromSeconds(5)), Succeeded);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly AgentRuntime _runtime;

        private Fixture(InMemorySessionStore store, AgentRuntime runtime, Agent agentA, Agent agentB)
        {
            Store = store;
            _runtime = runtime;
            AgentA = agentA;
            AgentB = agentB;
            Controller = ThreadExecutionControllerRegistry.For(store);
        }

        public ThreadKey Thread { get; } = new("session", "main");
        public InMemorySessionStore Store { get; }
        public Agent AgentA { get; }
        public Agent AgentB { get; }
        public IThreadExecutionController Controller { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
            await store.AppendThreadEventsAsync(
                new ThreadKey("session", "main"),
                [new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow)
                {
                    SessionId = "session",
                    ThreadId = "main"
                }],
                new ThreadAppendCondition(ThreadJournalCursor.Start));
            var runtime = await new AgentRuntimeBuilder()
                .WithSessionStore(store, persistAfterTurn: false)
                .WithEventComposition(CoreAgentEventComposition.Instance)
                .AddAgent("agent-a", new AgentConfig { Name = "agent-a" }, isDefault: true)
                .AddAgent("agent-b", new AgentConfig { Name = "agent-b" })
                .BuildAsync();
            return new Fixture(
                store,
                runtime,
                await runtime.GetAgentAsync("agent-a"),
                await runtime.GetAgentAsync("agent-b"));
        }

        public ThreadExecutionStartRequest Request(string executionId, Agent agent) => new(Thread, executionId, agent);

        public async Task<List<string>> StartedExecutionsAsync()
        {
            var started = new List<string>();
            await foreach (var batch in Store.ReadThreadEventsAsync(Thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
                started.AddRange(batch.Events.OfType<ThreadExecutionStartedEvent>().Select(e => e.ThreadExecutionId));
            return started;
        }

        public ValueTask DisposeAsync() => _runtime.DisposeAsync();
    }
}
