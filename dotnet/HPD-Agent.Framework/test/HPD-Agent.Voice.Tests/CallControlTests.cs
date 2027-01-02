using System.Collections.Concurrent;
using System.Net;
using HPD.Agent.Channels;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.Sip;
using HPD.Media.Sip;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// The call's agent is fixed for the call; transfer (a blind SIP transfer) and bridge (dial, join, leave the agent out)
/// through <see cref="ICallControl"/>.
/// </summary>
public sealed class CallControlTests
{
    private const string Caller = "+15551234567";

    [Fact]
    public async Task Route_RunsOncePerCall_WithNoInput_AndEveryTurnOfTheCallGoesToItsAgent()
    {
        var routed = new ConcurrentQueue<ChannelRouteContext>();
        var pipeline = new FakePipeline();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient { Reply = "support here" }), isDefault: true)
            .AddAgent("billing", new AgentConfig { Name = "billing" }.WithChatClient(new ScriptedChatClient { Reply = "billing here" }))
            .AddVoice(options => options.Route = context =>
            {
                routed.Enqueue(context);
                // A lookup that would send every later ask elsewhere: the call keeps its first answer.
                return ValueTask.FromResult<ChannelBinding>(new ChannelBinding.Agent(routed.Count == 1 ? AgentId : "billing"));
            })
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;

        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the call's channel opens");
        pipeline.Say("first question");
        await WaitUntilAsync(() => Finished(pipeline) == 1, "the first turn ends");
        pipeline.Say("second question");
        await WaitUntilAsync(() => Finished(pipeline) == 2, "the second turn ends");
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        var asked = Assert.Single(routed);
        Assert.Null(asked.Input);
        Assert.All(pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnStarted>(), turn => Assert.Equal(AgentId, turn.AgentId));
        Assert.Equal(["support here", "support here"], pipeline.Outbound.Outputs.OfType<ChannelOutput.TextCompleted>().Select(text => text.Text));

        // The next call asks the route again, and keeps that answer.
        var again = new FakeCall(Caller);
        var answeringAgain = runtime.AnswerCallAsync(again);
        await WaitUntilAsync(() => routed.Count == 2, "the next call runs the route");
        pipeline.Say("third question");
        await WaitUntilAsync(() => Finished(pipeline) == 3, "the next call's turn ends");
        await again.HangUpAsync();
        await answeringAgain.WaitAsync(Wait);
        Assert.Equal("billing", pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnStarted>().Last().AgentId);
        Assert.Equal(2, routed.Count);
    }

    [Fact]
    public async Task Transfer_OnACallThatIsNotSip_IsNotSupported_AndTheCallGoesOn()
    {
        await using var runtime = await BuildAsync(pipeline: new FakePipeline());
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var control = await ControlAsync(runtime, Caller);

        Assert.False(control.CanTransfer);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => control.TransferAsync("sip:queue@pbx.example.com").AsTask());
        Assert.Contains("only SIP calls", error.Message, StringComparison.Ordinal);
        Assert.Equal(CallState.Connected, call.State);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task SipTransfer_HandsTheCallOver_AndTheCallEndsTransferred_WithItsEventsAndHooks()
    {
        // The queue the call goes to, and the phone that called: it accepts the transfer and calls the queue.
        await using var queue = await SipNode.StartAsync("queue");
        await using var phone = await SipNode.StartAsync("phone", transfers: true);
        var hooks = new RecordingCallMiddleware("hooks");
        var pipeline = new FakePipeline();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddVoice()
            .AddSipCalls(SipNode.Options() with
            {
                Trunks = [new SipTrunk { Name = "phone", Outbound = new SipOutboundTrunk { Address = phone.Address, Numbers = ["+15551110000"] } }]
            })
            .WithMiddleware(hooks)
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        var events = new ConcurrentQueue<AgentCallEvent>();
        using var watch = runtime.Subscribe<AgentCallEvent>(events.Enqueue);

        // The agent calls the phone; a tool then transfers the call to the queue.
        var call = await runtime.DialAsync("+15552220000");
        await call.WaitForConnectedAsync().WaitAsync(Wait);
        var control = await ControlAsync(runtime, "+15552220000");
        Assert.True(control.CanTransfer);
        await control.TransferAsync(queue.Uri("support-queue")).AsTask().WaitAsync(Wait);

        await WaitUntilAsync(() => events.OfType<CallEndedEvent>().Any(), "the call ends");
        Assert.Equal(CallEnd.Transferred, call.End);
        var transferred = Assert.Single(events.OfType<CallTransferredEvent>());
        Assert.Equal(call.Id, transferred.CallId);
        Assert.Equal(queue.Uri("support-queue"), transferred.Target);
        Assert.Equal(CallEndReason.Transferred, events.OfType<CallEndedEvent>().Single().Reason);
        var order = events.Select(evt => evt.GetType()).ToList();
        Assert.True(order.IndexOf(typeof(CallTransferredEvent)) < order.IndexOf(typeof(CallEndedEvent)));
        await WaitUntilAsync(() => !hooks.Ended.IsEmpty, "the ended hooks run");
        Assert.Equal(CallEndReason.Transferred, hooks.Ended.Single().Reason);
        // The phone now talks to the queue.
        await WaitUntilAsync(() => queue.Calls.Count == 1, "the phone calls the queue");
    }

    [Fact]
    public async Task ATransferFromATool_EndsTheTurn_AndNoOtherToolRuns()
    {
        await using var queue = await SipNode.StartAsync("queue");
        await using var phone = await SipNode.StartAsync("phone", transfers: true);
        var target = queue.Uri("support-queue");
        var second = 0;
        var agent = new AgentConfig { Name = AgentId }.WithChatClient(new TwoToolsClient());
        agent.Functions.Add(HPDAIFunctionFactory.Create(
            async (_, context, token) =>
            {
                await context.Channel!.GetCapability<ICallControl>()!.TransferAsync(target, token);
                return "transferred";
            },
            new HPDAIFunctionFactoryOptions { Name = "Transfer", Description = "Transfers the call" }));
        agent.Functions.Add(HPDAIFunctionFactory.Create(
            async (_, _, token) =>
            {
                await Task.Delay(100, token); // the call has ended by now
                Interlocked.Increment(ref second);
                return "done";
            },
            new HPDAIFunctionFactoryOptions { Name = "Second", Description = "Does something else" }));
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, agent, isDefault: true)
            .AddVoice()
            .AddSipCalls(SipNode.Options() with
            {
                Trunks = [new SipTrunk { Name = "phone", Outbound = new SipOutboundTrunk { Address = phone.Address, Numbers = ["+15551110000"] } }]
            })
            .BuildAsync();
        var pipeline = new FakePipeline();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        var events = new ConcurrentQueue<AgentCallEvent>();
        using var watch = runtime.Subscribe<AgentCallEvent>(events.Enqueue);

        var call = await runtime.DialAsync("+15552220000");
        await call.WaitForConnectedAsync().WaitAsync(Wait);
        await ControlAsync(runtime, "+15552220000");
        var thread = (await OpenChannel(runtime, "+15552220000").ResolveAsync(null)).Thread;
        pipeline.Say("put me through to support");

        await WaitUntilAsync(() => events.OfType<CallEndedEvent>().Any(), "the call ends");
        Assert.Equal(target, Assert.Single(events.OfType<CallTransferredEvent>()).Target);
        Assert.Equal(CallEndReason.Transferred, events.OfType<CallEndedEvent>().Single().Reason);
        await Task.Delay(300);
        Assert.Equal(0, second);
        var history = await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
        Assert.Equal("put me through to support", Assert.Single(history!.Messages, static message => message.Role == ChatRole.User).Text);
    }

    // Asks for the transfer, then for the second tool.
    private sealed class TwoToolsClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [Next()])));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [Next()]);
        }

        private FunctionCallContent Next() => Interlocked.Increment(ref _calls) == 1
            ? new FunctionCallContent("call-1", "Transfer", new Dictionary<string, object?>())
            : new FunctionCallContent("call-2", "Second", new Dictionary<string, object?>());

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("two-tools", null, "two-tools") : null;

        public void Dispose() { }
    }

    [Fact]
    public async Task SipTransfer_RefusedByTheFarEnd_Throws_AndTheCallGoesOn()
    {
        await using var phone = await SipNode.StartAsync("phone", transfers: false);
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddVoice()
            .AddSipCalls(SipNode.Options() with
            {
                Trunks = [new SipTrunk { Name = "phone", Outbound = new SipOutboundTrunk { Address = phone.Address, Numbers = ["+15551110000"] } }]
            })
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = new FakePipeline();

        var call = await runtime.DialAsync("+15552220000");
        await call.WaitForConnectedAsync().WaitAsync(Wait);
        var control = await ControlAsync(runtime, "+15552220000");
        var error = await Assert.ThrowsAsync<CallTransferException>(() => control.TransferAsync("sip:queue@127.0.0.1").AsTask().WaitAsync(Wait));
        Assert.Equal(603, error.StatusCode);
        Assert.Equal(CallState.Connected, call.State);
        Assert.False(control.CanTransfer && call.State != CallState.Connected);
        await call.HangUpAsync();
    }

    [Fact]
    public async Task Bridge_DialsJoinsAndLeavesTheAgentOut_ThenTheOtherPartyLeaving_GivesTheCallerBack()
    {
        var pipeline = new FakePipeline();
        var dialer = new BridgeDialer();
        await using var runtime = await BuildAsync(pipeline: pipeline, voice: options => options.Dialer = dialer);
        dialer.Runtime = runtime;
        var events = new ConcurrentQueue<AgentCallEvent>();
        using var watch = runtime.Subscribe<AgentCallEvent>(events.Enqueue);
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var control = await ControlAsync(runtime, Caller);
        pipeline.Outbound.Speaking = true; // the agent is speaking when the bridge starts
        var pump = pipeline.Pumps.Single();

        Assert.True(control.CanBridge);
        await control.BridgeAsync("+15553334444").AsTask().WaitAsync(Wait);

        Assert.True(control.IsBridged);
        var other = dialer.Calls.Single();
        Assert.Equal("+15553334444", other.To!.Number);
        Assert.Equal(1, pipeline.Outbound.Interrupts); // the agent's speech was cut
        Assert.Equal(1, pump.Pauses);                  // and the bridge reads the caller's audio
        await WaitUntilAsync(() => events.OfType<CallBridgedEvent>().Any(), "the bridge is announced");
        var bridged = Assert.Single(events.OfType<CallBridgedEvent>());
        Assert.Equal(other.Id, bridged.BridgedCallId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.BridgeAsync("+15550000000").AsTask());

        // The other party hangs up: the caller is the agent's again.
        await other.HangUpAsync(CallEnd.RemoteHungUp);
        await WaitUntilAsync(() => events.OfType<CallBridgeEndedEvent>().Any(), "the bridge ends");
        Assert.Equal("bridged-party", events.OfType<CallBridgeEndedEvent>().Single().EndedBy);
        await WaitUntilAsync(() => !control.IsBridged, "the call is the agent's again");
        Assert.Equal(1, pump.Resumes);
        Assert.Equal(CallState.Connected, call.State);
        Assert.Null(dialer.Answering.Single().Exception);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task Bridge_PassesTheVoiceOnly_AlsoBetweenTwoCallsWithACamera()
    {
        var pipeline = new FakePipeline();
        var heard = new HeardSink();
        FakeCall? others = null;
        var dialer = new BridgeDialer
        {
            Camera = true,
            Prepare = other =>
            {
                others = other;
                other.AttachOutbound(heard);
            }
        };
        await using var runtime = await BuildAsync(pipeline: pipeline, voice: options => options.Dialer = dialer);
        dialer.Runtime = runtime;
        var call = new FakeCall(Caller, camera: true);
        var answering = runtime.AnswerCallAsync(call);
        var control = await ControlAsync(runtime, Caller);
        await control.BridgeAsync("+15553334444").AsTask().WaitAsync(Wait);

        // Half a second of voice passes while the caller's camera shows pictures: none is read, so none is decoded or asked for.
        await WaitUntilAsync(
            () =>
            {
                call.Say();
                call.Show();
                return heard.Writes >= 50;
            },
            "the voice passes");
        Assert.Equal(0, others!.PicturesSent);
        Assert.False(call.Camera!.ReceiveWanted.IsRead);
        Assert.False(others.Camera!.ReceiveWanted.IsRead);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task Bridge_TheCallerHangingUp_HangsUpTheOtherParty_AndEndsTheCall()
    {
        var pipeline = new FakePipeline();
        var dialer = new BridgeDialer();
        await using var runtime = await BuildAsync(pipeline: pipeline, voice: options => options.Dialer = dialer);
        dialer.Runtime = runtime;
        var events = new ConcurrentQueue<AgentCallEvent>();
        using var watch = runtime.Subscribe<AgentCallEvent>(events.Enqueue);
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var control = await ControlAsync(runtime, Caller);
        await control.BridgeAsync("+15553334444").AsTask().WaitAsync(Wait);
        var other = dialer.Calls.Single();

        await call.HangUpAsync(CallEnd.RemoteHungUp);
        await answering.WaitAsync(Wait);

        await other.WaitForEndAsync().WaitAsync(Wait);
        await WaitUntilAsync(() => events.OfType<CallEndedEvent>().Any(), "the call ends");
        var ended = Assert.Single(events.OfType<CallBridgeEndedEvent>());
        Assert.Equal("caller", ended.EndedBy);
        var order = events.Select(evt => evt.GetType()).ToList();
        Assert.True(order.IndexOf(typeof(CallBridgeEndedEvent)) < order.IndexOf(typeof(CallEndedEvent)));
    }

    [Fact]
    public async Task Bridge_WhenTheOtherPartyCannotBeReached_Throws_AndTheAgentGoesOn()
    {
        var pipeline = new FakePipeline();
        var dialer = new BridgeDialer { Fail = true };
        await using var runtime = await BuildAsync(pipeline: pipeline, voice: options => options.Dialer = dialer);
        dialer.Runtime = runtime;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var control = await ControlAsync(runtime, Caller);
        var pump = pipeline.Pumps.Single();

        var error = await Assert.ThrowsAsync<CallBridgeException>(() => control.BridgeAsync("+15553334444").AsTask().WaitAsync(Wait));
        Assert.Equal("+15553334444", error.To);
        Assert.False(control.IsBridged);
        Assert.Equal(1, pump.Resumes);
        Assert.Equal(CallState.Connected, call.State);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task Bridge_WithoutADialer_IsNotSupported()
    {
        await using var runtime = await BuildAsync(pipeline: new FakePipeline());
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var control = await ControlAsync(runtime, Caller);

        Assert.False(control.CanBridge);
        await Assert.ThrowsAsync<NotSupportedException>(() => control.BridgeAsync("+15553334444").AsTask());

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    private static int Finished(FakePipeline pipeline) => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Count();

    private static async Task<ICallControl> ControlAsync(AgentRuntime runtime, string caller)
    {
        ICallControl? control = null;
        await WaitUntilAsync(
            () => runtime.Channels.TryGet(new ChannelKey("call", caller), out var channel) &&
                  (control = channel.Context.GetCapability<ICallControl>()) is not null,
            "the call's control is on its channel");
        return control!;
    }

    private sealed class HeardSink : IAudioSink
    {
        private int writes;

        public int Writes => Volatile.Read(ref writes);

        public AudioFormat? PreferredFormat => new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16000, ChannelCount = 1 };

        public bool TryWrite(in AudioFrame frame)
        {
            Interlocked.Increment(ref writes);
            return true;
        }

        public AudioSinkState State => AudioSinkState.Open;

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            TryWrite(frame);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Places connected fake calls and hands each to the runtime, as a call host runs a dialed call's handler.</summary>
    private sealed class BridgeDialer : ICallDialer
    {
        public AgentRuntime? Runtime { get; set; }

        public bool Fail { get; init; }

        public bool Camera { get; init; }

        public Action<FakeCall>? Prepare { get; init; }

        public ConcurrentQueue<FakeCall> Calls { get; } = new();

        public ConcurrentQueue<Task> Answering { get; } = new();

        public IReadOnlyList<string> Routes => ["test"];

        public CallMediaKinds Media => CallMediaKinds.Audio;

        public ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new CallException(CallFailure.RemoteBusy, "busy");
            var call = new FakeCall(request.To, request.Id, CallDirection.Outbound, camera: Camera);
            Prepare?.Invoke(call);
            Calls.Enqueue(call);
            Answering.Enqueue(Runtime!.AnswerCallAsync(call, CancellationToken.None));
            return ValueTask.FromResult<Call>(call);
        }
    }

    /// <summary>A SIP endpoint on loopback with its own call host: a phone or a PBX queue.</summary>
    internal sealed class SipNode : IAsyncDisposable
    {
        private SipNode(CallHost host, SipEndpoint endpoint)
        {
            Host = host;
            Endpoint = endpoint;
        }

        public ConcurrentQueue<Call> Calls { get; } = new();

        public CallHost Host { get; }

        public SipEndpoint Endpoint { get; }

        public string Address => "127.0.0.1:" + Endpoint.Stack.Listeners[0].BoundEndPoint.Port;

        public string Uri(string user) => $"sip:{user}@{Address}";

        public static SipEndpointOptions Options() => new()
        {
            Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
            Calls = new SipCallOptions { BindAddress = IPAddress.Loopback, Inactivity = null, RtcpInterval = TimeSpan.FromMilliseconds(500) },
            Stack = new SipStackOptions
            {
                Listeners = [],
                UserAgent = "HPD-Voice-Test",
                Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(100) }
            }
        };

        public static async Task<SipNode> StartAsync(string name, bool transfers = false)
        {
            SipNode? node = null;
            var host = new CallHost(async (call, token) =>
            {
                node!.Calls.Enqueue(call);
                try
                {
                    await call.WaitForEndAsync(token);
                }
                catch (OperationCanceledException)
                {
                }
            });
            var endpoint = new SipEndpoint(host, Options() with
            {
                Name = name,
                Trunks = [new SipTrunk { Name = "loopback", Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("127.0.0.0/8")] } }],
                TransferRequested = transfers ? (_, _) => ValueTask.FromResult(true) : null
            });
            node = new SipNode(host, endpoint);
            await endpoint.StartAsync();
            return node;
        }

        public async ValueTask DisposeAsync()
        {
            await Endpoint.DisposeAsync();
            await Host.DisposeAsync();
        }
    }
}
