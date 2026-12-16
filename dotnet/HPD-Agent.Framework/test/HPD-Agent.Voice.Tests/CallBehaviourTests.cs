using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Permissions;
using HPD.Agent.Voice.Pipeline;
using HPD.Audio.Calls;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>Tracker item 8: the call-started context, the greeting and approvals on a call.</summary>
public sealed class CallBehaviourTests
{
    private const string Caller = "+15552220000";
    private const string Greeting = "Hi, this is Acme support.";

    // ── Greeting ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Greeting_IsHeardOnTheFirstCall_AndOnALaterCall_ButNotAfterAQuickRedial()
    {
        var pipeline = new FakePipeline();
        var hooks = new RecordingCallMiddleware("after-greeting");
        var clock = new ManualTimeProvider();
        await using var runtime = await BuildAsync(
            pipeline: pipeline, agentVoice: voice => voice with { Greeting = Greeting }, middleware: hooks);
        runtime.GetFeature<VoiceFeature>().TimeProvider = clock;

        // First call: greeted.
        await CallAsync(runtime, hooks, 1);
        Assert.Equal(1, await GreetingsAsync(runtime));

        // A redial 30 s after the hang-up: not greeted again.
        clock.Advance(TimeSpan.FromSeconds(30));
        await CallAsync(runtime, hooks, 2);
        Assert.Equal(1, await GreetingsAsync(runtime));

        // A later call, past the 2-minute window: greeted.
        clock.Advance(TimeSpan.FromMinutes(3));
        await CallAsync(runtime, hooks, 3);
        Assert.Equal(2, await GreetingsAsync(runtime));

        var started = hooks.Started.ToArray();
        Assert.True(started[0].IsFirstCall);
        Assert.Null(started[0].SinceLastCall);
        Assert.False(started[1].IsFirstCall);
        Assert.Equal(TimeSpan.FromSeconds(30), started[1].SinceLastCall);
        Assert.Equal(TimeSpan.FromMinutes(3), started[2].SinceLastCall);
        Assert.All(started, context =>
        {
            Assert.Equal(AgentId, context.AgentId);
            Assert.Equal(Greeting, context.Voice.Greeting);
            Assert.StartsWith("call-", context.CallId, StringComparison.Ordinal);
        });
        Assert.Equal(started.Select(static context => context.CallId), hooks.Ended.Select(static context => context.CallId));
        Assert.All(hooks.Ended, context => Assert.Equal(AgentId, context.AgentId));
    }

    [Fact]
    public async Task Greeting_WithAZeroRedialWindow_GreetsEveryCall_AndNoGreetingSaysNothing()
    {
        Assert.True(GreetingMiddleware.ShouldGreet(new VoiceConfig { Greeting = Greeting, GreetingRedialWindow = TimeSpan.Zero }, TimeSpan.Zero));
        Assert.False(GreetingMiddleware.ShouldGreet(new VoiceConfig { Greeting = Greeting }, TimeSpan.FromSeconds(119)));
        Assert.True(GreetingMiddleware.ShouldGreet(new VoiceConfig { Greeting = Greeting }, TimeSpan.FromMinutes(2)));
        Assert.True(GreetingMiddleware.ShouldGreet(new VoiceConfig { Greeting = Greeting }, null));
        Assert.False(GreetingMiddleware.ShouldGreet(new VoiceConfig(), null));

        var pipeline = new FakePipeline();
        var hooks = new RecordingCallMiddleware("after");
        await using var runtime = await BuildAsync(pipeline: pipeline, middleware: hooks);
        await CallAsync(runtime, hooks, 1);
        Assert.Equal(0, await GreetingsAsync(runtime));
        Assert.Empty(pipeline.Outbound.Outputs.OfType<ChannelOutput.TextStarted>());
    }

    [Fact]
    public async Task AddVoice_AddsTheGreetingAndReadAloudMiddlewareOnce()
    {
        var builder = new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddVoice()
            .AddVoice();
        await using var runtime = await builder.BuildAsync();
        var shared = runtime.GetFeature<VoiceFeature>().Context.SharedMiddleware;
        Assert.Single(shared.OfType<GreetingMiddleware>());
        Assert.Single(shared.OfType<ReadAloudMiddleware>());

        await using var without = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddVoice()
            .RemoveMiddleware<GreetingMiddleware>()
            .BuildAsync();
        Assert.Empty(without.GetFeature<VoiceFeature>().Context.SharedMiddleware.OfType<GreetingMiddleware>());
    }

    // ── Approvals ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Approval_IsPrompted_AndAnsweredBySayingYes()
    {
        await using var call = await ApprovalCall.StartAsync();

        var prompt = await call.PromptAsync();
        // Approve and deny choices are numbered in the request's order: here approve first.
        Assert.Contains("Press 1 or say yes to ", prompt, StringComparison.Ordinal);
        Assert.Contains(" or say no to ", prompt, StringComparison.Ordinal);
        call.Pipeline.Say("yeah, go ahead");

        var response = await call.ResponseAsync();
        Assert.Equal(call.Choice(ChannelRequestChoiceKind.Approve), response.ChoiceId);
        Assert.Equal(Caller, response.Labels!["request.responder"]);
        await WaitUntilAsync(() => call.Erased == 1, "the approved tool runs");
        await call.TurnFinishedAsync();
        // "yeah, go ahead" answered the request: it was no turn of its own.
        Assert.Equal(2, call.Chat.Calls);
    }

    [Fact]
    public async Task Approval_IsAnsweredByAKeypress()
    {
        await using var call = await ApprovalCall.StartAsync();

        await call.PromptAsync();
        call.Call.Press(DtmfDigit.Two);

        var response = await call.ResponseAsync();
        Assert.Equal(call.Choice(ChannelRequestChoiceKind.Deny), response.ChoiceId);
        await call.TurnFinishedAsync();
        Assert.Equal(0, call.Erased);
    }

    [Fact]
    public async Task Approval_IsDenied_AfterSilence()
    {
        await using var call = await ApprovalCall.StartAsync();

        await call.PromptAsync();
        // The time limit runs from the end of the prompt.
        await WaitUntilAsync(() =>
        {
            call.Clock.Advance(TimeSpan.FromSeconds(1));
            return call.Responses().Any();
        }, "silence denies the request");

        var response = await call.ResponseAsync();
        Assert.Equal(call.Choice(ChannelRequestChoiceKind.Deny), response.ChoiceId);
        Assert.Equal(Caller, response.Labels!["request.responder"]);
        Assert.True(call.Clock.GetUtcNow() - call.PromptedAt >= TimeSpan.FromSeconds(15));
        await call.TurnFinishedAsync();
        Assert.Equal(0, call.Erased);
    }

    [Fact]
    public async Task Approval_AnUnclearAnswerIsAskedAgain_AndASecondDenies()
    {
        await using var call = await ApprovalCall.StartAsync();

        await call.PromptAsync();
        call.Pipeline.Say("what is the weather like");
        await WaitUntilAsync(() => call.Outbound.Announcements.Count == 2, "the prompt is said again");
        Assert.StartsWith(CallApprovals.NotUnderstood, call.Outbound.Announcements.Last(), StringComparison.Ordinal);
        Assert.Empty(call.Responses());

        call.Pipeline.Say("hmm, maybe");
        var response = await call.ResponseAsync();
        Assert.Equal(call.Choice(ChannelRequestChoiceKind.Deny), response.ChoiceId);
        await call.TurnFinishedAsync();
        Assert.Equal(0, call.Erased);
    }

    [Fact]
    public async Task Approval_ADashboardAnswerBeatsTheCaller_AndStopsThePrompt()
    {
        await using var call = await ApprovalCall.StartAsync();
        await call.PromptAsync();

        var pending = Assert.Single(call.Channel.GetPendingRequests());
        var operatorId = new ChannelParticipant("operator-7");
        var approve = call.Choice(ChannelRequestChoiceKind.Approve);
        Assert.True((await call.Channel.RespondAsync(pending.RequestId, pending.Prompt!.CreateChoiceResponse(approve), operatorId)).Accepted);
        await WaitUntilAsync(() => call.Outbound.AnnouncementsStopped >= 1, "the prompt stops");
        await call.TurnFinishedAsync();

        var response = Assert.Single(call.Responses());
        Assert.Equal(approve, response.ChoiceId);
        Assert.Equal(operatorId.Id, response.Labels!["request.responder"]);
        Assert.Equal(1, call.Erased);
        // The caller's late "no" is no answer any more: it is an ordinary turn.
        call.Pipeline.Say("no");
        await WaitUntilAsync(() => call.Chat.Calls == 3, "the caller's words reach the agent as a turn");
        Assert.Single(call.Responses());
    }

    [Fact]
    public async Task ApprovalsOff_TellTheCallerItWaits_AndLeaveTheRequestToOthers()
    {
        await using var call = await ApprovalCall.StartAsync(VoiceApprovals.Off);

        await WaitUntilAsync(() => !call.Outbound.Announcements.IsEmpty, "the caller is told");
        Assert.Equal(CallApprovals.WaitingNotice, Assert.Single(call.Outbound.Announcements));
        call.Call.Press(DtmfDigit.One);
        await Task.Delay(100);
        Assert.Empty(call.Responses());
        Assert.Single(call.Channel.GetPendingRequests());
    }

    [Theory]
    [InlineData("yes", ChannelRequestChoiceKind.Approve)]
    [InlineData("Yeah, go ahead.", ChannelRequestChoiceKind.Approve)]
    [InlineData("okay sure", ChannelRequestChoiceKind.Approve)]
    [InlineData("No thanks", ChannelRequestChoiceKind.Deny)]
    [InlineData("don't do that", ChannelRequestChoiceKind.Deny)]
    [InlineData("please cancel it", ChannelRequestChoiceKind.Deny)]
    [InlineData("two", ChannelRequestChoiceKind.Deny)]
    [InlineData("1", ChannelRequestChoiceKind.Approve)]
    [InlineData("yes no", null)]
    [InlineData("I'm not sure what you mean", null)]
    [InlineData("I don't know", null)]
    [InlineData("not yet", null)]
    [InlineData("", null)]
    public void Match_UsesKeywordsAndNumbers_AndIsUnclearOtherwise(string said, ChannelRequestChoiceKind? expected)
    {
        ChannelRequestChoice[] offered =
        [
            new("allow", "Allow", ChannelRequestChoiceKind.Approve),
            new("deny", "Deny", ChannelRequestChoiceKind.Deny)
        ];
        Assert.Equal(expected, CallApprovals.Match(said, offered)?.Kind);
    }

    [Fact]
    public void Match_PicksAChoiceByItsLabel_AndPromptNamesEveryChoice()
    {
        ChannelRequestChoice[] offered =
        [
            new("once", "Allow once", ChannelRequestChoiceKind.Approve),
            new("always", "Always allow", ChannelRequestChoiceKind.Approve),
            new("deny", "Deny", ChannelRequestChoiceKind.Deny)
        ];
        Assert.Equal("always", CallApprovals.Match("always allow please", offered)?.Id);
        Assert.Equal("once", CallApprovals.Match("allow once", offered)?.Id);
        Assert.Equal("once", CallApprovals.Match("yes", offered)?.Id);
        var prompt = new ChannelRequestPrompt("Refund", null, offered, [], true) { CreateChoiceResponse = _ => throw new NotSupportedException() };
        Assert.Equal(
            "I need your permission to use Refund. Press 1 or say yes to allow once. Press 2 or say always allow. " +
            "Press 3 or say no to deny.",
            CallApprovals.PromptText(prompt, offered, offerKeys: true));
        Assert.Equal(
            "I need your permission to use Refund. Say yes to allow once. Say always allow. Say no to deny.",
            CallApprovals.PromptText(prompt, offered, offerKeys: false));
    }

    // ── Support ──────────────────────────────────────────────────────────────

    private static async Task CallAsync(AgentRuntime runtime, RecordingCallMiddleware hooks, int number)
    {
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        // The greeting middleware runs before the recording hook, and returns once the greeting is written.
        await WaitUntilAsync(() => hooks.Started.Count == number, "the call-started hooks run");
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    private static async Task<int> GreetingsAsync(AgentRuntime runtime)
    {
        var scope = await runtime.ChannelStore.GetAsync(new ChannelKey("call", Caller));
        Assert.NotNull(scope);
        var firstThreadId = (await runtime.SessionStore.LoadSessionAsync(scope.SessionId))!.FirstThreadId!;
        var thread = await runtime.SessionStore.ProjectThreadAsync(
            scope.SessionId, firstThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
        return thread?.Messages.Count(message => message.Role == ChatRole.Assistant && message.Text == Greeting) ?? 0;
    }

    /// <summary>A call whose agent asks permission to run a tool on its first turn.</summary>
    private sealed class ApprovalCall : IAsyncDisposable
    {
        private Task _answering = Task.CompletedTask;

        public required AgentRuntime Runtime { get; init; }

        public required FakePipeline Pipeline { get; init; }

        public required ToolCallingChatClient Chat { get; init; }

        public required ManualTimeProvider Clock { get; init; }

        public FakeCall Call { get; } = new(Caller);

        public AgentChannel Channel => OpenChannel(Runtime, Caller);

        public FakeOutboundSpeech Outbound => Pipeline.Outbound;

        public int Erased => Volatile.Read(ref _erased);

        public DateTimeOffset PromptedAt { get; private set; }

        private int _erased;

        public static async Task<ApprovalCall> StartAsync(VoiceApprovals mode = VoiceApprovals.SpeechOrDtmf)
        {
            var chat = new ToolCallingChatClient();
            var pipeline = new FakePipeline();
            var clock = new ManualTimeProvider();
            ApprovalCall? call = null;
            var agent = new AgentConfig { Name = AgentId }.WithChatClient(chat).WithVoice(voice => voice with { Approvals = mode });
            agent = agent with { Functions = agent.Functions.Add(HPDAIFunctionFactory.Create(
                async (_, _, _) =>
                {
                    Interlocked.Increment(ref call!._erased);
                    await Task.Yield();
                    return "erased";
                },
                new HPDAIFunctionFactoryOptions
                {
                    Name = "Erase",
                    Description = "Erases a value",
                    FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
                })) };
            var runtime = await new AgentRuntimeBuilder()
                .AddAgent(AgentId, agent, isDefault: true)
                .WithPermissions()
                .AddVoice()
                .BuildAsync();
            var feature = runtime.GetFeature<VoiceFeature>();
            feature.Pipeline = pipeline;
            feature.TimeProvider = clock;
            call = new ApprovalCall { Runtime = runtime, Pipeline = pipeline, Chat = chat, Clock = clock };
            call._answering = runtime.AnswerCallAsync(call.Call);
            await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the call's channel opens");
            pipeline.Say("please erase it");
            await WaitUntilAsync(() => call.Channel.GetPendingRequests().Count == 1, "the agent asks permission");
            return call;
        }

        public async Task<string> PromptAsync()
        {
            await WaitUntilAsync(() => !Outbound.Announcements.IsEmpty, "the prompt is spoken");
            PromptedAt = Clock.GetUtcNow();
            var choices = Channel.GetPendingRequests().Single().Prompt!.Choices;
            _approve = choices.First(static choice => choice.Kind == ChannelRequestChoiceKind.Approve).Id;
            _deny = choices.First(static choice => choice.Kind == ChannelRequestChoiceKind.Deny).Id;
            return Outbound.Announcements.First();
        }

        public string Choice(ChannelRequestChoiceKind kind) => kind == ChannelRequestChoiceKind.Approve ? _approve! : _deny!;

        private string? _approve;
        private string? _deny;

        public IReadOnlyList<PermissionResponseEvent> Responses()
        {
            var thread = Channel.ResolveAsync(null).AsTask().GetAwaiter().GetResult().Thread;
            var events = Runtime.SessionStore.CollectThreadEventsAsync(thread.SessionId, thread.ThreadId, CancellationToken.None)
                .AsTask().GetAwaiter().GetResult() ?? [];
            return [.. events.OfType<PermissionResponseEvent>()];
        }

        public async Task<PermissionResponseEvent> ResponseAsync()
        {
            await WaitUntilAsync(() => Responses().Count == 1, "the request is answered");
            return Responses().Single();
        }

        public async Task TurnFinishedAsync() =>
            await WaitUntilAsync(() => Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(), "the agent's turn ends");

        public async ValueTask DisposeAsync()
        {
            await Call.HangUpAsync();
            await _answering.WaitAsync(Wait);
            await Runtime.DisposeAsync();
        }
    }
}

/// <summary>Calls the <c>Erase</c> tool on its first request and answers in text after.</summary>
internal sealed class ToolCallingChatClient : IChatClient
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ChatResponse(Next()));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var message = Next();
        yield return new ChatResponseUpdate(ChatRole.Assistant, message.Contents);
    }

    private ChatMessage Next() => Interlocked.Increment(ref _calls) == 1
        ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_1", "Erase", new Dictionary<string, object?>())])
        : new ChatMessage(ChatRole.Assistant, "Done.");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, "scripted") : null;

    public void Dispose() { }
}
