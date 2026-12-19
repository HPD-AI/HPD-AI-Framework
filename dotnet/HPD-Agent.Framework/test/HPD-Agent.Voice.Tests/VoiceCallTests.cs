using System.Collections.Concurrent;
using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Calls;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>One call is one channel: opened by the call, answered by the default agent, closed by the hang-up.</summary>
public sealed class VoiceCallTests
{
    private const string Caller = "+15551234567";

    [Fact]
    public async Task Call_OpensOneChannelKeyedByCaller_OnTheDefaultAgent_AndClosesItOnHangUp()
    {
        await using var runtime = await BuildAsync();
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the call's channel opens");

        var channel = OpenChannel(runtime, Caller);
        Assert.Single(runtime.Channels.Open);
        Assert.Equal(new ChannelKey("call", Caller), channel.Key);
        var resolution = await channel.ResolveAsync(null);
        Assert.Equal(new ChannelBinding.Agent(AgentId), resolution.Binding);
        await WaitUntilAsync(() => channel.Context.GetCapability<ICallControl>() is not null, "the call is controllable");
        Assert.False(answering.IsCompleted, "the handler waits for the call to end");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.True(channel.Completion.IsCompletedSuccessfully);
        Assert.Empty(runtime.Channels.Open);
        Assert.Null(channel.Context.GetCapability<ICallControl>());
        Assert.Equal(new ChannelKey("call", Caller), await runtime.ChannelStore.GetKeyAsync(new ChannelKey("call", Caller)));
    }

    [Fact]
    public void ChannelOptions_InterruptAndPersistByDefault_AndPassBindingAndSessionThrough_WithTheRoutePinned()
    {
        Func<ChannelRouteContext, ValueTask<ChannelBinding>> route = _ => ValueTask.FromResult<ChannelBinding>(new ChannelBinding.Agent("x"));
        Func<ChannelKey, ValueTask<string?>> session = _ => ValueTask.FromResult<string?>("s");
        var defaults = new VoiceOptions().ToChannelOptions(null);
        var set = new VoiceOptions { Binding = new ChannelBinding.Agent("a"), Session = session, Persist = false }.ToChannelOptions(null);
        var routed = new VoiceOptions { Route = route }.ToChannelOptions(null);
        var dialed = new VoiceOptions { Route = route }.ToChannelOptions(new ChannelBinding.Agent("sales"));

        Assert.Equal(AgentBusyBehavior.Interrupt, defaults.WhenBusy);
        Assert.True(defaults.Persist);
        Assert.Null(defaults.Binding);
        Assert.Equal(new ChannelBinding.Agent("a"), set.Binding);
        Assert.Same(session, set.Session);
        Assert.False(set.Persist);
        // A call's route runs once per call: the options carry a pinned copy of it.
        Assert.NotNull(routed.Route);
        Assert.NotSame(route, routed.Route);
        Assert.Equal(new ChannelBinding.Agent("sales"), dialed.Binding);
        Assert.Null(dialed.Route);
    }

    [Fact]
    public async Task SecondCall_FromTheSameNumber_ContinuesTheSameSession()
    {
        await using var runtime = await BuildAsync();

        var first = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(first);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the first call's channel opens");
        var firstSession = OpenChannel(runtime, Caller).Scope.SessionId;
        await first.HangUpAsync();
        await answering.WaitAsync(Wait);

        var second = new FakeCall(Caller);
        answering = runtime.AnswerCallAsync(second);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the second call's channel opens");
        Assert.Equal(firstSession, OpenChannel(runtime, Caller).Scope.SessionId);
        await second.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task CallHooks_PairPerCall_AndKnowTheFirstCall()
    {
        var hooks = new RecordingCallMiddleware("a");
        await using var runtime = await BuildAsync(middleware: hooks);

        for (var i = 0; i < 2; i++)
        {
            var call = new FakeCall(Caller);
            var answering = runtime.AnswerCallAsync(call);
            await WaitUntilAsync(() => hooks.Started.Count == i + 1, "the call-started hook runs");
            Assert.Equal(i, hooks.Ended.Count);
            await call.HangUpAsync();
            await answering.WaitAsync(Wait);
        }

        Assert.Equal(["a:started", "a:ended", "a:started", "a:ended"], hooks.Log);
        var started = hooks.Started.ToArray();
        Assert.True(started[0].IsFirstCall);
        Assert.Null(started[0].SinceLastCall);
        Assert.False(started[1].IsFirstCall);
        Assert.NotNull(started[1].SinceLastCall);
        Assert.Equal(Caller, started[0].Caller.Id);
        Assert.All(hooks.Ended, ended => Assert.Equal(CallEndReason.HungUp, ended.Reason));
    }

    [Fact]
    public async Task FailingStartHook_ReachesOnErrorAsync_AndTheCallGoesOn()
    {
        var failing = new RecordingCallMiddleware("failing", throwOnStart: true);
        var after = new RecordingCallMiddleware("after");
        await using var runtime = await BuildAsync(middleware: [failing, after]);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => after.Started.Count == 1, "the next hook runs");
        await WaitUntilAsync(() => !failing.Errors.IsEmpty, "the failure is reported");
        Assert.False(answering.IsCompleted);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        var error = Assert.Single(failing.Errors);
        Assert.Equal(ErrorSource.Channel, error.Source);
        Assert.Equal("failing failed", error.Error.Message);
        Assert.Single(after.Errors);
        Assert.Equal(["failing:ended"], failing.Log.Where(line => line.EndsWith(":ended")));
        Assert.Equal(["after:started", "after:ended"], after.Log);
    }

    [Fact]
    public async Task CallEvents_AreWrittenToTheConversation_WithTotals()
    {
        var pipeline = new FakePipeline();
        var client = new ScriptedChatClient { Reply = "Hi there" };
        await using var runtime = await BuildAsync(client, pipeline: pipeline);
        var events = new ConcurrentQueue<AgentEvent>();
        using var watch = runtime.Subscribe<AgentEvent>(evt =>
        {
            if (evt is AgentCallEvent or UserAudioTranscriptCompletedEvent)
                events.Enqueue(evt);
        });
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => events.OfType<CallStartedEvent>().Any(), "the call starts");
        pipeline.Say("what are your hours");
        await WaitUntilAsync(
            () => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(),
            "the agent's turn reaches the speaker");
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        await WaitUntilAsync(() => events.OfType<CallEndedEvent>().Any(), "the call ends");

        var request = Assert.Single(client.Requests);
        Assert.Contains(request, message => message.Text == "what are your hours");
        var completed = Assert.Single(pipeline.Outbound.Outputs.OfType<ChannelOutput.TextCompleted>());
        Assert.Equal("Hi there", completed.Text);
        Assert.Single(events.OfType<UserAudioTranscriptCompletedEvent>());

        var startedEvent = Assert.Single(events.OfType<CallStartedEvent>());
        Assert.Equal(call.Id, startedEvent.CallId);
        Assert.Equal(Caller, startedEvent.CallerId);
        Assert.Equal("inbound", startedEvent.CallDirection);
        Assert.True(startedEvent.IsFirstCall);
        var endedEvent = Assert.Single(events.OfType<CallEndedEvent>());
        Assert.Equal(CallEndReason.HungUp, endedEvent.Reason);
        Assert.Equal(1, endedEvent.CallerTurns);
        Assert.Equal(1, endedEvent.AgentTurns);
        Assert.Equal([AgentId], endedEvent.Agents);
        Assert.Equal(OpenOrStoredSession(runtime), startedEvent.SessionId);
        Assert.Equal((await runtime.SessionStore.LoadSessionAsync(startedEvent.SessionId!))!.FirstThreadId, endedEvent.ThreadId);
        Assert.Equal(AgentModelTransportMode.Chat, Assert.Single(pipeline.Setups).Transport);
    }

    [Fact]
    public async Task StartHook_SayAsync_IsSpoken()
    {
        var pipeline = new FakePipeline();
        var greeter = new RecordingCallMiddleware("greeter") { Say = "Thanks for calling." };
        await using var runtime = await BuildAsync(pipeline: pipeline, middleware: greeter);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(
            () => pipeline.Outbound.Outputs.OfType<ChannelOutput.TextCompleted>().Any(text => text.Text == "Thanks for calling."),
            "the greeting reaches the speaker");
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task RealtimeAgent_SkipsTheSpeechToTextPath()
    {
        var pipeline = new FakePipeline();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .WithDefaultTransport(AgentModelTransportMode.Realtime)
            .AddVoice()
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => !pipeline.Setups.IsEmpty, "the pipeline is set up");
        Assert.Equal(AgentModelTransportMode.Realtime, Assert.Single(pipeline.Setups).Transport);
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task RuntimeStop_EndsTheCall_WithShutdown()
    {
        var hooks = new RecordingCallMiddleware("a");
        var runtime = await BuildAsync(middleware: hooks);
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => hooks.Started.Count == 1, "the call starts");

        await runtime.DisposeAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal(CallState.Closed, call.State);
        Assert.Equal(CallEndReason.Shutdown, Assert.Single(hooks.Ended).Reason);
    }

    [Fact]
    public async Task SecondLiveCall_FromTheSameCaller_IsHungUp()
    {
        await using var runtime = await BuildAsync();
        var first = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(first);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the first call's channel opens");

        var second = new FakeCall(Caller);
        await runtime.AnswerCallAsync(second).WaitAsync(Wait);

        Assert.Equal(CallState.Closed, second.State);
        Assert.NotEqual(CallState.Closed, first.State);
        await first.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task OutboundCall_IsKeyedByWhoWasCalled()
    {
        await using var runtime = await BuildAsync();
        var call = new FakeCall("+15550001111", direction: CallDirection.Outbound);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", "+15550001111"), out _), "the callee's channel opens");
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task DialAsync_WithoutADialer_SaysHowToAddOne()
    {
        await using var runtime = await BuildAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.DialAsync("+15550001111"));
        Assert.Contains("AddSipCalls", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DialAsync_AnswersTheDialedCall_WithItsBinding()
    {
        var dialer = new FakeDialer();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddAgent("sales", new AgentConfig { Name = "sales" }.WithChatClient(new ScriptedChatClient()))
            .AddVoice(options => options.Dialer = dialer)
            .BuildAsync();
        dialer.Runtime = runtime;

        var call = await runtime.DialAsync("+15550001111", new ChannelBinding.Agent("sales"));
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", "+15550001111"), out _), "the callee's channel opens");

        var resolution = await OpenChannel(runtime, "+15550001111").ResolveAsync(null);
        Assert.Equal(new ChannelBinding.Agent("sales"), resolution.Binding);
        Assert.Equal(call.Id, dialer.Requests.Single().Id);
        await call.HangUpAsync();
        await dialer.Answering!.WaitAsync(Wait);
    }

    private static string? OpenOrStoredSession(AgentRuntime runtime) =>
        runtime.ChannelStore.GetAsync(new ChannelKey("call", Caller)).AsTask().Result?.SessionId;

    /// <summary>Dials by answering a fake outbound call on the runtime, as a call host runs a dialed call's handler.</summary>
    private sealed class FakeDialer : ICallDialer
    {
        public AgentRuntime? Runtime { get; set; }

        public ConcurrentQueue<CallDialRequest> Requests { get; } = new();

        public Task? Answering { get; private set; }

        public IReadOnlyList<string> Routes => ["test"];

        public CallMediaKinds Media => CallMediaKinds.Audio;

        public ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            var call = new FakeCall(request.To, request.Id, CallDirection.Outbound);
            Answering = Runtime!.AnswerCallAsync(call, CancellationToken.None);
            return ValueTask.FromResult<Call>(call);
        }
    }
}
