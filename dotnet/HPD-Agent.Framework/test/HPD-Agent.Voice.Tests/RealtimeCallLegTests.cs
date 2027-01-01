using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.Agent.Channels;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Realtime;
using HPD.Calls;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;
using Pipe = System.Threading.Channels;

namespace HPD.Agent.Voice.Tests;

/// <summary>A call on a realtime agent: one realtime session per call, streamed audio in, live speech out.</summary>
public sealed class RealtimeCallLegTests
{
    private const string Caller = "+15557654321";

    private static readonly AudioFormat Pcm24k = new()
    {
        SampleFormat = AudioSampleFormat.Pcm16,
        SampleRate = 24000,
        ChannelCount = 1
    };

    [Fact]
    public async Task HangingUp_BeforeTheTranscriptArrives_EndsTheCallAtOnce_AndKeepsTheTurnWithoutItsWords()
    {
        // The provider never sends the transcript: the words of a realtime caller's last turn are not known at the hang-up.
        var model = new ScriptedRealtimeClient();
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "It is noon."),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: [1, 0, 2, 0]),
            Output(RealtimeServerMessageType.OutputAudioDone));
        var pipeline = new RealtimePipeline();
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        var thread = (await OpenChannel(runtime, Caller).ResolveAsync(null)).Thread;
        pipeline.Frame([10, 0]);
        await WaitUntilAsync(() => pipeline.Player.Played.Count == 1, "the model's speech plays");

        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(since) < TimeSpan.FromSeconds(4));

        var history = await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
        Assert.Equal(string.Empty, Assert.Single(history!.Messages, static message => message.Role == ChatRole.User).Text);
        Assert.True(Assert.Single(model.Sessions).Disposed);
    }

    [Fact]
    public async Task ACallTurn_StreamsTheCallersAudioInOrder_CommitsIt_AndPlaysTheModelsSpeech_LiveOnly()
    {
        var model = new ScriptedRealtimeClient();
        // The caller's transcript arrives after the reply has started, as it often does.
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "It is noon."),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: [1, 0, 2, 0, 3, 0, 4, 0]),
            Transcript("item-1", "What time is it?"),
            Output(RealtimeServerMessageType.OutputAudioDone),
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDone),
            ResponseDone());
        var pipeline = new RealtimePipeline();
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 3, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(60)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        var channel = OpenChannel(runtime, Caller);
        await WaitUntilAsync(() => channel.Context.GetCapability<RealtimeCallSession>() is not null, "the call adds its session");
        Assert.NotNull(channel.Context.GetCapability<IPlaybackTracker>());

        pipeline.Frame([10, 0, 11, 0]);
        pipeline.Frame([20, 0, 21, 0]);
        pipeline.Frame([30, 0, 31, 0]);
        await WaitUntilAsync(() => pipeline.Player.Played.Count == 1, "the model's speech plays");

        // The caller's audio reached the session in order, then the turn's commit, then the response request.
        var session = Assert.Single(model.Sessions);
        await WaitUntilAsync(() => session.Sent.OfType<CreateResponseRealtimeClientMessage>().Any(), "the response is requested");
        var sent = session.Sent.ToArray();
        Assert.Collection(
            sent,
            message => Assert.Equal([10, 0, 11, 0], Appended(message)),
            message => Assert.Equal([20, 0, 21, 0], Appended(message)),
            message => Assert.Equal([30, 0, 31, 0], Appended(message)),
            message => Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(message),
            message => Assert.IsType<CreateResponseRealtimeClientMessage>(message));
        Assert.False(session.Options!.VoiceActivityDetection!.Enabled);
        Assert.Equal([1, 0, 2, 0, 3, 0, 4, 0], pipeline.Player.Played.Single());

        // The thread has the caller's transcript as the user message and the reply's text; the audio is not journaled.
        var thread = (await channel.ResolveAsync(null)).Thread;
        await WaitUntilAsync(() => AssistantText(runtime, thread) == "It is noon.", "the reply is committed");
        var history = await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
        Assert.Equal([ChatRole.User, ChatRole.Assistant], history!.Messages.Select(message => message.Role));
        var user = history.Messages[0];
        Assert.StartsWith("msg-", user.MessageId);
        Assert.Equal("What time is it?", user.Text);
        var journal = await runtime.SessionStore.CollectThreadEventsAsync(thread.SessionId, thread.ThreadId, CancellationToken.None);
        Assert.Contains(journal!, evt => evt is UserAudioTranscriptCompletedEvent completed &&
            completed.MessageId == user.MessageId && completed.Text == "What time is it?");
        Assert.DoesNotContain(journal!, evt => evt is AssistantAudioDeltaEvent);
        Assert.Equal(1, pipeline.Legs.Single().CallerTurns);

        // The session closes with the call; the next call gets its own.
        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        Assert.True(session.Disposed);
        Assert.Null(channel.Context.GetCapability<RealtimeCallSession>());

        var second = new FakeCall(Caller);
        var answeringSecond = runtime.AnswerCallAsync(second);
        await WaitUntilAsync(() => pipeline.Legs.Count == 2, "the second call's leg starts");
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        model.Respond(ResponseDone());
        pipeline.Frame([40, 0, 41, 0]);
        await WaitUntilAsync(() => model.Sessions.Count == 2, "the second call opens its own session");
        Assert.NotSame(model.Sessions[0], model.Sessions[1]);
        await second.HangUpAsync();
        await answeringSecond.WaitAsync(Wait);
        Assert.True(model.Sessions[1].Disposed);
    }

    [Fact]
    public async Task BargeIn_CancelsTheTurnStillReadingTheResponse()
    {
        var model = new ScriptedRealtimeClient();
        // The response never ends: only cancelling the turn ends it.
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "Hello there my friend"),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: new byte[480]),
            Output(RealtimeServerMessageType.OutputAudioDone));
        var pipeline = new RealtimePipeline();
        pipeline.Player.HoldUntilCleared = true;
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline, CutAtOnce);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => pipeline.Player.Playing, "the reply plays");

        pipeline.Evidence(afterFrames: 2, new TurnEvidence.SpeechStarted(TimeSpan.FromSeconds(1)));
        pipeline.Evidence(afterFrames: 2, new TurnEvidence.Silence(TimeSpan.FromSeconds(1.5), TimeSpan.Zero));
        pipeline.Frame([2, 0]);

        await WaitUntilAsync(() => pipeline.Player.Clears == 1, "barge-in clears the call's audio");
        // The turn was cancelled, so its reply ends in history, cut to what the caller heard.
        await WaitUntilAsync(() => AssistantText(runtime, thread) == "Hello", "the cancelled reply becomes what was heard");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task BargeIn_ClearsTheCallsAudio_AndReplacesTheReplyWithWhatTheCallerHeard()
    {
        var model = new ScriptedRealtimeClient();
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "Hello there my friend"),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: new byte[480]),
            Output(RealtimeServerMessageType.OutputAudioDone),
            ResponseDone());
        var pipeline = new RealtimePipeline();
        pipeline.Player.HoldUntilCleared = true;
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline, CutAtOnce);
        var events = new ConcurrentQueue<AgentEvent>();
        using var watch = runtime.Subscribe<AgentEvent>(events.Enqueue);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => AssistantText(runtime, thread) == "Hello there my friend", "the reply is committed");
        await WaitUntilAsync(() => pipeline.Player.Playing, "the reply plays");

        // The caller speaks over the reply for longer than the minimum.
        pipeline.Evidence(afterFrames: 2, new TurnEvidence.SpeechStarted(TimeSpan.FromSeconds(1)));
        pipeline.Evidence(afterFrames: 2, new TurnEvidence.Silence(TimeSpan.FromSeconds(1.5), TimeSpan.Zero));
        pipeline.Frame([2, 0]);

        await WaitUntilAsync(() => pipeline.Player.Clears == 1, "barge-in clears the call's audio");
        await WaitUntilAsync(() => AssistantText(runtime, thread) == "Hello", "the reply becomes what was heard");
        var tracker = channel.Context.GetCapability<IPlaybackTracker>()!;
        var assistant = (await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None))!
            .Messages.Single(message => message.Role == ChatRole.Assistant);
        Assert.True(tracker.TryGetHeard(assistant.MessageId!, out var heard));
        Assert.False(heard.Complete);
        Assert.Equal("Hello", heard.Text);
        Assert.Equal(1, pipeline.Legs.Single().Interruptions);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        // The call counts the leg's turns and interruptions.
        await WaitUntilAsync(() => events.OfType<CallEndedEvent>().Any(), "the call ends");
        var ended = events.OfType<CallEndedEvent>().Single();
        Assert.Equal(1, ended.CallerTurns);
        Assert.Equal(1, ended.Interruptions);
    }

    [Fact]
    public async Task PausedSpeech_ATurnIsARealInterruption_CutsIt_AndTheHeardTextIsStoredBeforeTheTurn()
    {
        var model = new ScriptedRealtimeClient();
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "Hello there my friend"),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: new byte[480]),
            Output(RealtimeServerMessageType.OutputAudioDone),
            ResponseDone());
        model.Respond(ResponseDone());
        var pipeline = new RealtimePipeline();
        pipeline.Player.HoldUntilCleared = true;
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => AssistantText(runtime, thread) == "Hello there my friend", "the reply is committed");
        await WaitUntilAsync(() => pipeline.Player.Playing, "the reply plays");

        // Speech over the reply pauses it.
        pipeline.Evidence(afterFrames: 2, new TurnEvidence.SpeechStarted(TimeSpan.FromSeconds(1)));
        pipeline.Evidence(afterFrames: 2, new TurnEvidence.Silence(TimeSpan.FromSeconds(1.5), TimeSpan.Zero));
        pipeline.Frame([2, 0]);
        await WaitUntilAsync(() => pipeline.Player.Pauses == 1, "barge-in pauses the speech");
        Assert.Equal(0, pipeline.Player.Clears);

        // The turn that follows is a real interruption.
        pipeline.Evidence(afterFrames: 3, new TurnEvidence.SpeechStopped(TimeSpan.FromSeconds(2)));
        pipeline.Frame([3, 0]);
        await WaitUntilAsync(() => pipeline.Legs.Single().CallerTurns == 2, "the caller's turn is sent");
        Assert.Equal(1, pipeline.Player.Clears);
        Assert.Equal(1, pipeline.Legs.Single().Interruptions);
        IList<ChatMessage> history = [];
        await WaitUntilAsync(() =>
        {
            history = runtime.SessionStore
                .ProjectThreadAsync(thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None)
                .AsTask().GetAwaiter().GetResult()!.Messages;
            return history.Count(m => m.Role == ChatRole.User) == 2;
        }, "the caller's second message is in history");
        var heard = history.ToList().FindIndex(m => m.Role == ChatRole.Assistant);
        Assert.True("Hello" == history[heard].Text, string.Join(" | ", history.Select(m => m.Role + ":" + m.MessageId + ":" + m.Text)));
        Assert.True(history.ToList().FindLastIndex(m => m.Role == ChatRole.User) > heard);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task PausedSpeech_WithNoTurn_ResumesAfterTheTimeoutOfQuiet()
    {
        var model = new ScriptedRealtimeClient();
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "Hello there my friend"),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: new byte[480]),
            Output(RealtimeServerMessageType.OutputAudioDone),
            ResponseDone());
        var time = new ManualTimeProvider();
        var pipeline = new RealtimePipeline { Time = time, DiscardAfterFirst = true };
        pipeline.Player.HoldUntilCleared = true;
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(
            model, pipeline, voice => voice with { BargeIn = voice.BargeIn with { FalseInterruptionTimeout = TimeSpan.FromSeconds(2) } });
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => pipeline.Player.Playing, "the reply plays");

        pipeline.Evidence(afterFrames: 2, new TurnEvidence.SpeechStarted(TimeSpan.FromSeconds(1)));
        pipeline.Evidence(afterFrames: 2, new TurnEvidence.Silence(TimeSpan.FromSeconds(1.5), TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 2, new TurnEvidence.SpeechStopped(TimeSpan.FromSeconds(1.6)));
        pipeline.Frame([2, 0]);
        await WaitUntilAsync(() => pipeline.Player.Pauses == 1, "barge-in pauses the speech");

        await WaitUntilAsync(() => time.PendingTimers == 1, "the leg waits out the quiet");
        time.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromTicks(1));
        await WaitUntilAsync(() => time.PendingTimers == 1, "the leg waits out the rest");
        Assert.Equal(0, pipeline.Player.Resumes);
        time.Advance(TimeSpan.FromTicks(1));
        await WaitUntilAsync(() => pipeline.Player.Resumes == 1, "the speech resumes");
        Assert.Equal(0, pipeline.Player.Clears);
        Assert.Equal(1, pipeline.Legs.Single().CallerTurns);
        Assert.Equal(0, pipeline.Legs.Single().Interruptions);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HangingUp_WhilePausedOrSpeaking_KeepsTheHeardTextInHistory(bool paused)
    {
        var model = new ScriptedRealtimeClient();
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "Hello there my friend"),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: new byte[480]),
            Output(RealtimeServerMessageType.OutputAudioDone),
            ResponseDone());
        var pipeline = new RealtimePipeline();
        pipeline.Player.HoldUntilCleared = true;
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => AssistantText(runtime, thread) == "Hello there my friend", "the reply is committed");
        await WaitUntilAsync(() => pipeline.Player.Holding, "the reply plays");
        if (paused)
        {
            pipeline.Evidence(afterFrames: 2, new TurnEvidence.SpeechStarted(TimeSpan.FromSeconds(1)));
            pipeline.Evidence(afterFrames: 2, new TurnEvidence.Silence(TimeSpan.FromSeconds(1.5), TimeSpan.Zero));
            pipeline.Frame([2, 0]);
            await WaitUntilAsync(() => pipeline.Player.Pauses == 1, "barge-in pauses the speech");
        }

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal("Hello", AssistantText(runtime, thread));
    }

    [Fact]
    public async Task TheRealtimeLeg_IsUsedOnlyWhenTheTransportResolvesToRealtime()
    {
        // A chat agent with a realtime client configured: the call never asks for the realtime leg (D6).
        var model = new ScriptedRealtimeClient();
        var pipeline = new RealtimePipeline();
        var config = new AgentConfig { Name = AgentId }.WithChatClient(new ScriptedChatClient());
        config.Clients = config.Clients with { Realtime = new RealtimeClientSettings
        {
            Override = ClientOverride<IRealtimeClient>.Borrow(model, "test", "local", "test.realtime")
        } };
        await using var runtime = await BuildWithAsync(config, pipeline);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Setups.Count == 1, "the call's pipeline is set up");
        var setup = pipeline.Setups.Single();
        Assert.Equal(AgentModelTransportMode.Chat, setup.Transport);
        Assert.Empty(pipeline.Legs);

        // And the leg itself refuses a call whose transport is not realtime.
        var leg = new RealtimeCallLeg(evidence: null, reducer: null, player: new RecordingPlayer());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            leg.RunAsync(setup, Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, CancellationToken.None));
        Assert.Empty(model.Sessions);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task TheCallersTurn_EndsOnTheReducersClock_OnceTheAudioIsQuiet_AndTheCallCountsIt()
    {
        // The evidence stops once the caller is quiet (the endpointer ends its turn), so the turn must end on the
        // reducer's own deadline: with no end-of-turn score, after IncompleteSilence.
        var model = new ScriptedRealtimeClient();
        model.Respond(ResponseDone());
        var time = new ManualTimeProvider();
        var pipeline = new RealtimePipeline
        {
            Time = time,
            Reducer = voice => new HPD.Agent.Voice.Pipeline.Turns.EndOfTurnReducer(voice.Turn, time, transcribed: false)
        };
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(60)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var events = new ConcurrentQueue<AgentEvent>();
        using var watch = runtime.Subscribe<AgentEvent>(events.Enqueue);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => time.PendingTimers == 1, "the leg waits for the reducer's deadline");
        var leg = pipeline.Legs.Single();
        Assert.Equal(0, leg.CallerTurns);

        time.Advance(new VoiceTurnSettings().IncompleteSilence - TimeSpan.FromTicks(1));
        await WaitUntilAsync(() => time.PendingTimers == 1, "the leg waits out the rest");
        Assert.Equal(0, leg.CallerTurns);
        time.Advance(TimeSpan.FromTicks(1));
        await WaitUntilAsync(() => leg.CallerTurns == 1, "the turn ends on the reducer's clock");
        await WaitUntilAsync(
            () =>
            {
                // The session may open only now.
                lock (model.Sessions)
                    return model.Sessions.Any(session => session.Sent.OfType<CreateResponseRealtimeClientMessage>().Any());
            },
            "the response is requested");

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
        await WaitUntilAsync(() => events.OfType<CallEndedEvent>().Any(), "the call ends");
        Assert.Equal(1, events.OfType<CallEndedEvent>().Single().CallerTurns);
    }

    [Fact]
    public async Task TheCallersTranscript_StreamsAsTheTextSoFar_AndBecomesTheMessagesText()
    {
        var model = new ScriptedRealtimeClient();
        model.Respond(
            InputDelta("item-1", "What "),
            InputDelta("item-1", "time"),
            InputDelta("item-1", " is it?"),
            Transcript("item-1", "What time is it?"),
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "Noon."),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: [1, 0, 2, 0]),
            Output(RealtimeServerMessageType.OutputAudioDone),
            ResponseDone());
        var pipeline = new RealtimePipeline();
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var events = new ConcurrentQueue<AgentEvent>();
        using var watch = runtime.Subscribe<AgentEvent>(events.Enqueue);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        var channel = OpenChannel(runtime, Caller);
        var thread = (await channel.ResolveAsync(null)).Thread;
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => AssistantText(runtime, thread) == "Noon.", "the reply is committed");

        // The session asked the provider to transcribe the caller, though the agent configures no transcription.
        Assert.NotNull(model.Sessions.Single().Options!.TranscriptionOptions);
        var history = await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
        var user = history!.Messages.Single(message => message.Role == ChatRole.User);
        Assert.Equal("What time is it?", user.Text);
        // The same events as a chat call's: the turn's text so far under the user message's id, then the whole text.
        await WaitUntilAsync(() => events.OfType<UserAudioTranscriptCompletedEvent>().Any(), "the transcript completes");
        Assert.Equal(
            ["What", "What time", "What time is it?"],
            events.OfType<UserAudioTranscriptDeltaEvent>().Where(evt => evt.MessageId == user.MessageId).Select(evt => evt.Text.TrimEnd()));
        Assert.Equal("What time is it?", events.OfType<UserAudioTranscriptCompletedEvent>().Single(evt => evt.MessageId == user.MessageId).Text);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task TheAgentsSpeech_HasALiveTranscript_AsItPlays_AsOnAChatCall()
    {
        var model = new ScriptedRealtimeClient();
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "Hello there my friend"),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: new byte[480]),
            Output(RealtimeServerMessageType.OutputAudioDone),
            ResponseDone());
        var played = TimeSpan.Zero;
        var pipeline = new RealtimePipeline { Clock = () => played };
        pipeline.Player.HoldUntilCleared = true;
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var events = new ConcurrentQueue<AgentEvent>();
        using var watch = runtime.Subscribe<AgentEvent>(events.Enqueue);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => pipeline.Player.Holding, "the reply plays");
        Assert.Empty(events.OfType<SpeechOutputProgressEvent>());

        // Half the reply's audio (10 ms) played: the text heard so far, cut back to a word.
        played = TimeSpan.FromMilliseconds(5);
        await WaitUntilAsync(() => events.OfType<SpeechOutputProgressEvent>().Any(), "the transcript follows the audio");
        Assert.Equal("Hello", events.OfType<SpeechOutputProgressEvent>().First().Text);
        played = TimeSpan.FromMilliseconds(10);
        await WaitUntilAsync(
            () => events.OfType<SpeechOutputProgressEvent>().Any(evt => evt.Text == "Hello there my friend"), "the whole reply is heard");
        var started = events.OfType<SpeechOutputStartedEvent>().Single();
        Assert.All(events.OfType<SpeechOutputProgressEvent>(), evt => Assert.Equal(started.MessageId, evt.MessageId));

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task ASpeechThatPlaysToTheEnd_EndsItsTranscriptWithTheWholeText_BeforeItCompletes()
    {
        var model = new ScriptedRealtimeClient();
        model.Respond(
            Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: "It is noon."),
            Output(RealtimeServerMessageType.OutputAudioDelta, audio: [1, 0, 2, 0]),
            Output(RealtimeServerMessageType.OutputAudioDone),
            ResponseDone());
        var pipeline = new RealtimePipeline();
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStarted(TimeSpan.Zero));
        pipeline.Evidence(afterFrames: 1, new TurnEvidence.SpeechStopped(TimeSpan.FromMilliseconds(20)));
        await using var runtime = await BuildRealtimeAsync(model, pipeline);
        var events = new ConcurrentQueue<AgentEvent>();
        using var watch = runtime.Subscribe<AgentEvent>(events.Enqueue);
        var call = new FakeCall(Caller);

        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(() => pipeline.Legs.Count == 1, "the realtime leg starts");
        pipeline.Frame([1, 0]);
        await WaitUntilAsync(() => events.OfType<SpeechOutputCompletedEvent>().Any(), "the reply plays to the end");

        var speech = events.OfType<AgentSpeechOutputEvent>().ToList();
        var progress = Assert.Single(speech.OfType<SpeechOutputProgressEvent>());
        Assert.Equal("It is noon.", progress.Text);
        Assert.True(speech.IndexOf(progress) < speech.FindIndex(evt => evt is SpeechOutputCompletedEvent));

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public void HeardText_IsThePlayedShareOfTheText_CutBackToAWord()
    {
        Assert.Equal("Hello", RealtimeSpeechOutput.HeardOf("Hello there my friend", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)));
        Assert.Equal("Hello there my friend", RealtimeSpeechOutput.HeardOf("Hello there my friend", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2)));
        Assert.Equal(string.Empty, RealtimeSpeechOutput.HeardOf("Hello there", TimeSpan.Zero, TimeSpan.FromSeconds(2)));
    }

    private static VoiceSettings CutAtOnce(VoiceSettings voice) =>
        voice with { BargeIn = voice.BargeIn with { ResumeAfterFalseInterruption = false } };

    private static async Task<AgentRuntime> BuildRealtimeAsync(
        ScriptedRealtimeClient model,
        RealtimePipeline pipeline,
        Func<VoiceSettings, VoiceSettings>? voice = null)
    {
        var config = new AgentConfig { Name = AgentId }.WithTransport(AgentModelTransportMode.Realtime);
        if (voice is not null)
            config = config.WithVoice(voice);
        config.Clients = config.Clients with { Realtime = new RealtimeClientSettings
        {
            Override = ClientOverride<IRealtimeClient>.Borrow(model, "test", "local", "test.realtime")
        } };
        return await BuildWithAsync(config, pipeline);
    }

    private static async Task<AgentRuntime> BuildWithAsync(AgentConfig config, RealtimePipeline pipeline)
    {
        var runtime = await new AgentRuntimeBuilder()
            .AddAgent(AgentId, config, isDefault: true)
            .AddVoice()
            .BuildAsync();
        runtime.GetFeature<VoiceFeature>().Pipeline = pipeline;
        return runtime;
    }

    private static string? AssistantText(AgentRuntime runtime, ThreadKey thread)
    {
        var history = runtime.SessionStore
            .ProjectThreadAsync(thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        return history?.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant)?.Text;
    }

    private static byte[] Appended(RealtimeClientMessage message) =>
        Assert.IsType<InputAudioBufferAppendRealtimeClientMessage>(message).Content.Data.ToArray();

    internal static InputAudioTranscriptionRealtimeServerMessage Transcript(string itemId, string text) =>
        new(RealtimeServerMessageType.InputAudioTranscriptionCompleted) { ItemId = itemId, ContentIndex = 0, Transcription = text };

    internal static InputAudioTranscriptionRealtimeServerMessage InputDelta(string itemId, string text) =>
        new(RealtimeServerMessageType.InputAudioTranscriptionDelta) { ItemId = itemId, ContentIndex = 0, Transcription = text };

    internal static OutputTextAudioRealtimeServerMessage Output(
        RealtimeServerMessageType type,
        string? text = null,
        byte[]? audio = null) =>
        new(type) { ResponseId = "resp", Text = text, Audio = audio is null ? null : Convert.ToBase64String(audio) };

    internal static ResponseCreatedRealtimeServerMessage ResponseDone() =>
        new(RealtimeServerMessageType.ResponseDone) { ResponseId = "resp", Status = RealtimeResponseStatus.Completed };

    /// <summary>
    /// The realtime leg with test parts: the pump forwards the frames the test writes, the evidence source yields the
    /// scripted evidence once it has read the given number of frames, the reducer commits when speech stops, and the
    /// player records what it plays.
    /// </summary>
    internal sealed class RealtimePipeline : IVoicePipeline
    {
        private readonly Pipe.Channel<InboundAudioFrame> _frames = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        private readonly ConcurrentQueue<(int AfterFrames, TurnEvidence Evidence)> _script = new();
        private TimeSpan _position;

        public RecordingPlayer Player { get; } = new();

        /// <summary>The leg's clock, for the false-interruption timeout.</summary>
        public TimeProvider? Time { get; init; }

        /// <summary>Only the first end of speech commits a turn; later ones are discarded (not a turn).</summary>
        public bool DiscardAfterFirst { get; init; }

        /// <summary>The leg's reducer; by default one that commits when speech stops.</summary>
        public Func<VoiceSettings, IEndOfTurnReducer>? Reducer { get; init; }

        /// <summary>The call's playback clock for the agent's live transcript; null: the fake call's.</summary>
        public Func<TimeSpan>? Clock { get; init; }

        /// <summary>How long an answer to a permission request waits for its transcript; null: the leg's default.</summary>
        public TimeSpan? AnswerWait { get; init; }

        public ConcurrentQueue<VoiceCallSetup> Setups { get; } = new();

        public List<RealtimeCallLeg> Legs { get; } = [];

        public void Frame(byte[] pcm)
        {
            var frame = new InboundAudioFrame(pcm, Pcm24k, pcm.Length / 2, _position);
            _position += frame.Duration;
            _frames.Writer.TryWrite(frame);
        }

        public void Evidence(int afterFrames, TurnEvidence evidence) => _script.Enqueue((afterFrames, evidence));

        public ValueTask<IInboundAudioPump?> CreatePumpAsync(VoiceCallSetup call, CancellationToken cancellationToken)
        {
            Setups.Enqueue(call);
            return ValueTask.FromResult<IInboundAudioPump?>(new ForwardingPump(_frames.Reader));
        }

        public ValueTask<ITurnEvidenceSource?> CreateTurnEvidenceAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ITurnEvidenceSource?>(null);

        public ValueTask<IEndOfTurnReducer?> CreateReducerAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IEndOfTurnReducer?>(null);

        public ValueTask<ISpeechToTextLeg?> CreateSpeechToTextAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISpeechToTextLeg?>(null);

        public ValueTask<IOutboundSpeech?> CreateOutboundSpeechAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IOutboundSpeech?>(null);

        public ValueTask<IRealtimeCallLeg?> CreateRealtimeAsync(VoiceCallSetup call, CancellationToken cancellationToken)
        {
            var leg = new RealtimeCallLeg(
                new ScriptedEvidence(_script),
                Reducer?.Invoke(call.Voice) ?? new CommitWhenSpeechStops(DiscardAfterFirst),
                Player,
                timeProvider: Time,
                playbackClock: Clock,
                answerWait: AnswerWait);
            lock (Legs)
                Legs.Add(leg);
            return ValueTask.FromResult<IRealtimeCallLeg?>(leg);
        }
    }

    private sealed class ForwardingPump(Pipe.ChannelReader<InboundAudioFrame> frames) : IInboundAudioPump
    {
        private readonly List<Pipe.Channel<InboundAudioFrame>> _consumers = [];

        public Pipe.ChannelReader<InboundAudioFrame> Subscribe(string consumer, int capacity)
        {
            var channel = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
            _consumers.Add(channel);
            return channel.Reader;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var frame in frames.ReadAllAsync(cancellationToken))
                {
                    foreach (var consumer in _consumers)
                        consumer.Writer.TryWrite(frame);
                }
            }
            finally
            {
                foreach (var consumer in _consumers)
                    consumer.Writer.TryComplete();
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ScriptedEvidence(ConcurrentQueue<(int AfterFrames, TurnEvidence Evidence)> script)
        : ITurnEvidenceSource
    {
        public async IAsyncEnumerable<TurnEvidence> ReadAsync(
            Pipe.ChannelReader<InboundAudioFrame> audio,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var frames = 0;
            await foreach (var frame in audio.ReadAllAsync(cancellationToken))
            {
                frames++;
                while (script.TryPeek(out var next) && next.AfterFrames <= frames)
                {
                    script.TryDequeue(out _);
                    yield return next.Evidence;
                }
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Commits when speech stops; with <paramref name="discardAfterFirst"/>, only the first time, then discards.</summary>
    private sealed class CommitWhenSpeechStops(bool discardAfterFirst = false) : IEndOfTurnReducer
    {
        private int _stops;

        public EndOfTurnDecision Reduce(TurnEvidence evidence) =>
            evidence is not TurnEvidence.SpeechStopped ? EndOfTurnDecision.Wait
            : Interlocked.Increment(ref _stops) > 1 && discardAfterFirst ? EndOfTurnDecision.Discard
            : EndOfTurnDecision.Commit;

        public void Reset() { }
    }

    /// <summary>
    /// A realtime model: a new session per call; each response request gets the next scripted response, and each commit
    /// what <see cref="OnCommit"/> scripts for its number (1 for the session's first commit).
    /// </summary>
    internal sealed class ScriptedRealtimeClient : IRealtimeClient
    {
        private readonly ConcurrentQueue<RealtimeServerMessage[]> _responses = new();

        public List<ScriptedRealtimeSession> Sessions { get; } = [];

        public void Respond(params RealtimeServerMessage[] messages) => _responses.Enqueue(messages);

        /// <summary>What the provider sends after the session's n-th commit (its user item and transcript).</summary>
        public Func<int, RealtimeServerMessage[]>? OnCommit { get; set; }

        /// <summary>Whether the provider acknowledges a delete (<c>conversation.item.deleted</c>); otherwise it ignores it.</summary>
        public bool AcknowledgeDeletes { get; set; }

        /// <summary>
        /// Whether, with no scripted response left, the provider answers like a model: <c>Answer to: </c> and the last user
        /// text of the response's context, which is the session's conversation, or only the request's input items when
        /// it has some (as OpenAI's <c>response.input</c> does).
        /// </summary>
        public bool AnswersTheConversation { get; set; }

        public Task<IRealtimeClientSession> CreateSessionAsync(
            RealtimeSessionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var session = new ScriptedRealtimeSession(_responses)
            {
                Options = options, OnCommit = OnCommit, AcknowledgeDeletes = AcknowledgeDeletes, AnswersTheConversation = AnswersTheConversation
            };
            lock (Sessions)
                Sessions.Add(session);
            return Task.FromResult<IRealtimeClientSession>(session);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    internal sealed class ScriptedRealtimeSession(ConcurrentQueue<RealtimeServerMessage[]> responses) : IRealtimeClientSession
    {
        private readonly Pipe.Channel<RealtimeServerMessage> _server = Pipe.Channel.CreateUnbounded<RealtimeServerMessage>();

        public RealtimeSessionOptions? Options { get; init; }

        public ConcurrentQueue<RealtimeClientMessage> Sent { get; } = new();

        public bool Disposed { get; private set; }

        public Func<int, RealtimeServerMessage[]>? OnCommit { get; init; }

        public bool AcknowledgeDeletes { get; init; }

        public bool AnswersTheConversation { get; init; }

        /// <summary>The session's conversation as the model sees it: role and text, in order.</summary>
        public List<(ChatRole Role, string Text)> Conversation { get; } = [];

        private int _commits;

        /// <summary>The provider sends <paramref name="messages"/> now.</summary>
        public void Push(params RealtimeServerMessage[] messages)
        {
            foreach (var item in messages)
                _server.Writer.TryWrite(item);
        }

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Sent.Enqueue(message);
            // Like OpenAI, which refuses item IDs over 32 characters (string_above_max_length) and creates no response.
            if (message is CreateResponseRealtimeClientMessage { Items: { } items } &&
                items.FirstOrDefault(static item => item.Id is { Length: > 32 }) is { } tooLong)
            {
                Push(new ErrorRealtimeServerMessage
                {
                    OriginatingMessageId = message.MessageId,
                    Error = new ErrorContent($"Invalid 'response.input[{items.IndexOf(tooLong)}].id': string too long.")
                });
                return Task.CompletedTask;
            }
            if (message is CreateConversationItemRealtimeClientMessage { Item: { Role: { } role } created } &&
                created.Contents.OfType<TextContent>().FirstOrDefault() is { } said)
            {
                lock (Conversation)
                    Conversation.Add((role, said.Text));
            }
            if (message is CreateResponseRealtimeClientMessage && responses.TryDequeue(out var response))
                Push(response);
            else if (message is CreateResponseRealtimeClientMessage request && AnswersTheConversation)
            {
                List<(ChatRole Role, string Text)> context;
                lock (Conversation)
                    context = request.Items is { Count: > 0 } input
                        ? [.. input.Where(static item => item.Role is not null).Select(static item => (item.Role!.Value, item.Contents.OfType<TextContent>().FirstOrDefault()?.Text ?? ""))]
                        : [.. Conversation];
                var answer = "Answer to: " + context.LastOrDefault(static entry => entry.Role == ChatRole.User).Text;
                lock (Conversation)
                    Conversation.Add((ChatRole.Assistant, answer));
                Push(
                    new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioTranscriptionDelta) { ResponseId = "resp", Text = answer },
                    new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioDelta) { ResponseId = "resp", Audio = Convert.ToBase64String(new byte[] { 1, 0, 2, 0 }) },
                    new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioDone) { ResponseId = "resp" },
                    ResponseDone());
            }
            if (message is InputAudioBufferCommitRealtimeClientMessage)
            {
                // Like a provider, each commit creates a user item: item-1 for the first commit, unless scripted.
                var commit = Interlocked.Increment(ref _commits);
                var heard = OnCommit?.Invoke(commit);
                // The caller's words join the conversation as they are committed (the model hears the audio).
                foreach (var transcript in heard?.OfType<InputAudioTranscriptionRealtimeServerMessage>() ?? [])
                {
                    if (transcript.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted)
                        lock (Conversation)
                            Conversation.Add((ChatRole.User, transcript.Transcription ?? ""));
                }
                Push(heard ??
                    [new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ConversationItemAdded)
                    {
                        Item = new RealtimeConversationItem([], $"item-{commit}", ChatRole.User)
                    }]);
            }
            if (message is DeleteConversationItemRealtimeClientMessage delete && AcknowledgeDeletes)
                Push(new ConversationItemDeletedRealtimeServerMessage(delete.ItemId));
            return Task.CompletedTask;
        }

        public IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(CancellationToken cancellationToken = default) =>
            _server.Reader.ReadAllAsync(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _server.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Records what it plays; optionally keeps playing until cleared (or the call ends), reporting half the audio as played,
/// and a pause at half the audio received so far.
/// </summary>
internal sealed class RecordingPlayer : ISpeechPlayer
{
    private TaskCompletionSource _cleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _clears;
    private int _pauses;
    private int _resumes;
    private volatile bool _playing;
    private long _receivedTicks;

    public int Pauses => Volatile.Read(ref _pauses);

    public int Resumes => Volatile.Read(ref _resumes);

    public volatile bool Paused;

    /// <summary>A held playback has all its audio and waits for the clear.</summary>
    public volatile bool Holding;

    public ValueTask<SpeechPlayerPause> PauseAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _pauses);
        Paused = true;
        return ValueTask.FromResult(new SpeechPlayerPause(TimeSpan.FromTicks(Interlocked.Read(ref _receivedTicks) / 2), _playing));
    }

    public bool Resume()
    {
        if (!Paused)
            return false;
        Paused = false;
        Interlocked.Increment(ref _resumes);
        return true;
    }

    public bool HoldUntilCleared { get; set; }

    public ConcurrentQueue<byte[]> PlayedQueue { get; } = new();

    public List<byte[]> Played => [.. PlayedQueue];

    public int Clears => Volatile.Read(ref _clears);

    public bool Playing => _playing;

    public async Task<AudioPlaybackResult> PlayAsync(IAsyncEnumerable<AudioFrame> audio, CancellationToken cancellationToken)
    {
        _playing = true;
        try
        {
            var bytes = new List<byte>();
            var duration = TimeSpan.Zero;
            Interlocked.Exchange(ref _receivedTicks, 0);
            await foreach (var frame in audio.WithCancellation(cancellationToken))
            {
                bytes.AddRange(frame.Data.ToArray());
                duration += frame.Duration;
                Interlocked.Exchange(ref _receivedTicks, duration.Ticks);
            }

            if (HoldUntilCleared)
            {
                Holding = true;
                try
                {
                    await _cleared.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    PlayedQueue.Enqueue([.. bytes]);
                    return new AudioPlaybackResult(duration / 2, AudioPlaybackOutcome.Canceled);
                }
                PlayedQueue.Enqueue([.. bytes]);
                return new AudioPlaybackResult(duration / 2, AudioPlaybackOutcome.Cleared);
            }

            PlayedQueue.Enqueue([.. bytes]);
            return new AudioPlaybackResult(duration, AudioPlaybackOutcome.Completed);
        }
        finally
        {
            Holding = false;
            _playing = false;
        }
    }

    public ValueTask<AudioPlaybackClear> ClearAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _clears);
        Paused = false;
        _cleared.TrySetResult();
        return ValueTask.FromResult(new AudioPlaybackClear(TimeSpan.Zero, TimeSpan.Zero));
    }
}
