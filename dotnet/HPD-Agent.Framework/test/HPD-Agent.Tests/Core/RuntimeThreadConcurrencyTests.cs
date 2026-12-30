using HPD.Agent.Providers;
using HPD.Agent.Middleware;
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

    // What a user says stays when a newer message takes its place before the turn has written it, as the turn's filters
    // leave it.
    [Theory]
    [InlineData("my mail is ada@example.com", "my mail is [EMAIL_REDACTED]")]
    [InlineData("first", "first")]
    [InlineData("refuse", null)]
    public async Task Interrupt_BeforeTheMessageIsWritten_KeepsWhatItsFiltersLeaveOfIt(string said, string? kept)
    {
        var hook = new HeldHook();
        var client = new AnswersLastClient();
        await using var runtime = await HookedAsync(client, hook);
        var thread = (await runtime.CreateSessionAsync()).Key;
        var first = Interrupt(runtime, thread, said);
        await hook.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var last = Interrupt(runtime, thread, "last");
        await Task.Delay(200);
        hook.Release.TrySetResult();

        Assert.IsType<AgentInputResult.Completed>(await last.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<Exception>(() => first.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        string[] history = kept is null ? ["last"] : [kept, "last"];
        Assert.Equal(history, await SaidAsync(runtime, thread));
        Assert.Equal(history, client.Answered);
    }

    [Fact]
    public async Task Interrupt_SeveralInQuickSuccession_KeepsEachMessage_AndAnswersTheLast()
    {
        var hook = new HeldHook();
        var client = new AnswersLastClient();
        await using var runtime = await HookedAsync(client, hook);
        var thread = (await runtime.CreateSessionAsync()).Key;
        var first = Interrupt(runtime, thread, "first");
        await hook.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Both wait for the first to be written. The client never answers the second, so only the last can end it.
        var second = Interrupt(runtime, thread, "second");
        await Task.Delay(200);
        var last = Interrupt(runtime, thread, "last");
        await Task.Delay(200);
        hook.Release.TrySetResult();

        Assert.IsType<AgentInputResult.Completed>(await last.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["first", "second", "last"], await SaidAsync(runtime, thread));
        Assert.Equal(["first", "second", "last"], client.Answered);
    }

    [Fact]
    public async Task Interrupt_AHookThatDoesNotEnd_HoldsTheNewerMessageOnlySoLong()
    {
        var hook = new HeldHook();
        var client = new AnswersLastClient();
        await using var runtime = await HookedAsync(client, hook);
        var thread = (await runtime.CreateSessionAsync()).Key;
        _ = Interrupt(runtime, thread, "first");
        await hook.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var last = Interrupt(runtime, thread, "last");

        Assert.IsType<AgentInputResult.Completed>(await last.Completion.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(["last"], await SaidAsync(runtime, thread));
    }

    [Fact]
    public async Task Interrupt_ByMoreAndMoreMessages_DoesNotMakeAHookThatDoesNotEndHoldThemLonger()
    {
        var hook = new HeldHook();
        await using var runtime = await HookedAsync(new AnswersLastClient(), hook);
        var thread = (await runtime.CreateSessionAsync()).Key;
        var first = Interrupt(runtime, thread, "first");
        await hook.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        using var stop = new CancellationTokenSource();

        // One a second for as long as the first is held: if each started the wait again, it would not end.
        var talking = Task.Run(async () =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                _ = Interrupt(runtime, thread, "more " + i);
                await Task.Delay(1000);
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Completion.WaitAsync(TimeSpan.FromSeconds(12)));
        stop.Cancel();
        await talking;

        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(since).TotalSeconds, 4.5, 9);
        var last = Interrupt(runtime, thread, "last");
        Assert.IsType<AgentInputResult.Completed>(await last.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Cancel_BeforeTheMessageIsWritten_EndsTheTurnAtOnce_AlsoAfterAnInterrupt()
    {
        var hook = new HeldHook();
        await using var runtime = await HookedAsync(new AnswersLastClient(), hook);
        var thread = (await runtime.CreateSessionAsync()).Key;
        var first = Interrupt(runtime, thread, "first");
        await hook.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var last = Interrupt(runtime, thread, "last");
        await Task.Delay(200);
        Assert.False(first.Completion.IsCompleted);

        var controller = ThreadExecutionControllerRegistry.For(runtime.SessionStore);
        var active = (await controller.FindActiveAsync(thread)).ThreadExecutionId!;
        Assert.True((await controller.CancelAsync(thread, active, "stop")).Accepted);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        await last.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["last"], await SaidAsync(runtime, thread));
    }

    [Fact]
    public async Task Interrupt_WhileAMessageIsAppended_LetsItBeWritten_AndSaysSo()
    {
        var hook = new HeldHook();
        await using var runtime = await HookedAsync(new AnswersLastClient(), hook);
        var thread = (await runtime.CreateSessionAsync()).Key;
        var appending = runtime.AppendUserMessageAsync(thread, new ChatMessage(ChatRole.User, "noted")).AsTask();
        await hook.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var last = Interrupt(runtime, thread, "last");
        await Task.Delay(200);
        hook.Release.TrySetResult();

        await appending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<AgentInputResult.Completed>(await last.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["noted", "last"], await SaidAsync(runtime, thread));
    }

    private static AgentRun Interrupt(AgentRuntime runtime, ThreadKey thread, string text) => runtime.RunAsync(
        new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, text)],
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId
        },
        new AgentRunOptions { WhenBusy = AgentBusyBehavior.Interrupt });

    private static async Task<string[]> SaidAsync(AgentRuntime runtime, ThreadKey thread) =>
        [.. (await runtime.SessionStore.ProjectThreadAsync(
                thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None))!.Messages
            .Where(static message => message.Role == ChatRole.User).Select(static message => message.Text)];

    private static Task<AgentRuntime> HookedAsync(IChatClient client, IAgentMiddleware hook) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("concurrency", Config("concurrency"), isDefault: true)
            .WithMiddleware(hook)
            .WithMiddleware(new PIIMiddleware())
            .BuildAsync();

    // Holds the first turn before its message is written, and refuses some.
    private sealed class HeldHook : IAgentMiddleware
    {
        private int _turns;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken) =>
            context.Input is AppendUserMessageInputEvent ? HoldFirstAsync(cancellationToken) : Task.CompletedTask;

        private async Task HoldFirstAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _turns) > 1)
                return;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            await HoldFirstAsync(cancellationToken);
            if (context.UserInputMessages.Any(static message => message.Text == "refuse"))
                throw new InvalidOperationException("refused");
        }
    }

    // Answers only "last"; any other call waits until it is cancelled.
    private sealed class AnswersLastClient : IChatClient
    {
        public string[] Answered { get; private set; } = [];

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            await GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            string[] said = [.. messages.Where(static message => message.Role == ChatRole.User).Select(static message => message.Text)];
            if (said[^1] != "last")
                await Task.Delay(Timeout.Infinite, cancellationToken);
            Answered = said;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("last", null, "test-model") : null;

        public void Dispose() { }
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
        firstConfig.Shutdown = drain;
        var secondConfig = Config("second");
        secondConfig.Shutdown = drain;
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
        firstConfig.WhenBusy = firstWhenBusy;
        var secondConfig = Config("second");
        secondConfig.WhenBusy = secondWhenBusy;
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
        Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
    };

    private static Task<AgentRuntime> BuildAsync(IChatClient client) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("concurrency", new AgentConfig
            {
                Name = "concurrency",
                Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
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
