using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Turns;
using HPD.Agent.Voice.Providers;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.TurnDetection;
using HPD.Audio.VoiceActivity;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// Calls through the default pipeline, end to end: the agent's speech-to-text, text-to-speech, voice activity and
/// end-of-turn clients come from a provider registered by name, so they resolve through the call's client set (D15).
/// </summary>
public sealed class DefaultPipelineTests
{
    private const string Caller = "+15559870000";

    private static readonly TimeSpan Speech = TimeSpan.FromMilliseconds(600);

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(1200);

    [Fact]
    public async Task TheCallerSpeaks_TheTurnReachesTheAgent_AndTheReplyIsPlayed_ThenHangUpReleasesTheClients()
    {
        var provider = new VoiceFakeProvider();
        var chat = new ScriptedChatClient { Reply = "It is noon." };
        await using var runtime = await BuildAsync(provider, Agent(chat));
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");
        Assert.Equal(1, provider.VoiceActivityCreated);
        Assert.False(provider.VoiceActivity.Single().Disposed);

        provider.SpeechToText.Lines.Enqueue("What time is it?");
        await call.SpeakAsync(Speech, voice: true);
        await call.SpeakAsync(Pause, voice: false);

        await WaitUntilAsync(() => !chat.Requests.IsEmpty, "the turn reaches the agent");
        Assert.Equal("What time is it?", chat.Requests.Single().Last(message => message.Role == ChatRole.User).Text);
        await WaitUntilAsync(() => provider.TextToSpeech.Streamed.Concat(provider.TextToSpeech.Whole).Any(), "the reply is synthesized");
        Assert.Contains("It is noon.", string.Concat(provider.TextToSpeech.Streamed.Concat(provider.TextToSpeech.Whole)));
        // 10 ms of audio a character: the reply's 110 ms reach the call.
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(100), "the reply plays on the call");

        var thread = (await OpenChannel(runtime, Caller).ResolveAsync(null)).Thread;
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        // The call's lease ended with it: the per-call voice activity component is released, the STT session closed.
        Assert.True(provider.VoiceActivity.Single().Disposed);
        Assert.True(provider.SpeechToText.Participants.Single().Disposed);
        var ended = Assert.Single((await Journal(runtime, thread)).OfType<CallEndedEvent>());
        Assert.Equal(1, ended.CallerTurns);
    }

    [Fact]
    public async Task HangingUpInMidSentence_WithProviderTurnDetection_SavesTheWords()
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.EndsAtSilence = true;
        provider.SpeechToText.Lines.Enqueue("please cancel my order");
        await using var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()).WithVoice(voice => voice with
        {
            Turn = voice.Turn with { Commits = VoiceTranscriptCommits.Provider }
        }));
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await WaitUntilAsync(() => speech.Count == 1, "the caller is heard speaking");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal("please cancel my order", Assert.Single((await Journal(runtime, thread)).OfType<UserMessageEvent>()).Text);
        Assert.Equal(0ul, provider.SpeechToText.Participants.Single().Commits);
    }

    // The first sentence's final comes after the hang-up too, and says nothing about the second.
    [Fact]
    public async Task HangingUp_WithProviderTurnDetection_WaitsForEverySentenceStillOwed()
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.EndsAtSilence = true;
        provider.SpeechToText.LineDelay = TimeSpan.FromMilliseconds(600);
        provider.SpeechToText.Lines.Enqueue("please cancel");
        provider.SpeechToText.Lines.Enqueue("my order");
        await using var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()).WithVoice(voice => voice with
        {
            Turn = voice.Turn with { Commits = VoiceTranscriptCommits.Provider }
        }));
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await call.SpeakAsync(TimeSpan.FromMilliseconds(300), voice: false);
        await call.SpeakAsync(Speech, voice: true);
        await WaitUntilAsync(() => speech.Count == 2, "the caller speaks again");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal("please cancel my order", Assert.Single((await Journal(runtime, thread)).OfType<UserMessageEvent>()).Text);
    }

    [Fact]
    public async Task HangingUpRightAfterASentence_WithProviderTurnDetection_SavesIt()
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.EndsAtSilence = true;
        provider.SpeechToText.LineDelay = TimeSpan.FromMilliseconds(600);
        provider.SpeechToText.Lines.Enqueue("please cancel my order");
        await using var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()).WithVoice(voice => voice with
        {
            Turn = voice.Turn with { Commits = VoiceTranscriptCommits.Provider }
        }));
        var stopped = new ConcurrentQueue<CallerSpeechEndedEvent>();
        runtime.Subscribe<CallerSpeechEndedEvent>(stopped.Enqueue);
        var (call, answering, thread, _) = await SpeakingAsync(runtime, provider);
        await call.SpeakAsync(TimeSpan.FromMilliseconds(300), voice: false);
        await WaitUntilAsync(() => stopped.Count == 1, "the caller is heard to stop");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal("please cancel my order", Assert.Single((await Journal(runtime, thread)).OfType<UserMessageEvent>()).Text);
    }

    [Fact]
    public async Task HangingUpInMidSentence_WhileAPermissionRequestWaits_SavesNothingOfTheAnswer()
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.Lines.Enqueue("please erase it");
        provider.SpeechToText.Lines.Enqueue("yes go ahead");
        var erased = 0;
        var agent = Agent(new LastWordsTests.StepClient("call:Erase", "done"));
        agent.Functions.Add(LastWordsTests.Tool("Erase", (_, _) =>
        {
            Interlocked.Increment(ref erased);
            return Task.FromResult<object?>("erased");
        }, permission: true));
        await using var runtime = await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, agent, isDefault: true).WithPermissions().AddVoice().BuildAsync();
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await call.SpeakAsync(Pause, voice: false);
        await WaitUntilAsync(
            () => runtime.GetPendingRequests(thread, AgentEventHierarchy.ThreadAndDescendants).Count == 1, "it asks");
        await call.SpeakAsync(Speech, voice: true);
        await WaitUntilAsync(() => speech.Count == 2, "the caller speaks again");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        var events = await Journal(runtime, thread);
        Assert.Equal("please erase it", Assert.Single(events.OfType<UserMessageEvent>()).Text);
        Assert.Empty(events.OfType<PermissionResponseEvent>());
        Assert.Equal(0, erased);
    }

    [Fact]
    public async Task HangingUpInMidSentence_WhenNothingWasSaid_SavesNothing()
    {
        var provider = new VoiceFakeProvider();
        await using var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()));
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await WaitUntilAsync(() => speech.Count == 1, "the caller is heard speaking");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal(1ul, provider.SpeechToText.Participants.Single().Commits);
        Assert.Empty((await Journal(runtime, thread)).OfType<UserMessageEvent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HangingUpInMidSentence_SavesTheWordsSpeechToTextStillOwed(bool closesSlowly)
    {
        var provider = new VoiceFakeProvider();
        if (closesSlowly)
            provider.SpeechToText.StopTime = TimeSpan.FromSeconds(30);
        var finals = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SpeechToText.Finals = finals.Task;
        provider.SpeechToText.Lines.Enqueue("please cancel my order");
        var chat = new ScriptedChatClient();
        await using var runtime = await BuildAsync(provider, Agent(chat));
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await WaitUntilAsync(() => speech.Count == 1, "the caller is heard speaking");
        var stt = provider.SpeechToText.Participants.Single();
        Assert.Equal(0ul, stt.Commits);

        await call.HangUpAsync();
        await WaitUntilAsync(() => stt.Commits == 1, "speech to text is asked for the sentence");
        finals.SetResult();
        await answering.WaitAsync(Wait);

        var said = Assert.Single((await Journal(runtime, thread)).OfType<UserMessageEvent>());
        Assert.Equal("please cancel my order", said.Text);
        Assert.Empty(chat.Requests);
        Assert.True(closesSlowly || stt.Disposed);
    }

    // Final text wins over the text so far, also when it is empty; without it the text so far is kept.
    [Theory]
    [InlineData("please cancel my order", "please cancel my order")]
    [InlineData("", null)]
    [InlineData(null, "please cancer my")]
    public async Task HangingUpInMidSentence_KeepsTheTextSoFar_OnlyWithoutAFinal(string? final, string? saved)
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.Partial = "please cancer my";
        if (final is null)
            provider.SpeechToText.Finals = new TaskCompletionSource().Task;
        else
            provider.SpeechToText.Lines.Enqueue(final);
        await using var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()));
        var partials = new ConcurrentQueue<UserAudioTranscriptDeltaEvent>();
        runtime.Subscribe<UserAudioTranscriptDeltaEvent>(partials.Enqueue);
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await WaitUntilAsync(() => speech.Count == 1 && !partials.IsEmpty, "the caller is heard speaking");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        var events = await Journal(runtime, thread);
        string[] expected = saved is null ? [] : [saved];
        Assert.Equal(expected, events.OfType<UserMessageEvent>().Select(static said => said.Text));
        Assert.Equal(expected, events.OfType<UserAudioTranscriptCompletedEvent>().Select(static said => said.Text));
    }

    [Fact]
    public async Task HangingUpInMidSentence_WaitsOnlySoLong_ForWordsThatDoNotCome()
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.Finals = new TaskCompletionSource().Task;
        await using var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()));
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await WaitUntilAsync(() => speech.Count == 1, "the caller is heard speaking");

        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        // Less than the 5 s a hang-up waits at most.
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(since) < TimeSpan.FromSeconds(4.5));
        Assert.Empty((await Journal(runtime, thread)).OfType<UserMessageEvent>());
        Assert.True(provider.SpeechToText.Participants.Single().Disposed);
    }

    [Fact]
    public async Task HangingUpAfterTheSentence_AsksSpeechToTextForNothingMore()
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.Lines.Enqueue("please cancel my order");
        var chat = new ScriptedChatClient();
        await using var runtime = await BuildAsync(provider, Agent(chat));
        var (call, answering, thread, _) = await SpeakingAsync(runtime, provider);
        await call.SpeakAsync(Pause, voice: false);
        await WaitUntilAsync(() => !chat.Requests.IsEmpty, "the turn reaches the agent");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal(1ul, provider.SpeechToText.Participants.Single().Commits);
        Assert.Single((await Journal(runtime, thread)).OfType<UserMessageEvent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HangingUpInMidSentence_StopsTheAgentAtOnce_NotAfterTheLastWords(bool preemptive)
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.Lines.Enqueue("look it up");
        provider.SpeechToText.Lines.Enqueue("and the other one");
        var running = new HeldChatClient();
        await using var runtime = await BuildAsync(provider, Agent(running).WithVoice(voice => voice with
        {
            Turn = voice.Turn with { Preemptive = voice.Turn.Preemptive with { Enabled = preemptive } }
        }));
        var turns = 0;
        using var watch = runtime.Subscribe<MessageTurnStartedEvent>(_ => Interlocked.Increment(ref turns));
        var (call, answering, thread, speech) = await SpeakingAsync(runtime, provider);
        await call.SpeakAsync(Pause, voice: false);
        await running.Entered.Task.WaitAsync(Wait);
        await WaitUntilAsync(() => Volatile.Read(ref turns) == 1, "the turn runs");
        // The second sentence is answered only once the agent has stopped: waited for first, it would not come.
        provider.SpeechToText.Finals = running.Cancelled.Task;
        await call.SpeakAsync(Speech, voice: true);
        await WaitUntilAsync(() => speech.Count == 2, "the caller speaks again");
        Assert.False(running.Cancelled.Task.IsCompleted);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.True(running.Cancelled.Task.IsCompleted);
        Assert.Equal(
            ["look it up", "and the other one"],
            (await Journal(runtime, thread)).OfType<UserMessageEvent>().Select(static said => said.Text));
    }

    // A call whose caller has begun to speak.
    private static async Task<(LiveCall Call, Task Answering, ThreadKey Thread, ConcurrentQueue<CallerSpeechStartedEvent> Speech)>
        SpeakingAsync(AgentRuntime runtime, VoiceFakeProvider provider)
    {
        var speech = new ConcurrentQueue<CallerSpeechStartedEvent>();
        runtime.Subscribe<CallerSpeechStartedEvent>(speech.Enqueue);
        var call = new LiveCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");
        await call.SpeakAsync(Speech, voice: true);
        return (call, answering, (await OpenChannel(runtime, Caller).ResolveAsync(null)).Thread, speech);
    }

    // Answers nothing until it is cancelled.
    private sealed class HeldChatClient : IChatClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                Cancelled.TrySetResult();
            }
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("held", null, "held") : null;

        public void Dispose() { }
    }

    [Fact]
    public async Task HangUp_WaitsUntilTheSpeechToTextSessionIsClosed()
    {
        var provider = new VoiceFakeProvider();
        provider.SpeechToText.StopTime = TimeSpan.FromMilliseconds(300);
        await using var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()));
        var call = new LiveCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.True(provider.SpeechToText.Participants.Single().Disposed);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("write")]
    [InlineData("stop")]
    [InlineData("dispose")]
    public async Task HangUp_EndsTheCall_WhenTheSpeechToTextSessionDoesNotClose_AndHoldsItsClientsUntilItDoes(string hangs)
    {
        var provider = new VoiceFakeProvider();
        var stt = provider.SpeechToText;
        var chat = new ScriptedChatClient { Reply = "It is noon." };
        await using var runtime = await BuildAsync(provider, Agent(chat));
        var ended = new ConcurrentQueue<CallEndedEvent>();
        using var watch = runtime.Subscribe<CallEndedEvent>(ended.Enqueue);
        if (hangs is "connect")
            stt.Hangs = hangs;
        var call = new LiveCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => stt.Participants.Count == 1 && provider.VoiceActivityCreated == 1, "speech to text connects");
        if (hangs is not "connect")
        {
            stt.Lines.Enqueue("What time is it?");
            await call.SpeakAsync(Speech, voice: true);
            await call.SpeakAsync(Pause, voice: false);
            await WaitUntilAsync(() => !chat.Requests.IsEmpty, "the turn reaches the agent");
            stt.Hangs = hangs;
            await call.SpeakAsync(TimeSpan.FromMilliseconds(100), voice: false);
        }
        var thread = (await OpenChannel(runtime, Caller).ResolveAsync(null)).Thread;

        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(since), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4.5));
        await WaitUntilAsync(() => ended.Count == 1, "the call has ended");
        if (hangs is not "connect")
            Assert.Single(await Journal(runtime, thread), static evt => evt is UserMessageEvent { Text: "What time is it?" });

        // The same caller calls again while the first session is still closing, and that one's clients are still held.
        stt.Hangs = null;
        var again = new LiveCall(Caller);
        var answeringAgain = runtime.AnswerCallAsync(again);
        await WaitUntilAsync(() => stt.Participants.Count == 2, "speech to text connects for the second call");
        await again.HangUpAsync();
        await answeringAgain.WaitAsync(Wait);
        var first = stt.Participants.First();
        await WaitUntilAsync(() => first.Disposals == 1, "the session is disposed although a step before hangs");
        Assert.False(provider.VoiceActivity.First().Disposed);

        stt.Closes.SetResult();
        await WaitUntilAsync(() => provider.VoiceActivity.First().Disposed, "the clients are released once the session has closed");
        Assert.Equal((hangs is "connect" ? 0 : 1, 1), (first.Stops, first.Disposals));
    }

    [Fact]
    public async Task TheRuntimeStops_WhileASpeechToTextSessionNeverCloses()
    {
        var provider = new VoiceFakeProvider();
        var runtime = await BuildAsync(provider, Agent(new ScriptedChatClient()));
        var call = new LiveCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");
        provider.SpeechToText.Hangs = "dispose";
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task BargeIn_CutsThePlayback_StoresWhatWasHeard_AndTheCallersTurnFollows()
    {
        var provider = new VoiceFakeProvider();
        var story = string.Join(' ', Enumerable.Repeat("Once upon a time there was a long story that kept going.", 8));
        var chat = new ScriptedChatClient { Reply = story };
        await using var runtime = await BuildAsync(provider, Agent(chat));
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;

        provider.SpeechToText.Lines.Enqueue("Tell me a story.");
        await call.SpeakAsync(Speech, voice: true);
        await call.SpeakAsync(Pause, voice: false);
        // About 4.6 s of reply; let some of it play.
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(800), "the story plays");
        var tracker = channel.Context.GetCapability<IPlaybackTracker>()!;
        var playing = tracker.PlayingMessageId;
        Assert.NotNull(playing);

        // The caller talks over it for longer than BargeIn.MinSpeech.
        provider.SpeechToText.Lines.Enqueue("Stop please.");
        await call.SpeakAsync(Speech, voice: true);
        await WaitUntilAsync(() => tracker.TryGetHeard(playing, out _), "the speech is cut");
        Assert.True(tracker.TryGetHeard(playing, out var heard));
        Assert.False(heard.Complete);
        var received = call.Sink.Received;
        await call.SpeakAsync(Pause, voice: false);

        // History keeps what the caller heard, a start of the story, and the caller's turn follows.
        await WaitUntilAsync(() => AssistantText(runtime, thread, playing) is { } text && text != story, "the reply becomes what was heard");
        var stored = AssistantText(runtime, thread, playing)!;
        Assert.StartsWith(stored, story);
        Assert.Equal(heard.Text, stored);
        await WaitUntilAsync(() => chat.Requests.Count == 2, "the caller's turn reaches the agent");
        Assert.Equal("Stop please.", chat.Requests.Last().Last(message => message.Role == ChatRole.User).Text);
        // The caller's turn waited for the heard text: the model reads what the caller heard.
        Assert.Contains(chat.Requests.Last(), message => message.Role == ChatRole.Assistant && message.Text == heard.Text);
        Assert.True(received < TimeSpan.FromSeconds(4), $"the story played {received} before the cut");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        var ended = Assert.Single((await Journal(runtime, thread)).OfType<CallEndedEvent>());
        Assert.True(ended.Interruptions >= 1);
        Assert.Equal(2, ended.CallerTurns);
    }

    [Fact]
    public async Task ARealtimeAgent_IsHeardAndSpokenByItsModel_WithNoSpeechToTextLegAndNoOutboundSpeech()
    {
        var provider = new VoiceFakeProvider();
        var model = new RealtimeCallLegTests.ScriptedRealtimeClient();
        model.Respond(
            RealtimeCallLegTests.Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "It is noon."),
            RealtimeCallLegTests.Output(RealtimeServerMessageType.OutputAudioDelta, audio: new byte[24_000 / 5 * 2]),
            RealtimeCallLegTests.Output(RealtimeServerMessageType.OutputAudioDone),
            RealtimeCallLegTests.Output(RealtimeServerMessageType.OutputAudioTranscriptionDone),
            RealtimeCallLegTests.ResponseDone());
        var config = Agent(new ScriptedChatClient()).WithTransport(AgentModelTransportMode.Realtime);
        config.Clients = config.Clients with { Realtime = new RealtimeClientSettings
        {
            Override = ClientOverride<IRealtimeClient>.Borrow(model, "test", "local", "test.realtime")
        } };
        await using var runtime = await BuildAsync(provider, config);
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out var open) &&
            open.Context.GetCapability<RealtimeCallSession>() is not null, "the call adds its realtime session");
        await call.SpeakAsync(Speech, voice: true);
        await call.SpeakAsync(Pause, voice: false);

        var session = await WaitForAsync(() => model.Sessions.SingleOrDefault(), "the realtime session opens");
        await WaitUntilAsync(() => session.Sent.OfType<CreateResponseRealtimeClientMessage>().Any(), "the turn is committed");
        Assert.True(session.Sent.OfType<InputAudioBufferAppendRealtimeClientMessage>().Any());
        Assert.Single(session.Sent.OfType<InputAudioBufferCommitRealtimeClientMessage>());
        // The model's 200 ms of speech play on the call.
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(180), "the model's speech plays");

        Assert.Empty(provider.SpeechToText.Participants);
        Assert.Empty(provider.TextToSpeech.Streamed);
        Assert.Empty(provider.TextToSpeech.Whole);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        Assert.True(session.Disposed);
        Assert.True(provider.VoiceActivity.Single().Disposed);
    }

    [Fact]
    public async Task WithNoSpeechToText_TheCallStaysUp_IsNotHeard_SaysSo_AndStillSpeaks()
    {
        var provider = new VoiceFakeProvider();
        var chat = new ScriptedChatClient();
        var config = Agent(chat);
        config.Clients = config.Clients with { SpeechToText = new SpeechToTextClientSettings() };
        await using var runtime = await BuildAsync(provider, config);
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => runtime.Channels.TryGet(new ChannelKey("call", Caller), out _), "the call's channel opens");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;
        await WaitUntilAsync(
            () => Journal(runtime, thread).GetAwaiter().GetResult().OfType<UserAudioTranscriptFailedEvent>().Any(),
            "the call says it is not heard");
        var failed = (await Journal(runtime, thread)).OfType<UserAudioTranscriptFailedEvent>().Single();
        Assert.Equal("stt.not_configured", failed.ErrorCode);

        await call.SpeakAsync(Speech, voice: true);
        await call.SpeakAsync(Pause, voice: false);
        await channel.SayAsync("Goodbye for now.");
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(100), "the call still speaks");

        Assert.False(answering.IsCompleted);
        Assert.Empty(chat.Requests);
        Assert.Empty(provider.SpeechToText.Participants);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task AnInterruptedGreeting_IsStoredAsHeard()
    {
        var provider = new VoiceFakeProvider();
        var greeting = string.Join(' ', Enumerable.Repeat("Thanks for calling Acme, we are glad you called today.", 8));
        var chat = new ScriptedChatClient { Reply = "How can I help?" };
        await using var runtime = await BuildAsync(provider, Agent(chat).WithVoice(voice => voice with { Greeting = greeting }));
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => provider.SpeechToText.Participants.Count == 1, "speech to text connects");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;
        // About 4.4 s of greeting; let some of it play.
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(800), "the greeting plays");
        var tracker = channel.Context.GetCapability<IPlaybackTracker>()!;
        var playing = tracker.PlayingMessageId;
        Assert.NotNull(playing);
        Assert.Equal(greeting, AssistantText(runtime, thread, playing));

        // The caller talks over the greeting.
        provider.SpeechToText.Lines.Enqueue("I need help with my bill.");
        await call.SpeakAsync(Speech, voice: true);
        await call.SpeakAsync(Pause, voice: false);

        await WaitUntilAsync(() => AssistantText(runtime, thread, playing) is { } text && text != greeting, "the greeting becomes what was heard");
        var stored = AssistantText(runtime, thread, playing)!;
        Assert.True(tracker.TryGetHeard(playing, out var heard));
        Assert.Equal(heard.Text, stored);
        Assert.StartsWith(stored, greeting);
        Assert.NotEmpty(stored);
        await WaitUntilAsync(() => chat.Requests.Count == 1, "the caller's turn reaches the agent");
        Assert.Contains(chat.Requests.Single(), message => message.Role == ChatRole.Assistant && message.Text == stored);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task ARealtimeAgent_WithTextToSpeech_SpeaksTheGreeting_BeforeTheCallerSpeaks()
    {
        var provider = new VoiceFakeProvider();
        var model = new RealtimeCallLegTests.ScriptedRealtimeClient();
        var config = Agent(new ScriptedChatClient())
            .WithTransport(AgentModelTransportMode.Realtime)
            .WithVoice(voice => voice with { Greeting = "Hello from the realtime agent." });
        config.Clients = config.Clients with { Realtime = new RealtimeClientSettings
        {
            Override = ClientOverride<IRealtimeClient>.Borrow(model, "test", "local", "test.realtime")
        } };
        await using var runtime = await BuildAsync(provider, config);
        var call = new LiveCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(
            () => provider.TextToSpeech.Streamed.Concat(provider.TextToSpeech.Whole).Any(text => text.Contains("realtime agent", StringComparison.Ordinal)),
            "the greeting is synthesized with the agent's text to speech");
        // 10 ms a character: the greeting's ~300 ms play on the call, with no model turn.
        await WaitUntilAsync(() => call.Sink.Received >= TimeSpan.FromMilliseconds(250), "the greeting plays");
        Assert.Empty(model.Sessions);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task ReadAloudAlways_AttachesTheRepliesAudio_OutsideACall()
    {
        var provider = new VoiceFakeProvider();
        var chat = new ScriptedChatClient { Reply = "It is **noon**." };
        var store = new InMemoryContentStore();
        await using var runtime = await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, Agent(chat).WithVoice(voice => voice with { ReadAloud = ReadAloudMode.Always }), isDefault: true)
            .WithContentStore(store)
            .AddVoice()
            .BuildAsync();
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.RunAsync("What time is it?", thread.SessionId, thread.ThreadId);

        var journal = await Journal(runtime, thread);
        var captured = Assert.Single(journal.OfType<SpeechOutputArtifactCapturedEvent>());
        Assert.Null(captured.CallId);
        Assert.Equal("audio/wav", captured.MediaType);
        Assert.Equal("It is **noon**.", AssistantText(runtime, thread, captured.MessageId));
        // Markdown is stripped before speaking, as on a call: 10 ms a character of "It is noon.".
        Assert.Equal(TimeSpan.FromMilliseconds(110), captured.Duration);
        var audio = await store.ReadBytesAsync(new ContentAddress(ContentScope.Create(thread.SessionId), captured.ContentId));
        Assert.NotNull(audio);
        Assert.Equal("RIFF"u8.ToArray(), audio[..4]);
        Assert.Equal(44 + 24_000 * 2 * 110 / 1000, audio.Length);
    }

    [Theory]
    [InlineData(ReadAloudMode.Off, null)]
    [InlineData(ReadAloudMode.WhenInputWasAudio, null)]
    [InlineData(ReadAloudMode.Off, ReadAloudMode.Always)]
    public async Task ReadAloud_FollowsTheModeAndTheRunsOverride(ReadAloudMode agentMode, ReadAloudMode? runMode)
    {
        var provider = new VoiceFakeProvider();
        var chat = new ScriptedChatClient { Reply = "Hello." };
        await using var runtime = await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, Agent(chat).WithVoice(voice => voice with { ReadAloud = agentMode }), isDefault: true)
            .AddVoice()
            .BuildAsync();
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.RunAsync(
            "Hi", thread.SessionId, thread.ThreadId,
            runConfig: runMode is null ? null : new AgentRunConfig { Voice = new VoiceSettings { ReadAloud = runMode.Value } });

        var captured = (await Journal(runtime, thread)).OfType<SpeechOutputArtifactCapturedEvent>().ToArray();
        Assert.Equal(runMode is ReadAloudMode.Always ? 1 : 0, captured.Length);
    }

    [Fact]
    public async Task ReadAloud_WhenInputWasAudio_ReadsTheAnswerToAnUploadedFileTheAgentTranscribed()
    {
        var provider = new VoiceFakeProvider();
        var chat = new ScriptedChatClient { Reply = "Hello." };
        await using var runtime = await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, Agent(chat).WithVoice(voice => voice with
            {
                ReadAloud = ReadAloudMode.WhenInputWasAudio,
                Uploads = new VoiceUploadsSettings { Handling = UploadedAudioHandling.Transcribe }
            }), isDefault: true)
            .AddVoice()
            .BuildAsync();
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.RunAsync(new UserMessagesInputEvent
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            Messages = [new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3, 4 }, "audio/mpeg")])]
        });

        Assert.Single((await Journal(runtime, thread)).OfType<SpeechOutputArtifactCapturedEvent>());
    }

    private static AgentConfig Agent(IChatClient chat)
    {
        var config = new AgentConfig { Name = AgentId }.WithChatClient(chat);
        var provider = new ProviderReference { Key = VoiceFakeProvider.Key };
        config.Clients = config.Clients with { SpeechToText = new SpeechToTextClientSettings { Provider = provider, ModelName = "stt-model" } };
        config.Clients = config.Clients with { TextToSpeech = new TextToSpeechClientSettings { Provider = provider, ModelName = "tts-model" } };
        config.Clients = config.Clients with { VoiceActivity = new VoiceActivityClientSettings { Provider = provider } };
        config.Clients = config.Clients with { EndOfTurn = new EndOfTurnClientSettings { Provider = provider } };
        return config;
    }

    private static async Task<AgentRuntime> BuildAsync(VoiceFakeProvider provider, AgentConfig config) =>
        await new AgentRuntimeBuilder(VoiceFakeProvider.Composition(provider))
            .AddAgent(AgentId, config, isDefault: true)
            .AddVoice()
            .BuildAsync();

    private static async Task<IReadOnlyList<AgentEvent>> Journal(AgentRuntime runtime, ThreadKey thread) =>
        await runtime.SessionStore.CollectThreadEventsAsync(thread.SessionId, thread.ThreadId, CancellationToken.None)
        ?? [];

    private static string? AssistantText(AgentRuntime runtime, ThreadKey thread, string messageId) =>
        runtime.SessionStore
            .ProjectThreadAsync(thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult()?
            .Messages.FirstOrDefault(message => message.MessageId == messageId)?.Text;

    private static async Task<T> WaitForAsync<T>(Func<T?> value, string because) where T : class
    {
        T? found = null;
        await WaitUntilAsync(() => (found = value()) is not null, because);
        return found!;
    }
}

/// <summary>A connected call the test speaks into; its outbound audio goes to a sink that takes it as played.</summary>
internal sealed class LiveCall : Call
{
    private readonly CallAudioRoute voice;
    private static readonly AudioFormat Pcm16k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16000, ChannelCount = 1 };
    private const int FrameSamples = 320;
    private long _spoken;

    public LiveCall(string from)
        : base(
            "call-" + Guid.NewGuid().ToString("N"),
            CallDirection.Inbound,
            new CallIdentity("test", new CallParty { Number = from }, new CallParty { Number = "+10000000000" }),
            new LiveCallOptions { Audio = new CallAudioOptions { InboundFrameCapacity = 10_000 } })
    {
        voice = SupportAudio(Audio);
        voice.CreateEndpoints(Pcm16k, canReceive: true, canSend: true);
        voice.AttachOutbound(Sink);
        voice.OpenOutbound();
        SetConnected();
    }

    public RecordingAudioSink Sink { get; } = new(Pcm16k);

    public override CallStatistics Statistics => default;

    /// <summary>Speaks (a loud tone) or stays quiet for <paramref name="duration"/>, faster than real time.</summary>
    public async Task SpeakAsync(TimeSpan duration, bool voice)
    {
        var frames = (int)(duration.Ticks / TimeSpan.FromMilliseconds(20).Ticks);
        for (var i = 0; i < frames; i++)
        {
            var pcm = voice ? TestAudio.Sine(16_000, 1, FrameSamples, 300, 0.3, offset: _spoken) : new byte[FrameSamples * 2];
            _spoken += FrameSamples;
            Assert.True(this.voice.InboundSink!.TryWrite(new AudioFrameView(pcm, Pcm16k, FrameSamples)), "the call took the frame");
            if (i % 5 == 4)
                await Task.Delay(2);
        }
    }

    protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;

    private sealed record LiveCallOptions : CallOptions;
}

/// <summary>Takes the call's outbound audio and counts how much arrived.</summary>
internal sealed class RecordingAudioSink(AudioFormat format) : IAudioSink
{
    private long _ticks;

    public TimeSpan Received => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    public AudioFormat? PreferredFormat => format;

    public AudioSinkState State => AudioSinkState.Open;

    public bool TryWrite(in AudioFrame frame)
    {
        Interlocked.Add(ref _ticks, frame.Duration.Ticks);
        return true;
    }

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        TryWrite(frame);
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// A "voice-fake" provider of speech to text (streaming, with a scripted transcript per commit), text to speech, voice
/// activity (the energy detector, a component per call) and end of turn (always complete).
/// </summary>
internal sealed class VoiceFakeProvider :
    IProvider,
    IProviderClientFactory<ISpeechToTextClient>,
    IProviderClientFactory<ITextToSpeechClient>,
    IProviderClientFactory<IVoiceActivityDetector>,
    IProviderClientFactory<IEndOfTurnDetector>
{
    public const string Key = "voice-fake";

    private static readonly ProviderClientFamily[] AllFamilies =
    [
        ProviderClientFamily.SpeechToText,
        ProviderClientFamily.TextToSpeech,
        ProviderClientFamily.VoiceActivityDetection,
        ProviderClientFamily.EndOfTurnDetection
    ];

    private int _voiceActivityCreated;

    public FakeStreamingSpeechToText SpeechToText { get; } = new();

    public FakeTextToSpeechClient TextToSpeech { get; } = new() { Provider = Key };

    public ConcurrentQueue<OwnedVoiceActivity> VoiceActivity { get; } = new();

    public int VoiceActivityCreated => Volatile.Read(ref _voiceActivityCreated);

    public static ProviderComposition Composition(VoiceFakeProvider provider) =>
        ProviderComposition.Create([
            new ProviderManifestFragment(
                [new Descriptor()],
                [new ProviderRuntimeFactoryRegistration(Key, ["local"], AllFamilies, () => provider)],
                [],
                [])
        ]);

    public string ProviderKey => Key;

    public string DisplayName => "Voice fake";

    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
        ProviderClientCredentialBinding.ConstructionTime;

    ValueTask<ProviderClientConstruction<ISpeechToTextClient>> IProviderClientFactory<ISpeechToTextClient>.CreateAsync(
        ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
        Create<ISpeechToTextClient>(SpeechToText, null);

    ValueTask<ProviderClientConstruction<ITextToSpeechClient>> IProviderClientFactory<ITextToSpeechClient>.CreateAsync(
        ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
        Create<ITextToSpeechClient>(TextToSpeech, null);

    ValueTask<ProviderClientConstruction<IVoiceActivityDetector>> IProviderClientFactory<IVoiceActivityDetector>.CreateAsync(
        ProviderClientConstructionContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _voiceActivityCreated);
        var component = new OwnedVoiceActivity(TurnDetectors.CreateEnergyVoiceActivity());
        VoiceActivity.Enqueue(component);
        return Create<IVoiceActivityDetector>(component.Detector, component);
    }

    ValueTask<ProviderClientConstruction<IEndOfTurnDetector>> IProviderClientFactory<IEndOfTurnDetector>.CreateAsync(
        ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
        Create<IEndOfTurnDetector>(new CompleteEndOfTurn(), null);

    private static ValueTask<ProviderClientConstruction<TClient>> Create<TClient>(TClient client, IAsyncDisposable? owner)
        where TClient : class =>
        ValueTask.FromResult(new ProviderClientConstruction<TClient>
        {
            Client = client,
            Owner = owner ?? ProviderClientConstructionUtilities.Own()
        });

    public ProviderMetadata GetMetadata() => new()
    {
        ProviderKey = ProviderKey,
        DisplayName = DisplayName,
        Families = Descriptor.FamilyDescriptors
    };

    /// <summary>When set, the text-to-speech configuration is refused with this issue, so the client does not resolve.</summary>
    public ProviderValidationIssue? TextToSpeechIssue { get; init; }

    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
        config.Family == ProviderClientFamily.TextToSpeech && TextToSpeechIssue is { } issue
            ? ProviderValidationResult.Failure(issue)
            : ProviderValidationResult.Success();

    public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() => new HPD.Agent.ErrorHandling.GenericErrorHandler();

    /// <summary>A per-call voice activity component: the client set disposes it when the call releases its clients.</summary>
    internal sealed class OwnedVoiceActivity(IVoiceActivityDetector detector) : IAsyncDisposable
    {
        public IVoiceActivityDetector Detector { get; } = detector;

        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Detector.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CompleteEndOfTurn : IEndOfTurnDetector
    {
        public ValueTask<EndOfTurnResult> DetectAsync(EndOfTurnRequest request, CancellationToken ct) =>
            ValueTask.FromResult(new EndOfTurnResult(1.0));
    }

    private sealed class Descriptor : IProviderDescriptor
    {
        internal static readonly IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> FamilyDescriptors =
            AllFamilies.ToDictionary(family => family, family => new ProviderFamilyDescriptor
            {
                Family = family,
                Lifetime = family == ProviderClientFamily.VoiceActivityDetection
                    ? ProviderFamilyLifetime.StatefulPerAudioSession
                    : ProviderFamilyLifetime.ReusableClient
            });

        public string ProviderKey => Key;
        public string DisplayName => "Voice fake";
        public Uri? DocumentationUri => null;
        public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => FamilyDescriptors;
        public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
            new Dictionary<string, ProviderBackendDescriptor>
            {
                ["local"] = new()
                {
                    BackendKey = "local",
                    IsDefault = true,
                    Families = FamilyDescriptors,
                    Authentication =
                    [
                        new ProviderAuthenticationDescriptor
                        {
                            Kind = ProviderAuthenticationKind.Anonymous,
                            IsDefault = true,
                            SupportedFamilies = AllFamilies.ToHashSet()
                        }
                    ]
                }
            };
        public IReadOnlyList<string> Aliases => [];
    }
}

/// <summary>A streaming speech-to-text client: each commit is answered by the next line of <see cref="Lines"/>.</summary>
internal sealed class FakeStreamingSpeechToText : ISpeechToTextClient, IStreamingSpeechToTextParticipantFactory
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ConcurrentQueue<Participant> Participants { get; } = new();

    /// <summary>How long a session takes to stop.</summary>
    public TimeSpan StopTime { get; set; }

    /// <summary>The step (connect, write, stop or dispose) that does not end before <see cref="Closes"/>, whatever its token says.</summary>
    public string? Hangs { get; set; }

    public TaskCompletionSource Closes { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What each commit's final waits for; null for nothing.</summary>
    public Task? Finals { get; set; }

    /// <summary>Whether the provider finds the end of speech itself: silence after a voice is answered by the next line.</summary>
    public bool EndsAtSilence { get; set; }

    /// <summary>The text so far, given at the first voice.</summary>
    public string? Partial { get; set; }

    /// <summary>How long after the silence that line comes.</summary>
    public TimeSpan LineDelay { get; set; }

    private Task StepAsync(string step) => Hangs == step ? Closes.Task : Task.CompletedTask;

    public StreamingSpeechToTextParticipantConfiguration Configuration { get; } = new()
    {
        ProviderKey = VoiceFakeProvider.Key,
        ModelId = "stt-model",
        Safety = StreamingSpeechToTextContributionSafety.Complete,
        IncludeTimestamps = false
    };

    public ValueTask<IStreamingSpeechToTextParticipant> CreateAsync(CancellationToken cancellationToken = default)
    {
        var participant = new Participant(this);
        Participants.Enqueue(participant);
        return ValueTask.FromResult<IStreamingSpeechToTextParticipant>(participant);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(IStreamingSpeechToTextParticipantFactory) ? this : null;

    public Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SpeechToTextResponse("hello"));

    public IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public void Dispose() { }

    internal sealed class Participant(FakeStreamingSpeechToText owner) : IStreamingSpeechToTextParticipant
    {
        private readonly Pipe.Channel<StreamingSpeechToTextObservation> _observations = Pipe.Channel.CreateUnbounded<StreamingSpeechToTextObservation>();
        private ulong _sequence;
        private ulong _commits;

        private int _stops;
        private int _disposals;
        private bool _voice;

        public bool Disposed { get; private set; }

        public ulong Commits => Volatile.Read(ref _commits);

        public int Stops => Volatile.Read(ref _stops);

        public int Disposals => Volatile.Read(ref _disposals);

        public StreamingSpeechToTextParticipantState State { get; private set; }

        public ulong ProviderSessionEpoch => 1;

        public async ValueTask<StreamingSpeechToTextReady> ConnectAsync(StreamingSpeechToTextConnectRequest request, CancellationToken cancellationToken = default)
        {
            await owner.StepAsync("connect");
            State = StreamingSpeechToTextParticipantState.Ready;
            return new StreamingSpeechToTextReady
            {
                ProviderSessionEpoch = 1,
                ProviderSessionId = "session",
                EffectiveAudioFormat = request.AudioFormat
            };
        }

        public async ValueTask WriteAudioAsync(StreamingSpeechToTextAudioChunk chunk, CancellationToken cancellationToken = default)
        {
            await owner.StepAsync("write");
            var silent = chunk.Payload.Span.IndexOfAnyExcept((byte)0) < 0;
            if (!silent && owner.Partial is { } partial)
            {
                owner.Partial = null;
                _observations.Writer.TryWrite(new StreamingSpeechToTextObservation
                {
                    ProviderSessionEpoch = 1,
                    Sequence = Interlocked.Increment(ref _sequence),
                    Kind = StreamingSpeechToTextObservationKind.PartialTranscript,
                    Text = partial
                });
            }
            if (!owner.EndsAtSilence)
                return;
            if (silent && _voice && owner.Lines.TryDequeue(out var line))
                _ = AnswerLaterAsync(line);
            _voice = !silent;

            async Task AnswerLaterAsync(string text)
            {
                await Task.Delay(owner.LineDelay, CancellationToken.None);
                _observations.Writer.TryWrite(new StreamingSpeechToTextObservation
                {
                    ProviderSessionEpoch = 1,
                    Sequence = Interlocked.Increment(ref _sequence),
                    Kind = StreamingSpeechToTextObservationKind.CommittedTranscript,
                    Text = text
                });
            }
        }

        public ValueTask<StreamingSpeechToTextCommitDispatch> CommitAsync(StreamingSpeechToTextCommitRequest request, CancellationToken cancellationToken = default)
        {
            owner.Lines.TryDequeue(out var line);
            if (owner.Finals is { } finals)
                _ = finals.ContinueWith(_ => Answer(), TaskScheduler.Default);
            else
                Answer();
            void Answer() => _observations.Writer.TryWrite(new StreamingSpeechToTextObservation
            {
                ProviderSessionEpoch = 1,
                Sequence = Interlocked.Increment(ref _sequence),
                Kind = StreamingSpeechToTextObservationKind.CommittedTranscript,
                Text = line ?? string.Empty,
                CommitOperationId = request.OperationId
            });
            return ValueTask.FromResult(new StreamingSpeechToTextCommitDispatch
            {
                OperationId = request.OperationId,
                ProviderSessionEpoch = 1,
                DispatchSequence = Interlocked.Increment(ref _commits)
            });
        }

        public async IAsyncEnumerable<StreamingSpeechToTextObservation> ReadObservationsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var observation in _observations.Reader.ReadAllAsync(cancellationToken))
                yield return observation;
        }

        public ValueTask<StreamingSpeechToTextUpdateDisposition> UpdateAsync(StreamingSpeechToTextUpdateRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(StreamingSpeechToTextUpdateDisposition.Unchanged);

        public async ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _stops);
            await owner.StepAsync("stop");
            await Task.Delay(owner.StopTime, cancellationToken);
            State = StreamingSpeechToTextParticipantState.Stopped;
            _observations.Writer.TryComplete();
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            await owner.StepAsync("dispose");
            Disposed = true;
        }
    }
}
