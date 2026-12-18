using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.Evidence;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// What the first real call (chat transport, OpenAI STT and TTS, 2026-12-08) showed: the greeting in the model's history,
/// one transcript line per caller turn, hesitation-only turns, and a superseded turn's speech.
/// </summary>
public sealed class FirstRealCallTests
{
    private const string Caller = "+15550001111";
    private const string Greeting = "Hi, this is Sam at Acme Dental. How can I help?";

    [Fact]
    public async Task TheGreeting_IsInTheModelsHistory_AsTheAssistantsMessage_BeforeTheCallersFirstTurn()
    {
        var pipeline = new FakePipeline();
        var client = new ScriptedChatClient { Reply = "Sure." };
        await using var runtime = await BuildAsync(client, pipeline: pipeline, agentVoice: voice => voice with { Greeting = Greeting });
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        await WaitUntilAsync(
            () => pipeline.Outbound.Outputs.OfType<ChannelOutput.TextCompleted>().Any(text => text.Text == Greeting),
            "the greeting is spoken");

        pipeline.Say("Hey, how's it going?");
        await WaitUntilAsync(() => !client.Requests.IsEmpty, "the caller's turn reaches the model");

        var request = Assert.Single(client.Requests);
        var greeting = Assert.Single(request, message => message.Role == ChatRole.Assistant);
        Assert.Equal(Greeting, greeting.Text);
        var turn = Assert.Single(request, message => message.Role == ChatRole.User);
        Assert.Equal("Hey, how's it going?", turn.Text);
        Assert.True(request.ToList().IndexOf(greeting) < request.ToList().IndexOf(turn));

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    // The call: "Yeah, um" and "And I would like to come on Friday 9 p.m." were two utterances (two message ids) sent as
    // one turn under the first id; the page showed the first line replaced by the turn and the second line again.
    [Fact]
    public async Task ATurnOfTwoUtterances_IsOneTranscript_UnderTheUserMessagesId()
    {
        var time = new ManualTimeProvider();
        var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings(), manualCommit: true);
        var client = new ScriptedChatClient { Reply = "Booked." };
        await using var runtime = await BuildAsync(client, pipeline: pipeline);
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var reducer = pipeline.Reducer;

        await EvidenceAsync(pipeline, Started(0));
        await TranscriptAsync(pipeline, new CallerTranscript("u1", "Yeah, um", false, TimeSpan.Zero));
        await EvidenceAsync(pipeline, Stopped(1.0));
        await TranscriptAsync(pipeline, new CallerTranscript("u1", "Yeah, um", true, TimeSpan.Zero, "c1"));
        await EvidenceAsync(pipeline, Started(1.5));
        await TranscriptAsync(pipeline, new CallerTranscript("u2", "And I would like", false, TimeSpan.Zero));
        await EvidenceAsync(pipeline, Stopped(3.0));
        await TranscriptAsync(pipeline, new CallerTranscript("u2", "And I would like Friday.", true, TimeSpan.Zero, "c2"));
        await EvidenceAsync(pipeline, Score(3.1, 0.9));
        await EvidenceAsync(pipeline, Silent(3.3, since: 3.0));
        await WaitUntilAsync(() => reducer.Commits == 1, "the turn is over");
        await WaitUntilAsync(() => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(), "the agent answers");

        var user = Assert.Single(Assert.Single(client.Requests), message => message.Role == ChatRole.User);
        Assert.Equal("Yeah, um And I would like Friday.", user.Text);

        var events = await EventsAsync(runtime);
        var message = Assert.Single(events.OfType<UserMessageEvent>());
        Assert.Equal("u1", message.MessageId);
        var transcripts = events.Where(e => e is UserAudioTranscriptDeltaEvent or UserAudioTranscriptCompletedEvent).ToList();
        Assert.All(transcripts, e => Assert.Equal("u1", (e as UserAudioTranscriptDeltaEvent)?.MessageId ?? ((UserAudioTranscriptCompletedEvent)e).MessageId));
        var completed = Assert.Single(transcripts.OfType<UserAudioTranscriptCompletedEvent>());
        Assert.Equal(user.Text, completed.Text);
        Assert.Equal(
            ["Yeah, um", "Yeah, um And I would like", "Yeah, um And I would like Friday."],
            transcripts.OfType<UserAudioTranscriptDeltaEvent>().Select(e => e.Text));

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    // The call: "Um," was sent as a turn and answered ("Okay, I'm listening…").
    [Fact]
    public async Task ATurnOfOnlyHesitation_IsNotSent_AndTheNextWordsAreATurnOfTheirOwn()
    {
        var time = new ManualTimeProvider();
        var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings(), manualCommit: true);
        var client = new ScriptedChatClient { Reply = "Sure." };
        await using var runtime = await BuildAsync(client, pipeline: pipeline);
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var reducer = pipeline.Reducer;

        await EvidenceAsync(pipeline, Started(0));
        await EvidenceAsync(pipeline, Stopped(0.5));
        await TranscriptAsync(pipeline, new CallerTranscript("u1", "Um,", true, TimeSpan.Zero, "c1"));
        await EvidenceAsync(pipeline, Score(0.6, 0.9));
        // A hesitation sounds unfinished whatever the score: twice the incomplete silence (3 s).
        Assert.Equal(TimeSpan.FromSeconds(2.9), reducer.DueIn);
        await WaitUntilAsync(() => time.PendingTimers == 1, "the turn loop waits for the reducer's next check");
        time.Advance(TimeSpan.FromSeconds(2.9));
        await WaitUntilAsync(() => reducer.Commits == 1, "the hesitation wait runs out");

        await EvidenceAsync(pipeline, Started(10));
        await EvidenceAsync(pipeline, Stopped(11));
        await TranscriptAsync(pipeline, new CallerTranscript("u2", "I'd like Friday.", true, TimeSpan.Zero, "c2"));
        await EvidenceAsync(pipeline, Score(11.1, 0.9));
        await EvidenceAsync(pipeline, Silent(11.3, since: 11));
        await WaitUntilAsync(() => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(), "the agent answers");

        var request = Assert.Single(client.Requests);
        Assert.Equal("I'd like Friday.", Assert.Single(request, message => message.Role == ChatRole.User).Text);
        var completed = (await EventsAsync(runtime)).OfType<UserAudioTranscriptCompletedEvent>().Select(e => (e.MessageId, e.Text));
        Assert.Equal([("u1", "Um,"), ("u2", "I'd like Friday.")], completed);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public void Hesitations_AreNotWords_ForMinWords_NorTurns()
    {
        Assert.True(Pipeline.Turns.Fillers.IsOnlyFillers("Um,"));
        Assert.True(Pipeline.Turns.Fillers.IsOnlyFillers("Uh... um."));
        Assert.False(Pipeline.Turns.Fillers.IsOnlyFillers("Um, Friday"));
        Assert.False(Pipeline.Turns.Fillers.IsOnlyFillers(""));
        Assert.True(Pipeline.Turns.Fillers.EndsWithFiller("No, never mind. Um,"));
        Assert.False(Pipeline.Turns.Fillers.EndsWithFiller("Um, never mind."));
        Assert.Equal(2, Pipeline.Turns.Fillers.CountContentWords("um uh never mind"));
        Assert.True(Pipeline.Turns.Backchannels.IsBackchannel("Uhh"));
        Assert.True(Pipeline.Turns.Backchannels.IsBackchannel("Mm-hm."));
        Assert.False(Pipeline.Turns.Backchannels.IsBackchannel("Um, wait"));
    }

    private static async Task EvidenceAsync(ScriptedTurnPipeline pipeline, TurnEvidence evidence)
    {
        var seen = pipeline.Reducer.Reduced;
        await pipeline.Evidence.Writer.WriteAsync(evidence);
        await WaitUntilAsync(() => pipeline.Reducer.Reduced > seen, $"the reducer takes {evidence}");
    }

    private static async Task TranscriptAsync(ScriptedTurnPipeline pipeline, CallerTranscript transcript)
    {
        var seen = pipeline.Reducer.Reduced;
        await pipeline.Transcripts.Writer.WriteAsync(transcript);
        await WaitUntilAsync(() => pipeline.Reducer.Reduced > seen, $"the reducer takes '{transcript.Text}'");
    }

    private static async Task<List<AgentEvent>> EventsAsync(AgentRuntime runtime)
    {
        var scope = await runtime.ChannelStore.GetAsync(new ChannelKey("call", Caller));
        Assert.NotNull(scope);
        var firstThreadId = (await runtime.SessionStore.LoadSessionAsync(scope.SessionId))!.FirstThreadId!;
        var events = new List<AgentEvent>();
        await foreach (var batch in runtime.SessionStore.ReadThreadEventsAsync(
                           new ThreadKey(scope.SessionId, firstThreadId), new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            events.AddRange(batch.Events);
        return events;
    }
}
