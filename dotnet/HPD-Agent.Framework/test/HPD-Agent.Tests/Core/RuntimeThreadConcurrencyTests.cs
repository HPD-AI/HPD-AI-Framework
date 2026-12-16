using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;

namespace HPD.Agent.Tests.Core;

public sealed class RuntimeThreadConcurrencyTests
{
    [Fact]
    public async Task DifferentThreads_RunConcurrently()
    {
        var client = new RendezvousChatClient(expected: 2);
        await using var agent = await BuildAsync(client);
        var first = (await agent.CreateSessionAsync()).SessionId;
        var second = (await agent.CreateSessionAsync()).SessionId;

        var runs = Task.WhenAll(
            agent.RunAsync("first", sessionId: first),
            agent.RunAsync("second", sessionId: second));

        // Each turn waits until both are in the model at once; a serial runtime would never get there.
        await client.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await runs.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.MaxConcurrent);
    }

    [Fact]
    public async Task OneThread_RunsOneInputAtATime()
    {
        var client = new RendezvousChatClient(expected: 1);
        await using var agent = await BuildAsync(client);
        var session = (await agent.CreateSessionAsync()).SessionId;

        await Task.WhenAll(
            agent.RunAsync("first", sessionId: session),
            agent.RunAsync("second", sessionId: session)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, client.MaxConcurrent);
    }

    [Fact]
    public async Task OneThread_SecondAgentWaitsForTheFirstAgentsTurn()
    {
        var client = new GatedChatClient();
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", Config("first"), isDefault: true)
            .AddAgent("second", Config("second"))
            .BuildAsync();
        var session = (await runtime.CreateSessionAsync()).SessionId;

        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = runtime.RunAsync("go", sessionId: session, agentId: "second");

        // Before the thread lease could wait, the second agent failed at once with thread_execution_busy.
        await Task.Delay(200);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, client.Calls);

        client.Release.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.Calls);
        Assert.Equal(1, client.MaxConcurrent);
    }

    [Fact]
    public async Task Join_AnotherAgentsTurn_IsReportedAsQueued()
    {
        var (client, runtime, session) = await TwoAgentsAsync();
        await using var _ = runtime;
        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = runtime.RunAsync(Message("go", session, "second"), new AgentRunOptions());

        var start = Assert.IsType<AgentAdmission.Queued>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(string.IsNullOrEmpty(start.ActiveThreadExecutionId));
        client.Release.TrySetResult();
        Assert.IsType<AgentInputResult.Completed>(await second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task Queue_SameAgent_RunsAsATurnOfItsOwnInsteadOfJoining()
    {
        var (client, runtime, session) = await TwoAgentsAsync();
        await using var _ = runtime;
        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = runtime.RunAsync(
            Message("next", session, "first"),
            new AgentRunOptions { WhenBusy = AgentBusyBehavior.Queue });

        Assert.IsType<AgentAdmission.Queued>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        client.Release.TrySetResult();
        Assert.IsType<AgentInputResult.Completed>(await second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.Calls);
        Assert.Equal(1, client.MaxConcurrent);
    }

    [Fact]
    public async Task Interrupt_CancelsAnotherAgentsTurnAndRunsNext()
    {
        var (client, runtime, session) = await TwoAgentsAsync();
        await using var _ = runtime;
        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var active = await ThreadExecutionControllerRegistry.For(runtime.SessionStore)
            .FindActiveAsync(new ThreadKey(session, (await runtime.SessionStore.LoadSessionAsync(session))!.FirstThreadId!));

        // The first turn is never released: only the interrupt can end it.
        var second = runtime.RunAsync(
            Message("now", session, "second"),
            new AgentRunOptions { WhenBusy = AgentBusyBehavior.Interrupt });

        var interrupted = Assert.IsType<AgentAdmission.Interrupted>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(active.ThreadExecutionId, interrupted.CancelledThreadExecutionId);
        Assert.NotEqual(interrupted.CancelledThreadExecutionId, interrupted.ThreadExecutionId);

        Assert.IsType<AgentInputResult.Completed>(await second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await Task.WhenAny(first).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.Calls);
        Assert.Equal(1, client.MaxConcurrent);
    }

    [Fact]
    public async Task Reject_BusyThread_DoesNotRun()
    {
        var (client, runtime, session) = await TwoAgentsAsync();
        await using var _ = runtime;
        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = runtime.RunAsync(
            Message("go", session, "second"),
            new AgentRunOptions { WhenBusy = AgentBusyBehavior.Reject });

        Assert.IsType<AgentAdmission.Rejected>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<AgentInputResult.NotRun>(await second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        client.Release.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task AgentDefault_AppliesWhenTheCallDoesNotChoose()
    {
        // The first agent queues by default, so its own follow-up does not join the running turn.
        var (client, runtime, session) = await TwoAgentsAsync(firstWhenBusy: AgentBusyBehavior.Queue);
        await using var _ = runtime;
        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = runtime.RunAsync(Message("next", session, "first"), options: null);

        Assert.IsType<AgentAdmission.Queued>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        client.Release.TrySetResult();
        Assert.IsType<AgentInputResult.Completed>(await second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task CallChoice_OverridesTheAgentDefault()
    {
        var (client, runtime, session) = await TwoAgentsAsync(secondWhenBusy: AgentBusyBehavior.Reject);
        await using var _ = runtime;
        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var rejected = runtime.RunAsync(Message("go", session, "second"), options: null);
        var queued = runtime.RunAsync(
            Message("go", session, "second"),
            new AgentRunOptions { WhenBusy = AgentBusyBehavior.Queue });

        Assert.IsType<AgentAdmission.Rejected>(await rejected.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<AgentAdmission.Queued>(await queued.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        client.Release.TrySetResult();
        Assert.IsType<AgentInputResult.Completed>(await queued.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task Shutdown_ReleasesAnInputWaitingForTheThread()
    {
        // Disposal drains running turns for GracefulDrainTimeout before cancelling them.
        var client = new GatedChatClient();
        var drain = new AgentShutdownOptions { GracefulDrainTimeout = TimeSpan.FromMilliseconds(200) };
        var firstConfig = Config("first");
        firstConfig = firstConfig with { Shutdown = drain };
        var secondConfig = Config("second");
        secondConfig = secondConfig with { Shutdown = drain };
        var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", firstConfig, isDefault: true)
            .AddAgent("second", secondConfig)
            .BuildAsync();
        var session = (await runtime.CreateSessionAsync()).SessionId;
        var first = runtime.RunAsync("hold", sessionId: session, agentId: "first");
        await client.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = runtime.RunAsync(Message("go", session, "second"), new AgentRunOptions { WhenBusy = AgentBusyBehavior.Queue });
        Assert.IsType<AgentAdmission.Queued>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));

        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // The running turn is cancelled after its drain; the waiter leaves the line and never runs.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, client.Calls);
    }

    private static async Task<(GatedChatClient Client, AgentRuntime Runtime, string Session)> TwoAgentsAsync(
        AgentBusyBehavior firstWhenBusy = AgentBusyBehavior.Join,
        AgentBusyBehavior secondWhenBusy = AgentBusyBehavior.Join)
    {
        var client = new GatedChatClient();
        var firstConfig = Config("first");
        firstConfig = firstConfig with { WhenBusy = firstWhenBusy };
        var secondConfig = Config("second");
        secondConfig = secondConfig with { WhenBusy = secondWhenBusy };
        var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", firstConfig, isDefault: true)
            .AddAgent("second", secondConfig)
            .BuildAsync();
        return (client, runtime, (await runtime.CreateSessionAsync()).SessionId);
    }

    private static UserMessagesInputEvent Message(string text, string session, string agent) => new()
    {
        Messages = [new ChatMessage(ChatRole.User, text)],
        SessionId = session,
        AgentId = agent
    };

    private static AgentConfig Config(string name) => new()
    {
        Name = name,
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };

    private static Task<AgentRuntime> BuildAsync(IChatClient client) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("concurrency", new AgentConfig
            {
                Name = "concurrency",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            })
            .BuildAsync();

    /// <summary>Holds each call until <c>expected</c> calls are in flight, and records the peak.</summary>
    private sealed class RendezvousChatClient(int expected) : IChatClient
    {
        private int _inFlight;
        private int _max;
        public TaskCompletionSource AllEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MaxConcurrent => Volatile.Read(ref _max);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            try { return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            try { yield return new ChatResponseUpdate(ChatRole.Assistant, "ok"); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen) { }
            if (now >= expected)
                AllEntered.TrySetResult();
            await AllEntered.Task.WaitAsync(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("rendezvous", null, "test-model") : null;

        public void Dispose() { }
    }

    /// <summary>Holds the first call until released, and records how many calls overlap.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private int _calls;
        private int _inFlight;
        private int _max;
        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);
        public int MaxConcurrent => Volatile.Read(ref _max);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            try { return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            try { yield return new ChatResponseUpdate(ChatRole.Assistant, "ok"); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen) { }
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstEntered.TrySetResult();
                try { await Release.Task.WaitAsync(cancellationToken); }
                catch
                {
                    // A cancelled call never reaches the caller's finally, so it leaves here.
                    Interlocked.Decrement(ref _inFlight);
                    throw;
                }
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("gated", null, "test-model") : null;

        public void Dispose() { }
    }
}
