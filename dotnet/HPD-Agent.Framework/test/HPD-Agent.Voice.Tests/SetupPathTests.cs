using HPD.Agent.AspNetCore;
using HPD.Agent.Channels;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Voice.AspNetCore;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// Each way to set up a call's agent and host its calls answers a call: a JSON-only definition, JSON plus a
/// code-supplied client override (borrowed, and transferred across several calls), a transport from the runtime's
/// default, and calls hosted by ASP.NET (<c>AddVoiceCalls</c>), by the runtime's own WebRTC route, and by a call host the
/// application owns. The fluent definition is covered by <see cref="DefaultPipelineTests"/>.
/// </summary>
public sealed class SetupPathTests
{
    private const string Caller = "+15550001111";

    private static readonly TimeSpan Speech = TimeSpan.FromMilliseconds(600);

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(1200);

    // A definition as data: every speech client from the provider registered by name, a greeting, recording off.
    private const string Json = """
        {
          "name": "voice-agent",
          "clients": {
            "transport": "chat",
            "speechToText": { "provider": { "key": "voice-fake" }, "modelName": "stt-model" },
            "textToSpeech": { "provider": { "key": "voice-fake" }, "modelName": "tts-model" },
            "voiceActivity": { "provider": { "key": "voice-fake" } },
            "endOfTurn": { "provider": { "key": "voice-fake" } }
          },
          "voice": { "greeting": "Hello from a JSON agent.", "greetingRedialWindow": "00:00:00" }
        }
        """;

    [Fact]
    public void APartialVoiceSection_KeepsTheDefaultsOfWhatItLeavesOut()
    {
        // Fails on net10.0 (found 2026-12-08): every member left out reads as default(T), so Enabled is false, the
        // timeouts are zero and the nested sections are null, and the runtime refuses the agent.
        var voice = HpdAgentConfigSerializer.Deserialize("""{ "name": "a", "voice": { "greeting": "hi" } }""")!.Voice!;

        Assert.Equal(new VoiceConfig { Greeting = "hi" }, voice);
    }

    [Fact]
    public async Task AJsonOnlyDefinition_AnswersACall_GreetsWithItsTextToSpeech_AndHearsWithItsSpeechToText()
    {
        var provider = new VoiceFakeProvider();
        var config = HpdAgentConfigSerializer.Deserialize(Json, VoiceFakeProvider.Composition(provider))!;
        await using var runtime = await BuildAsync(provider, config);
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");
        await WaitUntilAsync(() => Spoken(provider.TextToSpeech).Contains("JSON agent", StringComparison.Ordinal), "the greeting is synthesized");
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(200), "the greeting plays");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task JsonPlusABorrowedOverride_SpeaksWithTheOverride_NotTheProvider()
    {
        var provider = new VoiceFakeProvider();
        var mine = new FakeTextToSpeechClient { Provider = "mine" };
        var config = HpdAgentConfigSerializer.Deserialize(Json, VoiceFakeProvider.Composition(provider))!
            .WithChatClient(new ScriptedChatClient { Reply = "It is noon." });
        config = config.WithClientConfig<TextToSpeechClientConfig>(HPD.Agent.Providers.ProviderClientFamily.TextToSpeech, c => c with { Override = ClientOverride<ITextToSpeechClient>.Borrow(mine, "mine", "local", "mine.tts") });
        await using (var runtime = await BuildAsync(provider, config))
        {
            var call = new LiveCall(Caller);
            var answering = runtime.AnswerCallAsync(call);
            await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");
            provider.SpeechToText.Lines.Enqueue("What time is it?");
            await call.SpeakAsync(Speech, voice: true);
            await call.SpeakAsync(Pause, voice: false);

            await WaitUntilAsync(() => Spoken(mine).Contains("It is noon.", StringComparison.Ordinal), "the reply is spoken by the override");
            Assert.Contains("JSON agent", Spoken(mine), StringComparison.Ordinal);
            Assert.Empty(Spoken(provider.TextToSpeech));
            await call.HangUpAsync();
            await answering.WaitAsync(Wait);
        }
    }

    [Fact]
    public async Task JsonPlusAnOverrideWithNoIdentity_SpeaksWithTheOverride()
    {
        // Provider, backend and adapter are optional: an override that names none of them still resolves.
        var provider = new VoiceFakeProvider();
        var mine = new FakeTextToSpeechClient { Provider = "mine" };
        var config = HpdAgentConfigSerializer.Deserialize(Json, VoiceFakeProvider.Composition(provider))!;
        config = config.WithClientConfig<TextToSpeechClientConfig>(HPD.Agent.Providers.ProviderClientFamily.TextToSpeech, c => c with { Override = ClientOverride<ITextToSpeechClient>.Borrow(mine) });
        await using var runtime = await BuildAsync(provider, config);
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => Spoken(mine).Contains("JSON agent", StringComparison.Ordinal), "the override greets");
        Assert.Empty(Spoken(provider.TextToSpeech));

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task AClientThatDoesNotResolve_EndsTheCall_AndSaysWhyOnTheThread()
    {
        var provider = new VoiceFakeProvider
        {
            TextToSpeechIssue = new ProviderValidationIssue(
                "voice-fake.key_missing", "clients.textToSpeech", "The text-to-speech key is missing.", "Set the key.")
        };
        var config = HpdAgentConfigSerializer.Deserialize(Json, VoiceFakeProvider.Composition(provider))!;
        await using var runtime = await BuildAsync(provider, config);
        var events = new System.Collections.Concurrent.ConcurrentQueue<AgentCallEvent>();
        using var watch = runtime.Subscribe<AgentCallEvent>(events.Enqueue);
        var call = new LiveCall(Caller);

        await runtime.AnswerCallAsync(call).WaitAsync(Wait);

        await WaitUntilAsync(() => events.OfType<CallFailedEvent>().Any(), "the failure is on the thread");
        var failed = events.OfType<CallFailedEvent>().Single();
        Assert.Equal(call.Id, failed.CallId);
        Assert.Equal("voice-fake.key_missing", failed.Error.Code);
        Assert.Equal(ProviderClientFamily.TextToSpeech, failed.Family);
        Assert.Contains("The text-to-speech key is missing.", failed.Error.Message, StringComparison.Ordinal);
        Assert.Contains("Set the key.", failed.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATransferredOverride_ServesSeveralCallsInARow_AndIsReleasedWithTheRuntime()
    {
        var provider = new VoiceFakeProvider();
        var mine = new FakeTextToSpeechClient { Provider = "mine" };
        var owner = new TrackingOwner();
        var config = HpdAgentConfigSerializer.Deserialize(Json, VoiceFakeProvider.Composition(provider))!;
        config = config.WithClientConfig<TextToSpeechClientConfig>(HPD.Agent.Providers.ProviderClientFamily.TextToSpeech, c => c with { Override = ClientOverride<ITextToSpeechClient>.Transfer(
            mine, owner, RuntimeOverrideLifetime.Agent, "mine", "local", "mine.tts") });

        await using (var runtime = await BuildAsync(provider, config))
        {
            for (var i = 1; i <= 3; i++)
            {
                var call = new LiveCall(Caller);
                var answering = runtime.AnswerCallAsync(call);
                await WaitUntilAsync(() => mine.Whole.Count + mine.Streamed.Count >= i, $"call {i} is greeted by the transferred client");
                await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(200), $"call {i}'s greeting plays");
                await call.HangUpAsync();
                await answering.WaitAsync(Wait);
                Assert.False(owner.Disposed, $"the transfer is still owned after call {i}");
            }
            Assert.Empty(Spoken(provider.TextToSpeech));
        }
        Assert.True(owner.Disposed);
    }

    [Fact]
    public async Task AnAgentWithNoTransport_TakesTheRuntimesDefault_AndARealtimeDefaultAnswersOnTheRealtimeModel()
    {
        var provider = new VoiceFakeProvider();
        var model = new RealtimeCallLegTests.ScriptedRealtimeClient();
        var config = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient());
        config = config with { Clients = config.Clients with { Realtime = new RealtimeClientConfig
        {
            Override = ClientOverride<IRealtimeClient>.Borrow(model, "test", "local", "test.realtime")
        } } };
        config = config with { Clients = config.Clients with { VoiceActivity = new VoiceActivityClientConfig { Provider = new ProviderReference { Key = VoiceFakeProvider.Key } } } };
        Assert.Null(config.Clients.Transport);
        await using var runtime = await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, config, isDefault: true)
            .WithDefaultTransport(AgentModelTransportMode.Realtime)
            .AddVoice()
            .BuildAsync();
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out var open) &&
            open.Context.GetCapability<RealtimeCallSession>() is not null, "the call adds its realtime session");
        await call.SpeakAsync(Speech, voice: true);
        await call.SpeakAsync(Pause, voice: false);
        await WaitUntilAsync(() => model.Sessions.Count == 1, "the realtime model hears the caller");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task AspNetHosting_AddVoiceCalls_AnswersACallOnTheHostedRuntime()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHPDAgentRuntime(runtime => runtime
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddVoice());
        builder.Services.AddVoiceCalls().AddWebRtc();
        await using var app = builder.Build();
        app.MapVoiceCalls();
        await app.StartAsync();
        try
        {
            var runtime = app.Services.GetRequiredService<HPD.Agent.Hosting.Lifecycle.HPDAgentHost>().Runtime;
            var call = new LiveCall(Caller);
            await app.Services.GetRequiredService<AudioCallHost>().AdmitAsync(call.Id, "test", _ => Task.FromResult(call));

            await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the hosted runtime answers");
            await WaitUntilAsync(() => OpenChannel(runtime, Caller).Context.GetCapability<ICallControl>() is not null, "the call is up");
            await call.HangUpAsync();
            await WaitUntilAsync(() => runtime.Channels.Open.Count == 0, "the call's channel closes");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task AnAppOwnedCallHost_WhoseHandlerIsAnswerCallAsync_AnswersACall()
    {
        await using var runtime = await VoiceTestRuntime.BuildAsync();
        await using var host = new AudioCallHost((call, ct) => runtime.AnswerCallAsync(call, ct));
        var call = new LiveCall(Caller);

        await host.AdmitAsync(call.Id, "test", _ => Task.FromResult(call));

        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the runtime answers");
        await WaitUntilAsync(() => OpenChannel(runtime, Caller).Context.GetCapability<ICallControl>() is not null, "the call is up");
        await call.HangUpAsync();
        await WaitUntilAsync(() => runtime.Channels.Open.Count == 0, "the call's channel closes");
    }

    [Fact]
    public async Task TheRuntimesOwnWebRtcRoute_IsReachable_AndRefusesABadOffer()
    {
        // A real offer needs a browser; this checks the route the runtime owns is the one signalling reaches.
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddVoice()
            .AddWebRtcCalls(RealtimeMediaDefaults.WebRtc)
            .BuildAsync();

        var route = runtime.WebRtcCalls;
        var refused = await Assert.ThrowsAsync<AudioCallException>(() =>
            route.HandleOfferAsync(new WebRtcOfferRequest { Sdp = "nonsense", Type = "offer" }, new AudioCallParty { UserId = "u" }));
        Assert.Same(route, runtime.WebRtcCalls);
        Assert.NotEqual(AudioCallFailure.Busy, refused.Reason);
    }

    private static async Task<AgentRuntime> BuildAsync(VoiceFakeProvider provider, AgentConfig config) =>
        await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, config, isDefault: true)
            .AddVoice()
            .BuildAsync();

    private static string Spoken(FakeTextToSpeechClient client) => string.Concat(client.Whole.Concat(client.Streamed));

    private sealed class TrackingOwner : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
