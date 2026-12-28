using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HPD.Agent.AspNetCore;
using HPD.Agent.Channels;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Voice.AspNetCore;
using HPD.Calls;
using HPD.Calls.WebRTC;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// A call that joins a thread an application owns (D21): the runtime method, and <c>POST .../voice</c> over HTTP with
/// a real browser-side WebRTC offer on loopback.
/// </summary>
public sealed class ThreadCallTests
{
    private const string Caller = "+15553330000";
    private const string Other = "other-agent";

    [Fact]
    public async Task ACallOnAThread_ContinuesItsTextHistory_InAChannelOfItsOwn_ThatLeavesNoKey()
    {
        var chat = new ScriptedChatClient { Reply = "Hello Ada" };
        var pipeline = new FakePipeline();
        await using var runtime = await BuildAsync(client: chat, pipeline: pipeline);
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var thread = created;
        await runtime.RunAsync("My name is Ada.", session, created.ThreadId);

        var call = new FakeCall(Caller);
        var key = new ChannelKey("call", call.Id);
        var answering = runtime.AnswerCallAsync(call, thread);
        await WaitUntilAsync(() => runtime.Channels.TryGet(key, out _), "the call's channel attaches");
        var channel = runtime.Channels.Open.Single();
        Assert.Equal(key, channel.Key);
        Assert.Equal(new ChannelScope.Thread(thread), channel.Scope);
        Assert.Equal(new ChannelBinding.Agent(AgentId), (await channel.ResolveAsync(null)).Binding);
        Assert.False(runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the caller's own channel is not used");

        await WaitUntilAsync(() => channel.Context.GetCapability<ICallControl>() is not null, "the call is up");
        pipeline.Say("what is my name");
        await WaitUntilAsync(() => chat.Requests.Count == 2, "the agent answers the caller");

        // The call's turn reaches the model with the thread's text turn before it.
        var request = chat.Requests.Last().Select(static message => message.Text).ToList();
        Assert.Contains("My name is Ada.", request);
        Assert.Contains("what is my name", request);

        // A preemptive reply asks the model before the caller's turn is sent, and a hang-up then drops the turn.
        var deadline = DateTime.UtcNow + Wait;
        while (!(await runtime.SessionStore.ProjectThreadAsync(
                   session, created.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None))!
               .Messages.Any(static message => message.Text == "what is my name"))
        {
            Assert.True(DateTime.UtcNow < deadline, "the caller's turn is on the thread");
            await Task.Delay(10);
        }

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        Assert.Empty(runtime.Channels.Open);
        Assert.Null(await runtime.ChannelStore.GetKeyAsync(key));
        var history = await runtime.SessionStore.ProjectThreadAsync(
            session, created.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
        Assert.Contains(history!.Messages, static message => message.Role == ChatRole.User && message.Text == "what is my name");
    }

    [Fact]
    public async Task ACallJoiningAConversation_IsNotGreeted_ButACallOnAnEmptyThreadIs()
    {
        const string greeting = "Hi, this is Acme support.";
        var hooks = new RecordingCallMiddleware("after-greeting");
        await using var runtime = await BuildAsync(
            pipeline: new FakePipeline(), agentVoice: voice => voice with { Greeting = greeting }, middleware: hooks);

        // A thread with a text turn on it: the call continues that conversation.
        var talkingThread = (await runtime.CreateSessionAsync()).Key;
        var talking = talkingThread.SessionId;
        await runtime.RunAsync("My name is Ada.", talking, talkingThread.ThreadId);
        Assert.Equal(0, await GreetingsAsync(runtime, talkingThread));
        await CallOnThreadAsync(runtime, talkingThread);
        Assert.Equal(0, await GreetingsAsync(runtime, talkingThread));

        // An empty thread: greeted.
        var freshThread = (await runtime.CreateSessionAsync()).Key;
        var fresh = freshThread.SessionId;
        await CallOnThreadAsync(runtime, freshThread);
        Assert.Equal(1, await GreetingsAsync(runtime, freshThread));

        var started = hooks.Started.ToArray();
        Assert.True(started[0].ContinuesConversation);
        Assert.False(started[1].ContinuesConversation);

        static async Task CallOnThreadAsync(AgentRuntime runtime, ThreadKey thread)
        {
            var call = new FakeCall(Caller);
            var answering = runtime.AnswerCallAsync(call, thread);
            await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", call.Id), out var channel) &&
                channel.Context.GetCapability<ICallControl>() is not null, "the call is up");
            await Task.Delay(200); // the greeting, when there is one, is written as the call starts
            await call.HangUpAsync();
            await answering.WaitAsync(Wait);
        }

        async Task<int> GreetingsAsync(AgentRuntime runtime, ThreadKey thread)
        {
            var history = await runtime.SessionStore.ProjectThreadAsync(
                thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
            return history?.Messages.Count(message => message.Role == ChatRole.Assistant && message.Text == greeting) ?? 0;
        }
    }

    [Fact]
    public async Task ANamedAgent_AnswersTheCall_AndTheRouteIsNotAsked()
    {
        var asked = 0;
        await using var runtime = await BuildWithOtherAsync(voice => voice.Route = _ =>
        {
            Interlocked.Increment(ref asked);
            return ValueTask.FromResult<ChannelBinding>(new ChannelBinding.Agent(AgentId));
        });
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;

        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call, created, Other);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", call.Id), out _), "the call's channel attaches");
        var channel = runtime.Channels.Open.Single();
        await WaitUntilAsync(() => channel.Context.GetCapability<ICallControl>() is not null, "the call is up");

        Assert.Equal(new ChannelBinding.Agent(Other), (await channel.ResolveAsync(null)).Binding);
        Assert.Equal(0, Volatile.Read(ref asked));
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task WithNoAgentNamed_TheRoutePicksOnce_SeeingTheCallsKeyAndTheThread()
    {
        var contexts = new List<ChannelRouteContext>();
        await using var runtime = await BuildWithOtherAsync(voice => voice.Route = context =>
        {
            lock (contexts)
                contexts.Add(context);
            return ValueTask.FromResult<ChannelBinding>(new ChannelBinding.Agent(Other));
        });
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var thread = created;

        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call, thread);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", call.Id), out _), "the call's channel attaches");
        var channel = runtime.Channels.Open.Single();
        await WaitUntilAsync(() => channel.Context.GetCapability<ICallControl>() is not null, "the call is up");
        await channel.ResolveAsync(null);
        await channel.ResolveAsync(null);

        var context = Assert.Single(contexts);
        Assert.Equal(new ChannelKey("call", call.Id), context.Key);
        Assert.Equal(new ChannelScope.Thread(thread), context.Scope);
        Assert.Null(context.Input);
        Assert.Equal(new ChannelBinding.Agent(Other), (await channel.ResolveAsync(null)).Binding);
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task AnUnknownThreadOrAgent_OrALiveCallOnTheThread_IsRefused()
    {
        await using var runtime = await BuildAsync(pipeline: new FakePipeline());
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        var thread = created;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.AnswerCallAsync(new FakeCall(Caller), new ThreadKey(session, "missing")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.AnswerCallAsync(new FakeCall(Caller), new ThreadKey("no-such-session", "main")));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            runtime.AnswerCallAsync(new FakeCall(Caller), thread, "no-such-agent"));
        Assert.Empty(runtime.Channels.Open);

        var first = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(first, thread);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", first.Id), out _), "the first call attaches");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.AnswerCallAsync(new FakeCall("+15559990000"), thread));
        Assert.Contains("one live call", refused.Message, StringComparison.Ordinal);
        await first.HangUpAsync();
        await answering.WaitAsync(Wait);

        // Once the first call ends, the thread takes another.
        var second = new FakeCall(Caller);
        answering = runtime.AnswerCallAsync(second, thread);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", second.Id), out _), "the next call attaches");
        await second.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task VoiceEndpoint_AnswersTheOffer_AndTheCallJoinsTheThread_AsTheIdentifiedCaller()
    {
        var hooks = new RecordingCallMiddleware("hooks");
        await using var running = await StartAppAsync(hooks);
        var app = running.App;
        var runtime = app.Services.GetRequiredService<HPDAgentHost>().Runtime;
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        using var http = Client(app);
        await using var browser = await WebRtcCall.OfferAsync(BrowserOptions);

        using var post = new HttpRequestMessage(HttpMethod.Post, $"/sessions/{session}/threads/{created.ThreadId}/voice?agentId={Other}")
        {
            Content = JsonContent.Create(new { sdp = browser.LocalDescription, type = "offer" })
        };
        post.Headers.Add("X-User", "alice");
        using var response = await http.SendAsync(post);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("answer", answer.GetProperty("type").GetString());
        var callId = answer.GetProperty("pc_id").GetString()!;
        Assert.StartsWith("v=0", answer.GetProperty("sdp").GetString(), StringComparison.Ordinal);

        await browser.AcceptAnswerAsync(answer.GetProperty("sdp").GetString()!);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", callId), out _), "the call joins the thread");
        var channel = runtime.Channels.Open.Single();
        Assert.Equal(new ChannelScope.Thread(created), channel.Scope);
        Assert.Equal(new ChannelBinding.Agent(Other), (await channel.ResolveAsync(null)).Binding);
        await WaitUntilAsync(() => hooks.Started.Count == 1, "the call starts");
        var started = Assert.Single(hooks.Started);
        Assert.Equal(callId, started.CallId);
        Assert.Equal("alice", started.Caller.Id);

        // The thread's path also takes the hang-up, as the realtime client sends it.
        using var hangUp = new HttpRequestMessage(HttpMethod.Delete, $"/sessions/{session}/threads/{created.ThreadId}/voice")
        {
            Content = JsonContent.Create(new { pc_id = callId })
        };
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(hangUp)).StatusCode);
        await WaitUntilAsync(() => runtime.Channels.Open.Count == 0, "the call's channel closes");
        Assert.Null(await runtime.ChannelStore.GetKeyAsync(new ChannelKey("call", callId)));
    }

    [Fact]
    public async Task VoiceEndpoint_RefusesAnUnknownSessionThreadOrAgent_ABadBody_AndABusyThread()
    {
        await using var running = await StartAppAsync();
        var app = running.App;
        var runtime = app.Services.GetRequiredService<HPDAgentHost>().Runtime;
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        using var http = Client(app);
        await using var browser = await WebRtcCall.OfferAsync(BrowserOptions);
        var offer = new { sdp = browser.LocalDescription, type = "offer" };

        await AssertProblemAsync(await http.PostAsJsonAsync("/sessions/nope/threads/main/voice", offer), 404, "not_found");
        await AssertProblemAsync(await http.PostAsJsonAsync($"/sessions/{session}/threads/nope/voice", offer), 404, "not_found");
        await AssertProblemAsync(
            await http.PostAsJsonAsync($"/sessions/{session}/threads/{created.ThreadId}/voice?agentId=nobody", offer), 404, "not_found");
        await AssertProblemAsync(
            await http.PostAsync($"/sessions/{session}/threads/{created.ThreadId}/voice", new StringContent("{", System.Text.Encoding.UTF8, "application/json")),
            400, "invalid_request");
        Assert.Equal(0, app.Services.GetRequiredService<CallHost>().ActiveCalls);

        // A live call holds the thread: a second offer is refused before it is answered.
        var live = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(live, created);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", live.Id), out _), "a call holds the thread");
        await AssertProblemAsync(await http.PostAsJsonAsync($"/sessions/{session}/threads/{created.ThreadId}/voice", offer), 409, "invalid_state");
        await live.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task TheRuntimesOwnWebRtcRoute_TakesTheSameTarget_AndChecksItBeforeAnswering()
    {
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddVoice()
            .AddWebRtcCalls(BrowserOptions)
            .BuildAsync();
        var created = (await runtime.CreateSessionAsync()).Key;
        var session = created.SessionId;
        await using var browser = await WebRtcCall.OfferAsync(BrowserOptions);
        var offer = new WebRtcOfferRequest { Sdp = browser.LocalDescription };

        var refused = await Assert.ThrowsAsync<CallException>(() =>
            runtime.AnswerWebRtcOfferAsync(offer, null, new ThreadKey(session, "missing")));
        Assert.Equal(CallFailure.NotFound, refused.Reason);

        var answer = await runtime.AnswerWebRtcOfferAsync(offer, null, created);
        await browser.AcceptAnswerAsync(answer.Sdp);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", answer.PcId), out _), "the call joins the thread");
        Assert.Equal(new ChannelScope.Thread(created), runtime.Channels.Open.Single().Scope);
        await runtime.WebRtcCalls.HandleHangUpAsync(new WebRtcHangUpRequest { PcId = answer.PcId });
        await WaitUntilAsync(() => runtime.Channels.Open.Count == 0, "the call's channel closes");
    }

    private static WebRtcCallOptions BrowserOptions => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Pcmu()]
    };

    private static async Task<AgentRuntime> BuildWithOtherAsync(Action<VoiceOptions> voice)
    {
        var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
            .AddAgent(Other, new AgentConfig { Name = Other }.WithChatClient(new ScriptedChatClient()))
            .AddVoice(voice)
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = new FakePipeline();
        return runtime;
    }

    /// <summary>A started application, stopped and disposed at the end of the test.</summary>
    private sealed record RunningApp(WebApplication App) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static async Task<RunningApp> StartAppAsync(RecordingCallMiddleware? hooks = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHPDAgentRuntime(runtime =>
        {
            runtime
                .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient()), isDefault: true)
                .AddAgent(Other, new AgentConfig { Name = Other }.WithChatClient(new ScriptedChatClient()));
            if (hooks is not null)
                runtime.WithMiddleware(hooks);
            runtime.AddVoice();
        });
        builder.Services.AddVoiceCalls().AddWebRtc(webrtc => webrtc with
        {
            Calls = BrowserOptions,
            IdentifyCaller = context => new CallParty { UserId = context.Request.Headers["X-User"].ToString() }
        });
        var app = builder.Build();
        app.MapVoiceCalls();
        await app.StartAsync();
        return new RunningApp(app);
    }

    private static HttpClient Client(WebApplication app) => new()
    {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First())
    };

    private static async Task AssertProblemAsync(HttpResponseMessage response, int status, string reason)
    {
        using (response)
        {
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(reason, problem.GetProperty("reason").GetString());
        }
    }
}
