using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.SubAgents;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>The channel a run answers, as hooks and tools see it through <c>context.Channel</c>.</summary>
public sealed class ChannelContextTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly ChannelKey Slack = new("slack", "T1/C1/1712.55");

    private static readonly ChannelParticipant Ada = new(
        "U1", "Ada", new Dictionary<string, string> { ["verified"] = "true" });

    private static readonly ChannelParticipant Bob = new("U2", "Bob");

    private static readonly string[] RunScopedHooks =
    [
        "BeforeInput", "BeforeMessageTurn", "BeforeIteration", "BeforeFunction", "Tool", "AfterFunction",
        "AfterMessageTurn", "AfterInput"
    ];

    [Fact]
    public async Task WithoutAChannel_EveryContextHasNone()
    {
        var client = ProbeThenAnswer();
        var recorder = new ChannelRecorder();
        await using var runtime = await BuildAsync(client, recorder);
        var session = (await runtime.CreateSessionAsync()).SessionId;

        await runtime.RunAsync("hi", sessionId: session).WaitAsync(Wait);

        Assert.Equal(RunScopedHooks.Order(), recorder.Seen.Select(seen => seen.Hook).Distinct().Order());
        Assert.All(recorder.Seen, seen => Assert.Null(seen.Channel));
    }

    [Fact]
    public async Task InAChannelRun_EveryRunScopedHookAndToolSeesTheChannelItsSenderAndCapabilities()
    {
        var client = ProbeThenAnswer();
        var recorder = new ChannelRecorder();
        await using var runtime = await BuildAsync(client, recorder);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var calls = new CallControl();
        using var added = channel.AddCapability(calls);

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        Assert.Equal(RunScopedHooks.Order(), recorder.Seen.Select(seen => seen.Hook).Distinct().Order());
        Assert.All(recorder.Seen, seen =>
        {
            var view = Assert.IsType<ChannelView>(seen.Channel);
            Assert.Equal(Slack, view.Key);
            Assert.Equal(channel.Scope, view.Scope);
            Assert.Equal(Ada, view.Sender);
            Assert.Equal("true", view.Sender!.Claims!["verified"]);
            Assert.Same(calls, view.Calls);
        });
    }

    [Fact]
    public async Task SayOnTheChannelInsideARun_IsStagedInTheExecution()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Announce", "call-1");
        client.EnqueueTextResponse("Your order shipped.");
        var tool = HPDAIFunctionFactory.Create(
            async (_, context, cancellationToken) =>
            {
                await context.Channel!.SayAsync("One moment.", cancellationToken);
                return "shipped";
            },
            new HPDAIFunctionFactoryOptions { Name = "Announce", Description = "Looks up the order." });
        await using var runtime = await BuildAsync(client, configure: config => config.WithNativeFunction(tool));
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "Where?" }));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        var main = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        Assert.Equal(
            ["One moment.", "Your order shipped."],
            main!.Messages.Where(message => message.Role == ChatRole.Assistant && !string.IsNullOrEmpty(message.Text))
                .Select(message => message.Text));
    }

    [Fact]
    public async Task TheErrorHook_SeesTheChannel()
    {
        // Nothing is queued, so the model call fails.
        var recorder = new ChannelRecorder();
        await using var runtime = await BuildAsync(new FakeChatClient(), recorder);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));
        try
        {
            await Task.WhenAll(channel.Runs).WaitAsync(Wait);
        }
        catch (Exception) when (recorder.Seen.Any(seen => seen.Hook == "Error"))
        {
            // The run fails; only its error hook matters here.
        }

        var error = Assert.Single(recorder.Seen, seen => seen.Hook == "Error");
        Assert.Equal(Slack, error.Channel?.Key);
        Assert.Equal(Ada, error.Channel?.Sender);
    }

    [Fact]
    public async Task ASubAgentRunDuringAChannelTurn_SeesTheSameChannel()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("SubAgents", "call-subagent", new Dictionary<string, object?>
        {
            ["arguments"] = new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["action"] = "support_escalation",
                    ["input"] = "help with this order"
                }
            }
        });
        client.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "child handled it" }
        });
        client.EnqueueTextResponse("parent saw the report");
        var recorder = new ChannelRecorder();
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .WithMiddleware(recorder)
            .AddAgent("parent", new AgentConfig
            {
                Name = "Support Parent",
                MaxAgenticIterations = 5,
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }.WithToolHarness<CatalogTestHarness>(), isDefault: true)
            .BuildAsync();
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var calls = new CallControl();
        using var added = channel.AddCapability(calls);

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "Escalate." }));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        var child = recorder.Seen.Where(seen => seen.Agent == "Support Escalation" && seen.Hook == "BeforeMessageTurn")
            .ToList();
        Assert.NotEmpty(child);
        Assert.All(child, seen =>
        {
            Assert.Equal(Slack, seen.Channel?.Key);
            Assert.Equal(Ada, seen.Channel?.Sender);
            Assert.Same(calls, seen.Channel?.Calls);
        });
    }

    [Fact]
    public async Task ACapability_IsVisibleUntilItsHandleIsDisposed_AndTheChannelsOwnContextHasNoSender()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var calls = new CallControl();

        var added = channel.AddCapability(calls);
        var twice = Assert.Throws<InvalidOperationException>(() => channel.AddCapability(new CallControl()));

        Assert.Same(calls, channel.Context.GetCapability<CallControl>());
        Assert.Contains("Dispose the handle", twice.Message);
        Assert.Equal(Slack, channel.Context.Key);
        Assert.Equal(channel.Scope, channel.Context.Scope);
        Assert.Null(channel.Context.Sender);
        added.Dispose();
        Assert.Null(channel.Context.GetCapability<CallControl>());
        // A handle removes only the capability it added.
        var again = new CallControl();
        using var readded = channel.AddCapability(again);
        added.Dispose();
        Assert.Same(again, channel.Context.GetCapability<CallControl>());
    }

    [Fact]
    public async Task AFollowUpTurnOfAChannelMessage_CarriesTheChannelLabelsAndItsSender()
    {
        var client = new GatedChatClient();
        var recorder = new ChannelRecorder();
        await using var runtime = await BuildAsync(client, recorder);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var main = new ThreadKey(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!);

        // A turn no channel started runs on the channel's thread, and the channel's message joins it.
        var first = runtime.RunAsync(new UserMessagesInputEvent
        {
            SessionId = main.SessionId,
            ThreadId = main.ThreadId,
            Messages = [new ChatMessage(ChatRole.User, "first")]
        });
        var started = Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(Wait));
        await client.WaitForCallAsync(1);
        Assert.IsType<AgentAdmission.Joined>(await channel.SendAsync(new ChannelInput { Sender = Bob, Text = "one" }));

        // Cancelled inside its first model call, the turn never reads the message, so a follow-up turn answers it.
        Assert.True((await ThreadExecutionControllerRegistry.For(runtime.SessionStore)
            .CancelAsync(main, started.ThreadExecutionId, "test")).Accepted);
        await Task.WhenAny(first.Completion).WaitAsync(Wait);
        client.ReleaseAll();
        await client.WaitForCallAsync(2);
        await WaitUntilAsync(async () => (await StartsAsync(runtime, main)).Count == 2 &&
            recorder.Seen.Count(seen => seen.Hook == "AfterInput") == 2);

        var starts = await StartsAsync(runtime, main);
        Assert.Null(starts[0].Labels);
        Assert.Equal("slack", starts[1].Labels?[ChannelLabels.Kind]);
        Assert.Equal(Slack.ToString(), starts[1].Labels?[ChannelLabels.Key]);
        var followUp = recorder.Seen.Where(seen => seen.Hook == "BeforeMessageTurn").ToList();
        Assert.Equal(2, followUp.Count);
        Assert.Null(followUp[0].Channel);
        Assert.Equal(Slack, followUp[1].Channel?.Key);
        Assert.Equal(Bob, followUp[1].Channel?.Sender);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static FakeChatClient ProbeThenAnswer()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Probe", "call-1");
        client.EnqueueTextResponse("done");
        return client;
    }

    private static async Task<AgentRuntime> BuildAsync(
        IChatClient client,
        ChannelRecorder? recorder = null,
        Func<AgentConfig, AgentConfig>? configure = null)
    {
        var config = new AgentConfig
        {
            Name = "first",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        };
        if (recorder is not null)
        {
            config = config.WithNativeFunction(HPDAIFunctionFactory.Create(
                (_, context, _) =>
                {
                    recorder.Record("Tool", context.AgentName, context.Channel);
                    return Task.FromResult<object?>("probed");
                },
                new HPDAIFunctionFactoryOptions { Name = "Probe", Description = "Probes the channel." }));
        }
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition);
        if (recorder is not null)
            builder.WithMiddleware(recorder);
        return await builder.AddAgent("first", configure?.Invoke(config) ?? config, isDefault: true).BuildAsync();
    }

    private static async Task<IReadOnlyList<ThreadExecutionStartedEvent>> StartsAsync(AgentRuntime runtime, ThreadKey thread) =>
        (await runtime.SessionStore.CollectThreadEventsAsync(thread) ?? []).OfType<ThreadExecutionStartedEvent>().ToList();

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!await condition())
            await Task.Delay(10, timeout.Token);
    }

    /// <summary>A capability a channel adapter could add, such as voice call control.</summary>
    private sealed class CallControl;

    /// <summary>What one hook saw of the channel, read while the hook ran.</summary>
    private sealed record ChannelView(
        ChannelKey Key, ChannelScope Scope, ChannelParticipant? Sender, CallControl? Calls);

    private sealed class ChannelRecorder : IAgentMiddleware
    {
        private readonly ConcurrentQueue<(string Hook, string Agent, ChannelView? Channel)> _seen = new();

        public IReadOnlyList<(string Hook, string Agent, ChannelView? Channel)> Seen => _seen.ToArray();

        public void Record(string hook, string agent, IChannelContext? channel) =>
            _seen.Enqueue((hook, agent, channel is null
                ? null
                : new ChannelView(channel.Key, channel.Scope, channel.Sender, channel.GetCapability<CallControl>())));

        public Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
        {
            if (context.Input is UserMessagesInputEvent)
                Record("BeforeInput", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }

        public Task AfterInputAsync(AfterInputContext context, CancellationToken cancellationToken)
        {
            if (context.Input is UserMessagesInputEvent)
                Record("AfterInput", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }

        public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            Record("BeforeMessageTurn", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }

        public Task AfterMessageTurnAsync(AfterMessageTurnContext context, CancellationToken cancellationToken)
        {
            Record("AfterMessageTurn", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }

        public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
        {
            Record("BeforeIteration", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }

        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            Record("BeforeFunction", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }

        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            Record("AfterFunction", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }

        public Task OnErrorAsync(ErrorContext context, CancellationToken cancellationToken)
        {
            Record("Error", context.AgentName, context.Channel);
            return Task.CompletedTask;
        }
    }

    /// <summary>Records each model call and holds it until released or cancelled.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public void ReleaseAll() => _release.TrySetResult();

        public async Task WaitForCallAsync(int count)
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (Volatile.Read(ref _calls) < count)
                await Task.Delay(10, timeout.Token);
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await _release.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await _release.Task.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("gated", null, "test-model") : null;

        public void Dispose() { }
    }
}
