using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>Opening a channel, choosing who answers each input, and sending it as a turn.</summary>
public sealed class AgentChannelTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly ChannelKey Slack = new("slack", "T1/C1/1712.55");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");

    // ── Opening ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task FirstOpen_CreatesASessionAndStoresTheKey_AndAReopenKeepsIt()
    {
        await using var runtime = await BuildAsync(new ChannelClient());

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        var scope = Assert.IsType<ChannelScope.Session>(channel.Scope);
        Assert.NotNull(await runtime.SessionStore.LoadSessionAsync(scope.SessionId));
        Assert.Equal(scope, await runtime.ChannelStore.GetAsync(Slack));
        Assert.Same(channel, Assert.Single(runtime.Channels.Open));
        Assert.True(runtime.Channels.TryGet(Slack, out var found));
        Assert.Same(channel, found);

        await channel.CloseAsync("done");
        var reopened = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        Assert.NotSame(channel, reopened);
        Assert.Equal(scope, reopened.Scope);
    }

    [Fact]
    public async Task Session_RunsOnTheFirstOpenOnly_AndItsSessionIsUsed()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var kept = (await runtime.CreateSessionAsync()).SessionId;
        var calls = 0;
        var options = new ChannelOptions
        {
            Session = _ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult<string?>(kept);
            }
        };

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, options);
        await channel.CloseAsync("done");
        var reopened = await runtime.Channels.GetOrOpenAsync(Slack, options);

        Assert.Equal(new ChannelScope.Session(kept), channel.Scope);
        Assert.Equal(new ChannelScope.Session(kept), reopened.Scope);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Session_ReturningAMissingSession_IsRefused()
    {
        await using var runtime = await BuildAsync(new ChannelClient());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
            {
                Session = _ => ValueTask.FromResult<string?>("missing")
            }));

        Assert.Contains("'missing'", error.Message);
        Assert.Contains("does not exist", error.Message);
        Assert.Null(await runtime.ChannelStore.GetAsync(Slack));
    }

    [Fact]
    public async Task ConcurrentFirstOpens_CreateOneSessionAndOneChannel()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var calls = 0;
        var options = new ChannelOptions
        {
            Session = async _ =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(50);
                return null;
            }
        };

        var channels = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => runtime.Channels.GetOrOpenAsync(Slack, options).AsTask())));

        Assert.All(channels, channel => Assert.Same(channels[0], channel));
        Assert.Equal(1, calls);
        Assert.Single(await runtime.SessionStore.ListSessionIdsAsync());
    }

    [Fact]
    public async Task AnAlias_OpensTheSameChannel()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var renamed = new ChannelKey("slack", "T1/C1/renamed");
        await runtime.ChannelStore.AddAliasAsync(renamed, Slack);

        var throughAlias = await runtime.Channels.GetOrOpenAsync(renamed, new ChannelOptions());

        Assert.Same(channel, throughAlias);
        Assert.True(runtime.Channels.TryGet(renamed, out var found));
        Assert.Same(channel, found);
        Assert.Single(runtime.Channels.Open);
    }

    [Fact]
    public async Task NotPersisted_CloseRemovesTheKey_AndTheNextOpenStartsANewSession()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var options = new ChannelOptions { Persist = false };
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, options);

        await channel.CloseAsync("call ended");

        Assert.Null(await runtime.ChannelStore.GetAsync(Slack));
        var next = await runtime.Channels.GetOrOpenAsync(Slack, options);
        Assert.NotEqual(channel.Scope.SessionId, next.Scope.SessionId);
    }

    [Fact]
    public async Task ASessionAnotherKeyHolds_IsRefused()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var first = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var other = new ChannelKey("call", "lk:support:user-9");

        var error = await Assert.ThrowsAsync<ChannelScopeInUseException>(async () =>
            await runtime.Channels.GetOrOpenAsync(other, new ChannelOptions
            {
                Session = _ => ValueTask.FromResult<string?>(first.Scope.SessionId)
            }));

        Assert.Equal(Slack, error.Holder);
        Assert.False(runtime.Channels.TryGet(other, out _));
    }

    [Fact]
    public async Task Close_RefusesSends_LeavesOpen_AndCompletes_AndClosingTwiceIsHarmless()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        await channel.CloseAsync("done");
        await channel.CloseAsync("again");
        await channel.DisposeAsync();

        Assert.True(channel.Completion.IsCompletedSuccessfully);
        Assert.Empty(runtime.Channels.Open);
        Assert.False(runtime.Channels.TryGet(Slack, out _));
        var error = await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));
        Assert.Contains("GetOrOpenAsync", error.Message);
    }

    [Fact]
    public async Task Close_LeavesARunningTurnRunning()
    {
        var client = new ChannelClient { Held = true };
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hold" }));
        var turn = Assert.Single(channel.Runs);
        await client.WaitForCallsAsync(1);

        await channel.CloseAsync("done");
        client.Release();

        Assert.IsType<AgentInputResult.Completed>(await turn.WaitAsync(Wait));
    }

    [Fact]
    public async Task DisposingTheRuntime_ClosesItsChannels()
    {
        var runtime = await BuildAsync(new ChannelClient());
        var slack = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var call = await runtime.Channels.GetOrOpenAsync(new ChannelKey("call", "lk:1"), new ChannelOptions());

        await runtime.DisposeAsync();

        await Task.WhenAll(slack.Completion, call.Completion).WaitAsync(Wait);
        Assert.Empty(runtime.Channels.Open);
    }

    // ── Thread scope ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Attach_SendsToTheAttachedThread()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var thread = await AppThreadAsync(runtime);

        var channel = await runtime.Channels.AttachAsync(Slack, thread, new ChannelOptions());
        await SendAndFinishAsync(channel, "hi");

        Assert.Equal(new ChannelScope.Thread(thread), channel.Scope);
        Assert.Equal(new ChannelScope.Thread(thread), await runtime.ChannelStore.GetAsync(Slack));
        Assert.Equal(["first"], await TurnAgentsAsync(runtime, thread));
        Assert.Empty(await TurnAgentsAsync(runtime, new ThreadKey(thread.SessionId, (await runtime.SessionStore.LoadSessionAsync(thread.SessionId))!.FirstThreadId!)));
    }

    [Fact]
    public async Task Attach_AnAgentBindingChoosesOnlyTheAgent()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var thread = await AppThreadAsync(runtime);

        var channel = await runtime.Channels.AttachAsync(Slack, thread, new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("other", ThreadId: "ignored")
        });
        await SendAndFinishAsync(channel, "hi");

        Assert.Equal(["other"], await TurnAgentsAsync(runtime, thread));
        Assert.Null(await runtime.SessionStore.GetThreadAsync(new ThreadKey(thread.SessionId, "ignored")));
    }

    [Fact]
    public async Task Attach_RefusesAPackageBinding()
    {
        var handler = new TestBindingHandler();
        await using var runtime = await BuildAsync(new ChannelClient(), handler);
        var thread = await AppThreadAsync(runtime);
        var channel = await runtime.Channels.AttachAsync(Slack, thread, new ChannelOptions
        {
            Binding = new TestBinding("flow")
        });

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));

        Assert.Contains("package bindings such as workflows are not supported for a channel attached to a thread", error.Message);
        Assert.Empty(handler.Sent);
    }

    [Fact]
    public async Task Attach_RefusesAMissingThreadAndAKeyStoredElsewhere()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var thread = await AppThreadAsync(runtime);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.Channels.AttachAsync(Slack, new ThreadKey(thread.SessionId, "nope"), new ChannelOptions()));
        Assert.Contains("does not exist", missing.Message);

        var opened = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await opened.CloseAsync("done");
        var elsewhere = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.Channels.AttachAsync(Slack, thread, new ChannelOptions()));
        Assert.Contains("already belongs to", elsewhere.Message);
    }

    // ── Who answers ──────────────────────────────────────────────────────────

    [Fact]
    public async Task DefaultBinding_RunsTheDefaultAgentOnMain()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        var admission = await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" });
        await FinishAsync(channel);

        Assert.IsType<AgentAdmission.Started>(admission);
        Assert.Equal(["first"], await TurnAgentsAsync(runtime, (await MainAsync(runtime, channel))));
    }

    [Fact]
    public async Task NoBindingAndNoDefaultAgent_SaysWhatToSet()
    {
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync();
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await channel.ResolveAsync(null));

        Assert.Contains("ChannelOptions.Binding", error.Message);
        Assert.Contains("ChannelOptions.Route", error.Message);
        Assert.Contains("default agent", error.Message);
    }

    [Fact]
    public async Task ARouteThatReturnsNull_SaysToReturnNone()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Route = _ => ValueTask.FromResult<ChannelBinding>(null!)
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));

        Assert.Contains("ChannelOptions.Route", error.Message);
        Assert.Contains("ChannelBinding.None", error.Message);
    }

    [Fact]
    public async Task Route_RunsOnEverySend_AndCanHandTheThreadToAnotherAgent()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var routed = new List<ChannelRouteContext>();
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Route = context =>
            {
                routed.Add(context);
                return ValueTask.FromResult<ChannelBinding>(
                    new ChannelBinding.Agent(routed.Count == 1 ? "first" : "other"));
            }
        });

        await SendAndFinishAsync(channel, "one");
        await SendAndFinishAsync(channel, "two");

        Assert.Equal(2, routed.Count);
        Assert.All(routed, context => Assert.Equal(Slack, context.Key));
        Assert.Equal(["one", "two"], routed.Select(context => context.Input!.Text));
        Assert.Equal(["first", "other"], await TurnAgentsAsync(runtime, (await MainAsync(runtime, channel))));
    }

    [Fact]
    public async Task ChangingTheBinding_ChangesWhoAnswersAnExistingConversation()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var first = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("first")
        });
        await SendAndFinishAsync(first, "one");
        await first.CloseAsync("redeploy");

        var second = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("other")
        });
        await SendAndFinishAsync(second, "two");

        Assert.Equal(first.Scope, second.Scope);
        Assert.Equal(["first", "other"], await TurnAgentsAsync(runtime, (await MainAsync(runtime, second))));
    }

    [Fact]
    public async Task AgentBinding_OnAThreadThatDoesNotExistYet_CreatesItInTheSession()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("other", ThreadId: "side")
        });

        await SendAndFinishAsync(channel, "hi");

        var side = new ThreadKey(channel.Scope.SessionId, "side");
        Assert.Equal(["other"], await TurnAgentsAsync(runtime, side));
        Assert.Empty(await TurnAgentsAsync(runtime, (await MainAsync(runtime, channel))));
    }

    [Fact]
    public async Task None_RunsNothing()
    {
        var client = new ChannelClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Binding = new ChannelBinding.None()
        });

        var admission = await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "menu", ClientInputId = "in-1" });

        Assert.IsType<AgentAdmission.NoExecution>(admission);
        Assert.Empty(channel.Runs);
        var main = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        Assert.Empty(main!.Messages);
        Assert.Equal(0, client.Calls);
        Assert.Equal((await MainAsync(runtime, channel)), (await channel.ResolveAsync(null)).Thread);
    }

    [Fact]
    public async Task ResolveWithoutAnInput_RoutesWithNoInput()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        ChannelRouteContext? seen = null;
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Route = context =>
            {
                seen = context;
                return ValueTask.FromResult<ChannelBinding>(new ChannelBinding.Agent("other", "side"));
            }
        });

        var resolution = await channel.ResolveAsync(null);

        Assert.NotNull(seen);
        Assert.Null(seen!.Input);
        Assert.Equal(channel.Scope, seen.Scope);
        Assert.Equal(new ChannelBinding.Agent("other", "side"), resolution.Binding);
        Assert.Equal(new ThreadKey(channel.Scope.SessionId, "side"), resolution.Thread);
        // Resolving sends nothing, so the thread is not created.
        Assert.Null(await runtime.SessionStore.GetThreadAsync(resolution.Thread));
    }

    [Fact]
    public async Task WhenBusy_InputOverOptionsOverTheAgentDefault()
    {
        // The default agent rejects input while its thread is busy.
        var client = new ChannelClient { Held = true };
        await using var runtime = await BuildAsync(client, firstWhenBusy: AgentBusyBehavior.Reject);
        var queuing = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions { WhenBusy = AgentBusyBehavior.Queue });
        var plain = await runtime.Channels.GetOrOpenAsync(new ChannelKey("call", "lk:1"), new ChannelOptions());
        Assert.IsType<AgentAdmission.Started>(await queuing.SendAsync(new ChannelInput { Sender = Ada, Text = "hold" }));
        Assert.IsType<AgentAdmission.Started>(await plain.SendAsync(new ChannelInput { Sender = Ada, Text = "hold" }));
        await client.WaitForCallsAsync(2);

        var agentDefault = await plain.SendAsync(new ChannelInput { Sender = Ada, Text = "a" });
        var fromOptions = await queuing.SendAsync(new ChannelInput { Sender = Ada, Text = "b" });
        var fromInput = await queuing.SendAsync(new ChannelInput
        {
            Sender = Ada,
            Text = "c",
            WhenBusy = AgentBusyBehavior.Reject
        });

        Assert.IsType<AgentAdmission.Rejected>(agentDefault);
        Assert.IsType<AgentAdmission.Queued>(fromOptions);
        Assert.IsType<AgentAdmission.Rejected>(fromInput);
        client.Release();
        await FinishAsync(queuing);
        await FinishAsync(plain);
    }

    // ── The run and its message ──────────────────────────────────────────────

    [Fact]
    public async Task EveryTurn_CarriesTheChannelLabels()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());

        await SendAndFinishAsync(channel, "hi");

        var started = Assert.Single(await StartsAsync(runtime, (await MainAsync(runtime, channel))));
        Assert.NotNull(started.Labels);
        Assert.Equal("slack", started.Labels![ChannelLabels.Kind]);
        Assert.Equal("slack:T1/C1/1712.55", started.Labels[ChannelLabels.Key]);
    }

    [Fact]
    public async Task SayAsync_WritesAGreetingToTheBindingsThread_ByItsAgent_WithTheChannelLabels()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("other", "support")
        });

        await channel.Context.SayAsync("Hello, how can I help?");

        var thread = new ThreadKey(channel.Scope.SessionId, "support");
        var started = Assert.Single(await StartsAsync(runtime, thread));
        Assert.Equal("other", started.AgentId);
        Assert.Equal("slack:T1/C1/1712.55", started.Labels![ChannelLabels.Key]);
        var history = await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        var said = Assert.Single(history!.Messages);
        Assert.Equal(ChatRole.Assistant, said.Role);
        Assert.Equal("Hello, how can I help?", said.Text);
    }

    [Fact]
    public async Task ReplaceMessageAsync_ReplacesAnAssistantMessageOfTheConversation_WithTheChannelLabels()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await channel.SayAsync("The full reply the caller only half heard.");
        var history = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        var messageId = Assert.Single(history!.Messages).MessageId!;

        await channel.ReplaceMessageAsync(messageId, "The full reply", "heard");

        history = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        var replaced = Assert.Single(history!.Messages);
        Assert.Equal(messageId, replaced.MessageId);
        Assert.Equal(ChatRole.Assistant, replaced.Role);
        Assert.Equal("The full reply", replaced.Text);
        var events = await runtime.SessionStore.CollectThreadEventsAsync((await MainAsync(runtime, channel))) ?? [];
        var replacement = Assert.Single(events.OfType<ThreadMessageReplacedEvent>());
        Assert.Equal("heard", replacement.Reason);
        Assert.Equal("slack:T1/C1/1712.55", replacement.Labels![ChannelLabels.Key]);
        await Assert.ThrowsAsync<ThreadMessageNotFoundException>(async () =>
            await channel.ReplaceMessageAsync("missing", "x", "heard"));
    }

    [Fact]
    public async Task TheUserMessage_KeepsItsSender_AndARepeatedInputIsADuplicate()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var input = new ChannelInput
        {
            Sender = Ada,
            Text = "hi",
            ClientInputId = "slack:C1:1712.55",
            MessageId = "msg-caption-1"
        };

        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(input));
        await FinishAsync(channel);
        var duplicate = Assert.IsType<AgentAdmission.Duplicate>(await channel.SendAsync(input));

        Assert.Equal("slack:C1:1712.55", duplicate.ClientInputId);
        var main = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        var user = Assert.Single(main!.Messages, message => message.Role == ChatRole.User);
        Assert.Equal("hi", user.Text);
        Assert.Equal("Ada", user.AuthorName);
        Assert.Equal("U1", user.GetAuthorId());
        Assert.Equal("msg-caption-1", user.MessageId);
        var turnInput = Assert.Single(Assert.Single(await StartsAsync(runtime, (await MainAsync(runtime, channel)))).Inputs);
        Assert.Equal(new AgentTurnInput("slack:C1:1712.55", "U1", "Ada"), turnInput);
    }

    [Fact]
    public async Task AConversation_LeavesNoChannelStateInTheSession()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Route = context => ValueTask.FromResult<ChannelBinding>(
                new ChannelBinding.Agent(context.Input?.Text == "two" ? "other" : "first"))
        });
        await SendAndFinishAsync(channel, "one");
        await SendAndFinishAsync(channel, "two");
        await channel.CloseAsync("done");

        var session = await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId);
        Assert.Empty(session!.Metadata);
        await foreach (var descriptor in runtime.SessionStore.ListThreadsAsync(channel.Scope.SessionId, new ThreadListRequest()))
        {
            var thread = await runtime.SessionStore.ProjectThreadAsync(
                descriptor.Key.SessionId, descriptor.Key.ThreadId, ThreadProjectionPurpose.ThreadHistory);
            Assert.Empty(thread!.Metadata);
        }
    }

    // ── Package bindings ─────────────────────────────────────────────────────

    [Fact]
    public async Task APackageBinding_IsRunByItsRegisteredHandler()
    {
        var handler = new TestBindingHandler();
        await using var runtime = await BuildAsync(new ChannelClient(), handler);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions
        {
            Binding = new TestBinding("flow"),
            WhenBusy = AgentBusyBehavior.Queue
        });
        var input = new ChannelInput { Sender = Ada, Text = "hi", WhenBusy = AgentBusyBehavior.Interrupt };

        var admission = await channel.SendAsync(input);
        var resolution = await channel.ResolveAsync(null);

        Assert.Same(handler.Admission, admission);
        var (binding, context) = Assert.Single(handler.Sent);
        Assert.Equal(new TestBinding("flow"), binding);
        Assert.Equal(channel.Scope.SessionId, context.SessionId);
        Assert.Same(input, context.Input);
        Assert.Equal(AgentBusyBehavior.Interrupt, context.WhenBusy);
        Assert.Equal(AgentBusyBehavior.Interrupt, context.RunOptions.WhenBusy);
        Assert.Equal("slack", context.RunOptions.Labels![ChannelLabels.Kind]);
        Assert.Equal("slack:T1/C1/1712.55", context.RunOptions.Labels[ChannelLabels.Key]);
        Assert.Equal(new ThreadKey(channel.Scope.SessionId, "flow-thread"), resolution.Thread);
    }

    [Fact]
    public async Task APackageBindingWithNoHandler_SaysToRegisterOne()
    {
        await using var runtime = await BuildAsync(new ChannelClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions { Binding = new TestBinding("flow") });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));

        Assert.Contains(nameof(TestBinding), error.Message);
        Assert.Contains("AddChannelBinding", error.Message);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static async Task<AgentRuntime> BuildAsync(
        ChannelClient client,
        TestBindingHandler? handler = null,
        AgentBusyBehavior firstWhenBusy = AgentBusyBehavior.Join)
    {
        var first = Config("first");
        first = first with { WhenBusy = firstWhenBusy };
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", first, isDefault: true)
            .AddAgent("other", Config("other"));
        if (handler is not null)
            builder.GetOrAddFeature(() => new BindingFeature(handler));
        return await builder.BuildAsync();
    }

    private static AgentConfig Config(string name) => new()
    {
        Name = name,
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };

    private static async Task<ThreadKey> AppThreadAsync(AgentRuntime runtime)
    {
        var session = (await runtime.CreateSessionAsync()).SessionId;
        return new ThreadKey(session, (await runtime.CreateThreadAsync(session, "app")).ThreadId);
    }

    private static async Task<ThreadKey> MainAsync(AgentRuntime runtime, AgentChannel channel) =>
        new(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!);

    private static async Task SendAndFinishAsync(AgentChannel channel, string text)
    {
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = text }));
        await FinishAsync(channel);
    }

    /// <summary>Waits for every run the channel started to end, and fails on a run that failed.</summary>
    private static Task FinishAsync(AgentChannel channel) => Task.WhenAll(channel.Runs).WaitAsync(Wait);

    private static async Task<IReadOnlyList<ThreadExecutionStartedEvent>> StartsAsync(AgentRuntime runtime, ThreadKey thread) =>
        (await runtime.SessionStore.CollectThreadEventsAsync(thread) ?? []).OfType<ThreadExecutionStartedEvent>().ToList();

    private static async Task<IReadOnlyList<string>> TurnAgentsAsync(AgentRuntime runtime, ThreadKey thread) =>
        (await StartsAsync(runtime, thread)).Select(started => started.AgentId).ToList();

    private sealed record TestBinding(string Name) : ChannelBinding;

    private sealed class TestBindingHandler : IChannelBindingHandler
    {
        public AgentAdmission Admission { get; } = new AgentAdmission.Queued("flow-run");

        public List<(ChannelBinding Binding, ChannelSendContext Context)> Sent { get; } = [];

        public bool CanHandle(ChannelBinding binding) => binding is TestBinding;

        public string GetThreadId(ChannelBinding binding) => "flow-thread";

        public ValueTask<AgentAdmission> SendAsync(
            ChannelBinding binding,
            ChannelSendContext context,
            CancellationToken cancellationToken)
        {
            Sent.Add((binding, context));
            return ValueTask.FromResult(Admission);
        }
    }

    private sealed class BindingFeature(IChannelBindingHandler handler) : IAgentRuntimeFeature
    {
        public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
        {
            context.AddChannelBinding(handler);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Answers "ok"; while <see cref="Held"/>, every call waits for <see cref="Release"/>.</summary>
    private sealed class ChannelClient : IChatClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public bool Held { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _release.TrySetResult();

        public async Task WaitForCallsAsync(int count)
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (Calls < count)
                await Task.Delay(10, timeout.Token);
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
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
            Interlocked.Increment(ref _calls);
            if (Held)
                await _release.Task.WaitAsync(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("channel", null, "test-model") : null;

        public void Dispose() { }
    }
}
