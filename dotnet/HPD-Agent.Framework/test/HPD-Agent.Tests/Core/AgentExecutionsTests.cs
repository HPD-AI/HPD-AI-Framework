using System.Reflection;
using System.Runtime.CompilerServices;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

public sealed class AgentExecutionsTests
{
    [Fact]
    public async Task ListAsync_ReturnsEveryAgentsExecutionsOldestFirst()
    {
        var client = new GatedChatClient();
        client.Release();
        await using var agent = await BuildAsync(client);
        await agent.Agents.CreateAsync("planner", new AgentConfig
        {
            Name = "Planner",
            Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
        });
        var thread = (await agent.CreateSessionAsync()).Key;

        await agent.RunAsync(Message(thread, "first"));
        await agent.RunAsync(Message(thread, "second") with { AgentId = "planner" });

        var executions = await agent.Executions.ListAsync(thread);

        Assert.NotNull(executions);
        Assert.Equal([(await agent.GetAgentAsync()).AgentId, "planner"], executions!.Select(static execution => execution.AgentId));
        Assert.All(executions, static execution => Assert.Equal(ThreadExecutionStatus.Succeeded, execution.Status));
        Assert.All(executions, static execution => Assert.NotNull(execution.FinishedAt));
    }

    [Fact]
    public async Task QueryAsync_ReturnsOneAgentsExecutionsAcrossSessionsNewestFirst()
    {
        var client = new GatedChatClient();
        client.Release();
        await using var agent = await BuildAsync(client);
        await agent.Agents.CreateAsync("planner", new AgentConfig
        {
            Name = "Planner",
            Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
        });
        var first = (await agent.CreateSessionAsync()).Key;
        var second = (await agent.CreateSessionAsync()).Key;

        await agent.RunAsync(Message(first, "one"));
        await agent.RunAsync(Message(first, "two") with { AgentId = "planner" });
        await agent.RunAsync(Message(second, "three"));

        var all = await agent.Executions.QueryAsync(new ThreadExecutionQuery((await agent.GetAgentAsync()).AgentId));
        var inSecond = await agent.Executions.QueryAsync(new ThreadExecutionQuery((await agent.GetAgentAsync()).AgentId, second.SessionId));
        var planner = await agent.Executions.QueryAsync(new ThreadExecutionQuery("planner"));

        Assert.Equal([second.SessionId, first.SessionId], all.Select(static execution => execution.SessionId));
        var defaultAgent = await agent.GetAgentAsync();
        Assert.All(all, execution => Assert.Equal(defaultAgent.AgentId, execution.AgentId));
        Assert.All(all, static execution => Assert.Equal(ThreadExecutionStatus.Succeeded, execution.Status));
        Assert.Equal(second.SessionId, Assert.Single(inSecond).SessionId);
        Assert.Equal(first.SessionId, Assert.Single(planner).SessionId);
    }

    [Fact]
    public async Task ListAsync_MarksTheLiveExecutionActive()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var thread = (await agent.CreateSessionAsync()).Key;

        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));

        var live = Assert.Single((await agent.Executions.ListAsync(thread))!);
        Assert.Equal(started.ThreadExecutionId, live.ThreadExecutionId);
        Assert.Equal(ThreadExecutionStatus.Active, live.Status);
        Assert.False(live.IsTerminal);

        client.Release();
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ListAndGet_ReturnNullForAnUnknownThreadOrExecution()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var thread = (await agent.CreateSessionAsync()).Key;

        Assert.Null(await agent.Executions.ListAsync(new ThreadKey(thread.SessionId, "missing")));
        Assert.Null(await agent.Executions.GetAsync(thread, "missing"));
        Assert.Null(await agent.Executions.WaitForFinishAsync(thread, "missing"));
    }

    [Fact]
    public async Task WaitForFinishAsync_ReturnsWhenTheExecutionFinishes()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var thread = (await agent.CreateSessionAsync()).Key;
        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));

        var wait = agent.Executions.WaitForFinishAsync(thread, started.ThreadExecutionId);
        await Task.Delay(100);
        Assert.False(wait.IsCompleted);

        client.Release();
        var finished = await wait.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ThreadExecutionStatus.Succeeded, finished!.Status);
        Assert.True(finished.IsTerminal);
    }

    [Fact]
    public async Task WaitForFinishAsync_ReturnsAtOnceForAnEndedExecution()
    {
        var client = new GatedChatClient();
        client.Release();
        await using var agent = await BuildAsync(client);
        var thread = (await agent.CreateSessionAsync()).Key;
        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        var finished = await agent.Executions
            .WaitForFinishAsync(thread, started.ThreadExecutionId)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(ThreadExecutionStatus.Succeeded, finished!.Status);
    }

    [Fact]
    public async Task WaitForFinishAsync_AfterCancel_ReturnsTheCancelledExecution()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var thread = (await agent.CreateSessionAsync()).Key;
        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cancel = await agent.RunAsync(new CancelInputEvent
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            ThreadExecutionId = started.ThreadExecutionId
        });
        Assert.Equal(AgentInputDisposition.Accepted, Assert.IsType<AgentInputResult.Control>(cancel).Disposition);

        var finished = await agent.Executions
            .WaitForFinishAsync(thread, started.ThreadExecutionId)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ThreadExecutionStatus.Cancelled, finished!.Status);
        await Task.WhenAny(run.Completion).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task WaitForFinishAsync_StopsOnTheCallersToken()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var thread = (await agent.CreateSessionAsync()).Key;
        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            agent.Executions.WaitForFinishAsync(thread, started.ThreadExecutionId, stop.Token));

        // Stopping the wait leaves the execution running.
        Assert.Equal(ThreadExecutionStatus.Active,
            (await agent.Executions.GetAsync(thread, started.ThreadExecutionId))!.Status);
        client.Release();
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task GetStateAsync_OnceTheFinishIsInTheJournal_ReportsNothingRunning()
    {
        // The finish is committed just before the execution gives up its thread. A client that reads its state in
        // between starts after the finish and would never see the execution end.
        var client = new GatedChatClient();
        var store = FinishObservingStore.Over(
            new InMemorySessionStore(TestEventApplication.Composition.Codec), out var observing);
        await using var agent = await BuildAsync(client, store);
        var thread = (await agent.CreateSessionAsync()).Key;
        ActiveThreadExecutionLookup? lookup = null;
        AgentThreadState? state = null;
        observing.Finished = async () =>
        {
            lookup = await agent.Executions.GetActiveAsync(thread);
            state = await agent.Executions.GetStateAsync(thread);
        };

        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        var running = await agent.Executions.GetStateAsync(thread);
        client.Release();
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(started.ThreadExecutionId, running!.Active.ThreadExecutionId);
        Assert.True(lookup!.IsActive);
        Assert.False(state!.Active.IsActive);
        Assert.Equal((await store.GetThreadEventHeadAsync(thread))!.Cursor, state.Head);
    }

    [Fact]
    public async Task ListAsync_WhenTheExecutionEndsBetweenItsTwoReads_ReportsItsFinish_AndLeavesOutOneThatStartedSince()
    {
        var client = new GatedChatClient();
        var store = FinishObservingStore.Over(
            new InMemorySessionStore(TestEventApplication.Composition.Codec), out var observing);
        await using var agent = await BuildAsync(client, store);
        var thread = (await agent.CreateSessionAsync()).Key;
        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var reads = 0;
        observing.HeadRead.Value = async read =>
        {
            if (++reads == 2)
                await store.AppendThreadEventsAsync(thread, [new ThreadExecutionStartedEvent("later", "executions", DateTimeOffset.UtcNow)
                {
                    SessionId = thread.SessionId,
                    ThreadId = thread.ThreadId
                }]);
            var head = await read();
            await EndAsync(client, run);
            return head;
        };

        var executions = await agent.Executions.ListAsync(thread);

        var execution = Assert.Single(executions!);
        Assert.Equal(started.ThreadExecutionId, execution.ThreadExecutionId);
        Assert.Equal(ThreadExecutionStatus.Succeeded, execution.Status);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task GetActivityAsync_WhenTheExecutionEndsBetweenItsTwoReads_ReportsItsFinish()
    {
        var client = new GatedChatClient();
        var store = FinishObservingStore.Over(
            new InMemorySessionStore(TestEventApplication.Composition.Codec), out var observing);
        await using var agent = await BuildAsync(client, store);
        var thread = (await agent.CreateSessionAsync()).Key;
        var run = agent.RunAsync(Message(thread, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        observing.HeadRead.Value = async read =>
        {
            var head = await read();
            await EndAsync(client, run);
            return head;
        };

        var activity = await agent.Executions.GetActivityAsync(thread);

        Assert.Equal(started.ThreadExecutionId, activity.ExecutionId);
        Assert.Equal("stopped without result", activity.Status);
    }

    private static async Task EndAsync(GatedChatClient client, AgentRun run)
    {
        client.Release();
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Passes everything on, and reports when an execution's finish was committed, before the caller hears of it.
    /// </summary>
    public class FinishObservingStore : DispatchProxy
    {
        private ISessionStore _inner = null!;

        internal Func<Task>? Finished { get; set; }

        /// <summary>Runs around each look at a thread's head by the test itself, not by the running turn.</summary>
        internal AsyncLocal<Func<Func<ValueTask<ThreadEventHead?>>, ValueTask<ThreadEventHead?>>?> HeadRead { get; } = new();

        internal static ISessionStore Over(ISessionStore inner, out FinishObservingStore observing)
        {
            var proxy = Create<ISessionStore, FinishObservingStore>();
            observing = (FinishObservingStore)(object)proxy;
            observing._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(ISessionStore.GetThreadEventHeadAsync) && HeadRead.Value is { } headRead)
                return headRead(() => (ValueTask<ThreadEventHead?>)method.Invoke(_inner, args)!);
            var result = method.Invoke(_inner, args);
            return method.Name == nameof(ISessionStore.AppendThreadEventsAsync) &&
                   ((IReadOnlyList<AgentEvent>)args![1]!).Any(static evt => evt is ThreadExecutionFinishedEvent)
                ? ObserveAsync((ValueTask<ThreadEventAppendResult>)result!)
                : result;
        }

        private async ValueTask<ThreadEventAppendResult> ObserveAsync(ValueTask<ThreadEventAppendResult> append)
        {
            var result = await append;
            if (Finished is { } finished)
                await finished();
            return result;
        }
    }

    private static UserMessagesInputEvent Message(ThreadKey thread, string text) => new()
    {
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Messages = [new ChatMessage(ChatRole.User, text)]
    };

    private static Task<AgentRuntime> BuildAsync(IChatClient client, ISessionStore? store = null)
    {
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition);
        if (store is not null)
            builder.WithSessionStore(store);
        return builder
            .AddAgent("executions", new AgentConfig
            {
                Name = "executions",
                Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
            })
            .BuildAsync();
    }

    /// <summary>Holds every model call until released or cancelled.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("gated", null, "test-model") : null;

        public void Dispose() { }
    }
}
