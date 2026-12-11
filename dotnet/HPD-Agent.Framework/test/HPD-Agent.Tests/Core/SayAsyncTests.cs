using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>SayAsync writes assistant text without a model call, inside an execution or as one of its own.</summary>
public sealed class SayAsyncTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RuntimeSay_OutsideAnExecution_RunsInputHooksOnlyAndCallsNoModel()
    {
        var client = new FakeChatClient();
        var hooks = new HookRecorder();
        await using var runtime = await BuildAsync(client, hooks);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await runtime.SayAsync(created, "Welcome back.").AsTask().WaitAsync(Timeout);

        Assert.Empty(client.CapturedRequests);
        Assert.Equal(["BeforeInput:SayInputEvent", "AfterInput:SayInputEvent"], hooks.Calls);
        var message = Assert.Single(await MessagesAsync(runtime, session));
        Assert.Equal(ChatRole.Assistant, message.Role);
        Assert.Equal("Welcome back.", message.Text);
    }

    [Fact]
    public async Task ToolSay_IsCommittedBeforeTheModelReplyThatFollows()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Announce", "call-1");
        client.EnqueueTextResponse("Your order shipped.");
        var tool = HPDAIFunctionFactory.Create(
            async (_, context, cancellationToken) =>
            {
                await context.SayAsync("One moment while I check.", cancellationToken);
                return "shipped";
            },
            new HPDAIFunctionFactoryOptions { Name = "Announce", Description = "Looks up the order." });
        await using var runtime = await BuildAsync(client, configure: config => config.WithNativeFunction(tool));
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await runtime.RunAsync("Where is my order?", sessionId: session).WaitAsync(Timeout);

        var messages = await MessagesAsync(runtime, session);
        Assert.Equal(
            ["user", "assistant", "tool", "assistant:One moment while I check.", "assistant:Your order shipped."],
            messages.Select(Describe));
        // The model's second call already sees the said text, last, after the tool result.
        Assert.Equal(2, client.CapturedRequests.Count);
        var last = client.CapturedRequests[1][^1];
        Assert.Equal(ChatRole.Assistant, last.Role);
        Assert.Equal("One moment while I check.", last.Text);
    }

    [Fact]
    public async Task BeforeInputSay_OnAnInputTheHookCancels_IsCommittedWithoutAModelCall()
    {
        var client = new FakeChatClient();
        var hooks = new HookRecorder
        {
            OnBeforeInput = async (context, cancellationToken) =>
            {
                if (context.Input is not UserMessagesInputEvent)
                    return;
                await context.SayAsync("We are closed today.", cancellationToken);
                context.CancelInput("closed");
            }
        };
        await using var runtime = await BuildAsync(client, hooks);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await runtime.RunAsync("Hello?", sessionId: session).WaitAsync(Timeout);

        Assert.Empty(client.CapturedRequests);
        Assert.DoesNotContain(hooks.Calls, call => call.StartsWith("BeforeMessageTurn", StringComparison.Ordinal));
        var message = Assert.Single(await MessagesAsync(runtime, session));
        Assert.Equal(ChatRole.Assistant, message.Role);
        Assert.Equal("We are closed today.", message.Text);
    }

    [Fact]
    public async Task BeforeInputSay_OnAnInputThatRuns_GoesBeforeTheModelReply()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Here it is.");
        var hooks = new HookRecorder
        {
            OnBeforeInput = (context, cancellationToken) =>
                context.Input is UserMessagesInputEvent
                    ? context.SayAsync("Let me look.", cancellationToken).AsTask()
                    : Task.CompletedTask
        };
        await using var runtime = await BuildAsync(client, hooks);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await runtime.RunAsync("Show me.", sessionId: session).WaitAsync(Timeout);

        Assert.Equal(
            ["user", "assistant:Let me look.", "assistant:Here it is."],
            (await MessagesAsync(runtime, session)).Select(Describe));
    }

    [Fact]
    public async Task TurnHookSay_FromAfterMessageTurn_IsCommittedAfterTheReply()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Done.");
        var hooks = new HookRecorder
        {
            OnAfterMessageTurn = (context, cancellationToken) =>
                context.SayAsync("Anything else?", cancellationToken).AsTask()
        };
        await using var runtime = await BuildAsync(client, hooks);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await runtime.RunAsync("Do it.", sessionId: session).WaitAsync(Timeout);

        Assert.Equal(
            ["user", "assistant:Done.", "assistant:Anything else?"],
            (await MessagesAsync(runtime, session)).Select(Describe));
    }

    [Fact]
    public async Task Say_ReachesObserversAsOrdinaryTextEventsInItsOwnExecution()
    {
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var thread = created;
        var seen = new ConcurrentQueue<AgentEvent>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<AgentEvent>(thread, evt =>
        {
            seen.Enqueue(evt);
            if (evt is ThreadExecutionFinishedEvent)
                finished.TrySetResult();
        });

        await runtime.SayAsync(thread, "Hi there.").AsTask().WaitAsync(Timeout);
        // Delivery to subscribers is asynchronous; the execution's end is the last event.
        await finished.Task.WaitAsync(Timeout);

        var events = seen.ToArray();
        var started = Assert.Single(events.OfType<ThreadExecutionStartedEvent>());
        var start = Assert.Single(events.OfType<TextMessageStartEvent>());
        Assert.Equal("assistant", start.Role);
        Assert.Equal(AgentMessageSource.AssistantOutput, start.Source);
        Assert.Equal(started.ThreadExecutionId, start.ThreadExecutionId);
        var delta = Assert.Single(events.OfType<TextDeltaEvent>());
        Assert.Equal("Hi there.", delta.Text);
        Assert.Equal(start.MessageId, delta.MessageId);
        Assert.Equal(start.MessageId, Assert.Single(events.OfType<TextMessageEndEvent>()).MessageId);
        Assert.Empty(events.OfType<MessageTurnStartedEvent>());
        var order = events.Select(evt => evt.GetType()).ToList();
        Assert.True(order.IndexOf(typeof(ThreadExecutionStartedEvent)) < order.IndexOf(typeof(TextMessageStartEvent)));
    }

    [Fact]
    public async Task Say_IsInTheNextTurnsModelHistory()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Sure.");
        await using var runtime = await BuildAsync(client);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await runtime.SayAsync(created, "Hello, I am your assistant.").AsTask().WaitAsync(Timeout);
        await runtime.RunAsync("Help me.", sessionId: session).WaitAsync(Timeout);

        var request = Assert.Single(client.CapturedRequests);
        var said = request.Single(message => message.Role == ChatRole.Assistant);
        Assert.Equal("Hello, I am your assistant.", said.Text);
        Assert.True(request.IndexOf(said) < request.IndexOf(request.Single(message => message.Role == ChatRole.User)));
    }

    [Fact]
    public async Task RuntimeSay_OnABusyThread_WaitsBehindTheRunningTurn()
    {
        var client = new GatedChatClient();
        await using var runtime = await BuildAsync(client);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var turn = runtime.RunAsync("hold", sessionId: session);
        await client.Entered.Task.WaitAsync(Timeout);

        var say = runtime.SayAsync(created, "Still here.").AsTask();
        await Task.Delay(200);
        Assert.False(say.IsCompleted);

        client.Release.TrySetResult();
        await Task.WhenAll(turn, say).WaitAsync(Timeout);
        Assert.Equal(
            ["user", "assistant:ok", "assistant:Still here."],
            (await MessagesAsync(runtime, session)).Select(Describe));
    }

    [Fact]
    public async Task RuntimeSay_OnAThreadThatDoesNotExist_Throws()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await Assert.ThrowsAsync<SessionNotFoundException>(
            () => runtime.SayAsync(new ThreadKey(session, "missing"), "Hello.").AsTask().WaitAsync(Timeout));
    }

    [Fact]
    public async Task RuntimeSay_WithLabelsAndAnEventRoot_EveryEventOfItsExecutionCarriesThem()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var thread = created;
        var labels = new Dictionary<string, string> { ["channel.kind"] = "test", ["channel.key"] = "room-1" };

        await runtime.SayAsync(
                thread,
                "Hello.",
                new AgentRunOptions { Labels = labels, WhenBusy = AgentBusyBehavior.Reject })
            .AsTask().WaitAsync(Timeout);

        var events = await runtime.SessionStore.CollectThreadEventsAsync(thread);
        var started = Assert.Single(events!.OfType<ThreadExecutionStartedEvent>());
        var execution = events!.Where(evt => evt.ThreadExecutionId == started.ThreadExecutionId).ToList();
        Assert.Contains(execution, evt => evt is TextDeltaEvent { Text: "Hello." });
        Assert.Contains(execution, evt => evt is ThreadExecutionFinishedEvent);
        Assert.All(execution, evt =>
        {
            Assert.NotNull(evt.Labels);
            Assert.Equal("test", evt.Labels!["channel.kind"]);
            Assert.Equal("room-1", evt.Labels!["channel.key"]);
        });
    }

    [Fact]
    public async Task RuntimeSay_OnABusyThread_QueuesEvenWhenTheOptionsAskToReject()
    {
        var client = new GatedChatClient();
        await using var runtime = await BuildAsync(client);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var turn = runtime.RunAsync("hold", sessionId: session);
        await client.Entered.Task.WaitAsync(Timeout);

        var say = runtime.SayAsync(
                created,
                "Still here.",
                new AgentRunOptions { WhenBusy = AgentBusyBehavior.Reject })
            .AsTask();
        await Task.Delay(200);
        Assert.False(say.IsCompleted);

        client.Release.TrySetResult();
        await Task.WhenAll(turn, say).WaitAsync(Timeout);
        Assert.Equal(
            ["user", "assistant:ok", "assistant:Still here."],
            (await MessagesAsync(runtime, session)).Select(Describe));
    }

    [Fact]
    public async Task RuntimeSay_WithAnAgentId_RunsOnThatAgent()
    {
        AgentConfig Config(string name) => new()
        {
            Name = name,
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        };
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("say", Config("say"), isDefault: true)
            .AddAgent("greeter", Config("greeter"))
            .BuildAsync();
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var thread = created;

        await runtime.SayAsync(thread, "Welcome.", agentId: "greeter").AsTask().WaitAsync(Timeout);

        var events = await runtime.SessionStore.CollectThreadEventsAsync(thread);
        Assert.Equal("greeter", Assert.Single(events!.OfType<ThreadExecutionStartedEvent>()).AgentId);
        Assert.Equal("assistant:Welcome.", Describe(Assert.Single(await MessagesAsync(runtime, session))));
    }

    [Fact]
    public async Task RuntimeSay_WithAnUnknownAgentId_Throws()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => runtime.SayAsync(created, "Hi.", agentId: "nobody").AsTask().WaitAsync(Timeout));
        Assert.Empty(await MessagesAsync(runtime, session));
    }

    [Fact]
    public async Task FunctionSay_AfterItsExecutionEnded_Throws()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Keep", "call-1");
        client.EnqueueTextResponse("done");
        FunctionExecutionContext? kept = null;
        var tool = HPDAIFunctionFactory.Create(
            (_, context, _) =>
            {
                kept = context;
                return Task.FromResult<object?>("kept");
            },
            new HPDAIFunctionFactoryOptions { Name = "Keep", Description = "Keeps its context." });
        await using var runtime = await BuildAsync(client, configure: config => config.WithNativeFunction(tool));
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        await runtime.RunAsync("go", sessionId: session).WaitAsync(Timeout);

        await Assert.ThrowsAsync<InvalidOperationException>(() => kept!.SayAsync("late").AsTask());
    }

    private static async Task<AgentRuntime> BuildAsync(
        IChatClient client,
        IAgentMiddleware? middleware = null,
        Func<AgentConfig, AgentConfig>? configure = null)
    {
        var config = new AgentConfig
        {
            Name = "say",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        };
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition);
        if (middleware is not null)
            builder.WithMiddleware(middleware);
        return await builder.AddAgent("say", configure?.Invoke(config) ?? config, isDefault: true).BuildAsync();
    }

    private static async Task<IReadOnlyList<ChatMessage>> MessagesAsync(AgentRuntime runtime, string session)
    {
        var thread = await runtime.SessionStore.ProjectThreadAsync(
            session,
            (await runtime.SessionStore.LoadSessionAsync(session))!.FirstThreadId!,
            ThreadProjectionPurpose.ThreadHistory);
        return Assert.IsType<Thread>(thread).Messages;
    }

    private static string Describe(ChatMessage message) =>
        message.Role == ChatRole.Assistant && !string.IsNullOrEmpty(message.Text)
            ? $"assistant:{message.Text}"
            : message.Role.Value;

    private sealed class HookRecorder : IAgentMiddleware
    {
        private readonly ConcurrentQueue<string> _calls = new();
        public IReadOnlyList<string> Calls => _calls.ToArray();
        public Func<BeforeInputContext, CancellationToken, Task>? OnBeforeInput { get; init; }
        public Func<AfterMessageTurnContext, CancellationToken, Task>? OnAfterMessageTurn { get; init; }

        public async Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
        {
            _calls.Enqueue($"BeforeInput:{context.Input.GetType().Name}");
            if (OnBeforeInput is not null)
                await OnBeforeInput(context, cancellationToken);
        }

        public Task AfterInputAsync(AfterInputContext context, CancellationToken cancellationToken)
        {
            _calls.Enqueue($"AfterInput:{context.Input.GetType().Name}");
            return Task.CompletedTask;
        }

        public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            _calls.Enqueue("BeforeMessageTurn");
            return Task.CompletedTask;
        }

        public async Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            _calls.Enqueue("AfterMessageTurn");
            if (OnAfterMessageTurn is not null)
                await OnAfterMessageTurn(context, cancellationToken);
        }

        public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
        {
            _calls.Enqueue("BeforeIteration");
            return Task.CompletedTask;
        }
    }

    /// <summary>Holds the first call until released; answers "ok".</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) != 1)
                return;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("gated", null, "test-model") : null;

        public void Dispose() { }
    }
}
