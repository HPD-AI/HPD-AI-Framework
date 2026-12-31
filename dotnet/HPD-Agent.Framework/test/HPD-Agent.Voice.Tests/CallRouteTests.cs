using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using HPD.Calls;
using HPD.Calls.Carriers;
using HPD.Calls.Carriers.Twilio;
using HPD.Calls.Carriers.Twilio.Tests;
using HPD.Calls.LiveKit;
using HPD.Calls.LiveKit.Tests;
using HPD.Calls.Sip;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.RealtimeMedia;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// Every route a runtime owns ends in the same call on the same channel: SIP (<c>AddSipCalls</c>), Twilio
/// (<c>AddTwilioCalls</c>) and LiveKit (<c>AddLiveKitCalls</c>) each answer a call on <c>("call", caller)</c>, run the
/// caller's turn, and end the call with its events when the far end hangs up. The call's media is RealtimeMedia's and is
/// tested there; here the speech pipeline is the fake one.
/// </summary>
public sealed partial class CallRouteTests
{
    private const string PublicBase = "https://example.ngrok.app";

    // ── SIP ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sip_AnIncomingCall_IsAnsweredOnTheCallersChannel_AndEndsWhenThePhoneHangsUp()
    {
        await using var phone = await CallControlTests.SipNode.StartAsync("phone");
        var pipeline = new FakePipeline();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient { Reply = "Hello." }), isDefault: true)
            .AddVoice()
            .AddSipCalls(CallControlTests.SipNode.Options() with
            {
                Trunks = [new SipTrunk { Name = "loopback", Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("127.0.0.0/8")] } }]
            })
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        var events = Watch(runtime);
        var agent = runtime.GetFeature<VoiceFeature>().Route<SipCallsRoute>()!.Endpoint;
        var agentAddress = "127.0.0.1:" + agent.Stack.Listeners[0].BoundEndPoint.Port;

        var call = await phone.Endpoint.DialAsync(
            new CallDialRequest { To = $"sip:+15550001111@{agentAddress}", From = "+15552223333" });
        await call.WaitForConnectedAsync().WaitAsync(Wait);

        var setup = await OneTurnAsync(runtime, pipeline, "sip");
        await call.HangUpAsync();
        await EndedAsync(events, setup, CallEndReason.HungUp);
    }

    [Fact]
    public async Task Sip_TheRoute_IsTheRuntimesDialer()
    {
        await using var phone = await CallControlTests.SipNode.StartAsync("phone");
        var pipeline = new FakePipeline();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient { Reply = "Hello." }), isDefault: true)
            .AddVoice()
            .AddSipCalls(CallControlTests.SipNode.Options() with
            {
                Trunks = [new SipTrunk { Name = "phone", Outbound = new SipOutboundTrunk { Address = phone.Address, Numbers = ["+15551110000"] } }]
            })
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        var events = Watch(runtime);

        var call = await runtime.DialAsync("+15552220000");
        await call.WaitForConnectedAsync().WaitAsync(Wait);

        var setup = await OneTurnAsync(runtime, pipeline, "sip");
        Assert.Equal(new ChannelKey("call", "+15552220000"), setup.Channel.Key);
        await WaitUntilAsync(() => phone.Calls.Count == 1, "the phone has the call");
        Assert.True(phone.Calls.TryPeek(out var answered));
        await answered!.HangUpAsync();
        await EndedAsync(events, setup, CallEndReason.HungUp);
    }

    // ── Twilio ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Twilio_ACallThroughTheWebhookAndMediaSocket_IsAnsweredOnTheCallersChannel_AndEndsOnTwiliosStop()
    {
        var pipeline = new FakePipeline();
        await using var runtime = await TwilioRuntimeAsync(pipeline, new FakeTwilioApi());
        var events = Watch(runtime);

        await using var twilio = await ConnectTwilioAsync(runtime);

        var setup = await OneTurnAsync(runtime, pipeline, "twilio");
        Assert.Equal(new ChannelKey("call", "+14158675309"), setup.Channel.Key);
        twilio.Fake.SendStop();
        await EndedAsync(events, setup, CallEndReason.HungUp);
        await twilio.Running.WaitAsync(Wait);
    }

    [Fact]
    public async Task Twilio_PlaybackIsCarrierConfirmed_SoAPlaybackCutReportsWhatTwilioPlayed_NotWhatWasSent()
    {
        var pipeline = new FakePipeline();
        await using var runtime = await TwilioRuntimeAsync(pipeline, new FakeTwilioApi());
        await using var twilio = await ConnectTwilioAsync(runtime);
        await WaitUntilAsync(() => !pipeline.Setups.IsEmpty, "the call is answered");
        Assert.True(pipeline.Setups.TryPeek(out var setup));
        Assert.Equal(AudioPlaybackAccuracy.CarrierConfirmed, setup!.Call.Audio.Playback.Accuracy);

        // Voice's player (the one heard text is measured through) plays five seconds of audio.
        var player = new Pipeline.Realtime.CallAudioPlayer(setup.Call);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var playing = player.PlayAsync(Frames(HPD.Calls.Carriers.Twilio.Tests.TestAudio.Tone(40_000)), CancellationToken.None);
        await WaitUntilAsync(() => setup.Call.Audio.Playback.Played >= TimeSpan.FromMilliseconds(100), "Twilio confirms what it played");

        var cut = await player.ClearAsync(CancellationToken.None);
        var result = await playing.WaitAsync(Wait);

        Assert.Equal(AudioPlaybackOutcome.Cleared, result.Outcome);
        // What was heard is what Twilio had time to play, and the rest of what it was sent counts as discarded. The call sends a
        // tenth of a second ahead, so a machine that stalls for longer has nothing left to discard: the sum is what always holds.
        Assert.InRange(cut.PlayedAt, TimeSpan.FromMilliseconds(100), started.Elapsed);
        var sent = TimeSpan.FromSeconds(twilio.Fake.ReceivedAudio().Length / 8000.0);
        Assert.True(cut.PlayedAt + cut.Discarded >= sent, $"{sent} was sent; {cut.PlayedAt} heard and {cut.Discarded} discarded");
        twilio.Fake.SendStop();
    }

    [Fact]
    public async Task Twilio_TheRoute_IsTheRuntimesDialer_ThroughTwiliosRestApi()
    {
        const string dialed = "CA00000000000000000000000000000001";
        var api = new FakeTwilioApi().Respond(HttpStatusCode.Created, $$"""{"sid":"{{dialed}}","status":"queued"}""");
        await using var runtime = await TwilioRuntimeAsync(new FakePipeline(), api);

        // Twilio assigns the call's id (its CallSid), so voice learns it only when the dial returns.
        var call = await runtime.DialAsync("+15552220000", new ChannelBinding.Agent(AgentId));
        Assert.Equal(dialed, call.Id);

        Assert.Equal("twilio", call.Route);
        Assert.Equal(CallDirection.Outbound, call.Direction);
        var placed = Assert.Single(api.Requests);
        Assert.EndsWith("/Calls.json", placed.Url, StringComparison.Ordinal);
        Assert.Contains(placed.Form, field => field.Key == "To" && field.Value == "+15552220000");
        Assert.Contains(placed.Form, field => field.Key == "Url" && field.Value.StartsWith(PublicBase + "/phone/twilio", StringComparison.Ordinal));
        await call.HangUpAsync();
    }

    [Fact]
    public async Task Twilio_IsAddedOnce_AndTheRuntimeSaysWhenItHasNoCarrierRoute()
    {
        var builder = new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddTwilioCalls(TwilioTestValues.Options(new FakeTwilioApi()));
        Assert.Throws<InvalidOperationException>(() => builder.AddTwilioCalls(TwilioTestValues.Options(new FakeTwilioApi())));

        await using var plain = await BuildAsync();
        var error = Assert.Throws<InvalidOperationException>(() => plain.CarrierCalls);
        Assert.Contains("AddTwilioCalls", error.Message, StringComparison.Ordinal);
    }

    // ── LiveKit ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LiveKit_TheRoute_ServesTheRuntimesCallHost_AndRefusesCodecsWithoutOpus()
    {
        await using var server = new FakeLiveKitServer();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddLiveKitCalls(LiveKitOptionsFor(server))
            .BuildAsync();

        Assert.Equal("livekit", runtime.LiveKitCalls.RouteName);
        Assert.True(runtime.LiveKitCalls.IsRunning, "the rooms start with the runtime");

        var noOpus = LiveKitOptionsFor(server) with
        {
            Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback, Codecs = [] }
        };
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
        {
            await using var _ = await new AgentRuntimeBuilder()
                .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
                .AddLiveKitCalls(noOpus)
                .BuildAsync();
        });
        Assert.Contains("Opus", error.Message, StringComparison.Ordinal);
    }

    // Needs libopus: a room's calls publish Opus.
    [Fact]
    public async Task LiveKit_AParticipantInAJoinedRoom_IsAnsweredOnTheCallersChannel_AndEndsWhenTheyLeave()
    {
        await using var server = new FakeLiveKitServer();
        var pipeline = new FakePipeline();
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient { Reply = "Hello." }), isDefault: true)
            .AddVoice()
            .AddLiveKitCalls(LiveKitOptionsFor(server))
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        var events = Watch(runtime);

        var join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob"));
        var joining = runtime.LiveKitCalls.JoinAsync(join.Room!.Name).AsTask();
        var accepting = server.AcceptAsync(Wait);
        if (await Task.WhenAny(joining, accepting) == joining)
            await joining; // Surface setup failures instead of timing out waiting for a connection.
        var session = await accepting;
        await using var sfu = new ScriptedSfu(session);
        sfu.Start();
        await session.SendAsync(new SignalResponse { Join = join });
        sfu.Room = await joining.WaitAsync(Wait);

        var setup = await OneTurnAsync(runtime, pipeline, "livekit");
        Assert.Equal("lk:room-a:bob", setup.Call.Id);
        await sfu.LeaveAsync("PA_b", "bob", DisconnectReason.ClientInitiated);
        await EndedAsync(events, setup, CallEndReason.HungUp);
    }

    // ── The scenario every route runs ──────────────────────────────────────────

    // The call is answered on ("call", caller) by the default agent, and the caller's turn is answered.
    private static async Task<VoiceCallSetup> OneTurnAsync(AgentRuntime runtime, FakePipeline pipeline, string route)
    {
        await WaitUntilAsync(() => !pipeline.Setups.IsEmpty, "the call is answered");
        Assert.True(pipeline.Setups.TryPeek(out var setup));
        Assert.StartsWith(route, setup!.Call.Route, StringComparison.Ordinal);
        Assert.Equal(new ChannelKey("call", setup.Caller.Id), setup.Channel.Key);
        Assert.True(runtime.Channels.TryGet(setup.Channel.Key, out _));
        Assert.Equal(AgentId, setup.AgentId);

        pipeline.Say("hello there");
        await WaitUntilAsync(
            () => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(),
            "the caller's turn is answered");
        Assert.Contains(pipeline.Outbound.Outputs.OfType<ChannelOutput.TextCompleted>(), text => text.Text == "Hello.");
        return setup;
    }

    private static async Task EndedAsync(ConcurrentQueue<AgentCallEvent> events, VoiceCallSetup setup, CallEndReason reason)
    {
        await WaitUntilAsync(
            () => events.OfType<CallEndedEvent>().Any(ended => ended.CallId == setup.Call.Id),
            "the call ends");
        var ended = events.OfType<CallEndedEvent>().Single(e => e.CallId == setup.Call.Id);
        Assert.Equal(reason, ended.Reason);
        Assert.Equal(1, ended.CallerTurns);
        Assert.Contains(events.OfType<CallStartedEvent>(), started => started.CallId == setup.Call.Id && started.CallerId == setup.Caller.Id);
    }

    private static ConcurrentQueue<AgentCallEvent> Watch(AgentRuntime runtime)
    {
        var events = new ConcurrentQueue<AgentCallEvent>();
        runtime.Subscribe<AgentCallEvent>(events.Enqueue);
        return events;
    }

    // ── Twilio plumbing: Twilio's side through the runtime's carrier endpoint ──

    private static async Task<AgentRuntime> TwilioRuntimeAsync(FakePipeline pipeline, FakeTwilioApi api)
    {
        var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient { Reply = "Hello." }), isDefault: true)
            .AddVoice()
            .AddTwilioCalls(
                TwilioTestValues.Options(api) with { CallerId = "+18005551212" },
                carriers => carriers.PublicBaseUrl = PublicBase)
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        return runtime;
    }

    private sealed class TwilioConnection(FakeTwilio fake, Task running) : IAsyncDisposable
    {
        public FakeTwilio Fake { get; } = fake;

        public Task Running { get; } = running;

        public async ValueTask DisposeAsync()
        {
            await Fake.DisposeAsync();
            try
            {
                await Running.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // The socket ended with the test.
            }
        }
    }

    // Twilio posts the voice webhook, upgrades to the stream URL the TwiML names, and starts the stream.
    private static async Task<TwilioConnection> ConnectTwilioAsync(AgentRuntime runtime)
    {
        var endpoint = runtime.CarrierCalls;
        const string webhookUrl = PublicBase + "/phone/twilio";
        KeyValuePair<string, string>[] form =
        [
            new("AccountSid", TwilioTestValues.AccountSid),
            new("ApiVersion", "2010-04-01"),
            new("CallSid", TwilioTestValues.CallSid),
            new("CallStatus", "ringing"),
            new("Called", "+18005551212"),
            new("Caller", "+14158675309"),
            new("Direction", "inbound"),
            new("From", "+14158675309"),
            new("To", "+18005551212")
        ];
        var twiml = await endpoint.HandleWebhookAsync("twilio", new CarrierHttpRequest
        {
            Url = webhookUrl,
            Method = "POST",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Twilio-Signature"] = TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, webhookUrl, form)
            },
            Body = System.Text.Encoding.UTF8.GetBytes(string.Join('&', form.Select(field => $"{Uri.EscapeDataString(field.Key)}={Uri.EscapeDataString(field.Value)}"))),
            ContentType = "application/x-www-form-urlencoded; charset=utf-8"
        });
        Assert.Equal(200, twiml.Status);
        var streamUrl = StreamUrl().Match(twiml.Body!).Groups[1].Value;
        var token = streamUrl[(streamUrl.LastIndexOf('/') + 1)..];
        var upgrade = new CarrierHttpRequest
        {
            Url = streamUrl,
            Method = "GET",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Twilio-Signature"] = TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, streamUrl, [])
            }
        };
        Assert.Null(endpoint.AuthorizeMediaSocket("twilio", token, upgrade, out var grant));

        (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
        var fake = new FakeTwilio(client);
        fake.SendConnected();
        fake.SendStart();
        return new TwilioConnection(fake, endpoint.RunMediaSocketAsync(grant!, server));
    }

    private static async IAsyncEnumerable<HPD.Audio.Primitives.AudioFrame> Frames(short[] samples)
    {
        await Task.Yield();
        for (var offset = 0; offset < samples.Length; offset += 160)
            yield return HPD.Calls.Carriers.Twilio.Tests.TestAudio.Frame(samples[offset..Math.Min(samples.Length, offset + 160)]);
    }

    [GeneratedRegex("<Stream url=\"(wss://[^\"]+/phone/twilio/media/[A-Za-z0-9_-]+)\">")]
    private static partial Regex StreamUrl();

    private static LiveKitOptions LiveKitOptionsFor(FakeLiveKitServer server) => new()
    {
        Url = server.Url,
        ApiKey = "APItest",
        ApiSecret = "test-secret-of-at-least-thirty-two-characters",
        Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback }
    };
}
