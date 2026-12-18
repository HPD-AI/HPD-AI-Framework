using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.Evidence;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// The session's turn loop with the real reducer on a test clock: timed checks, interim text sent when the wait for the
/// final runs out, a late final of speech already sent dropped, and commits on end of speech (D16).
/// </summary>
public sealed class TurnLoopTests
{
    private const string Caller = "+15557654321";

    [Fact]
    public async Task WaitRunningOut_SendsTheInterim_AndTheLateFinal_IsDropped()
    {
        var time = new ManualTimeProvider();
        var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings { TranscriptWait = TimeSpan.FromSeconds(3) });
        var client = new ScriptedChatClient { Reply = "Sure" };
        await using var runtime = await BuildAsync(client, pipeline: pipeline);
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var reducer = pipeline.Reducer;

        await EvidenceAsync(Started(0));
        await TranscriptAsync("I want piz", final: false);
        await EvidenceAsync(Stopped(1.0));
        await EvidenceAsync(Silent(2.5, since: 1.0)); // over acoustically; the final is missing: wait until 1.0 + 3 s

        Assert.Equal(TimeSpan.FromSeconds(1.5), reducer.DueIn);
        await WaitUntilAsync(() => time.PendingTimers == 1, "the turn loop waits for the reducer's next check");
        Assert.Empty(client.Requests);
        time.Advance(TimeSpan.FromSeconds(1.5));
        await WaitUntilAsync(() => reducer.Commits == 1, "the wait runs out");
        await WaitUntilAsync(() => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Count() == 1, "the agent answers the interim");
        Assert.Contains(Assert.Single(client.Requests), m => m.Role == ChatRole.User && m.Text == "I want piz");

        // The final of the utterance already sent is dropped (D16): never given to the reducer, never a turn.
        var reduced = reducer.Reduced;
        await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m1", "I want pizza", true, TimeSpan.Zero));
        // The next transcript proves the loop moved past the dropped one.
        await TranscriptAsync("and a coke", final: true, id: "m2");
        Assert.Equal(reduced + 1, reducer.Reduced);
        await WaitUntilAsync(() => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Count() == 2, "the agent answers the next turn");
        var users = client.Requests.Last().Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
        Assert.Equal(["I want piz", "and a coke"], users);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        async Task EvidenceAsync(TurnEvidence evidence)
        {
            var seen = reducer.Reduced;
            await pipeline.Evidence.Writer.WriteAsync(evidence);
            await WaitUntilAsync(() => reducer.Reduced > seen, $"the reducer takes {evidence}");
        }

        async Task TranscriptAsync(string text, bool final, string id = "m1")
        {
            var seen = reducer.Reduced;
            await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript(id, text, final, TimeSpan.Zero));
            await WaitUntilAsync(() => reducer.Reduced > seen, $"the reducer takes '{text}'");
        }
    }

    [Fact]
    public async Task BargeIn_NeedsMinSpeechAndMinWords_AndCutsOncePerStretchOfSpeech()
    {
        var time = new ManualTimeProvider();
        var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings());
        pipeline.Outbound.Speaking = true;
        pipeline.Outbound.Cut = new SpeechCut("not-in-history", "Hel", TimeSpan.FromSeconds(1));
        await using var runtime = await BuildAsync(
            pipeline: pipeline,
            agentVoice: voice => voice with
            {
                BargeIn = voice.BargeIn with { MinSpeech = TimeSpan.FromMilliseconds(300), MinWords = 2, ResumeAfterFalseInterruption = false }
            });
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var reducer = pipeline.Reducer;

        await EvidenceAsync(Started(0));
        await EvidenceAsync(new TurnEvidence.Speaking(S(0.2)));
        await TranscriptAsync("wait stop");
        Assert.Equal(0, pipeline.Outbound.Interrupts); // two words, but 200 ms of speech
        await EvidenceAsync(new TurnEvidence.Speaking(S(0.4)));
        Assert.Equal(1, pipeline.Outbound.Interrupts); // 400 ms and two words

        // Once per stretch of speech; the next stretch needs its own words.
        pipeline.Outbound.Speaking = true;
        await EvidenceAsync(new TurnEvidence.Speaking(S(0.6)));
        await EvidenceAsync(Stopped(0.7));
        await EvidenceAsync(Started(1.0));
        await EvidenceAsync(new TurnEvidence.Speaking(S(1.5)));
        Assert.Equal(1, pipeline.Outbound.Interrupts);
        await TranscriptAsync("no");
        Assert.Equal(1, pipeline.Outbound.Interrupts); // one word
        await TranscriptAsync("no really");
        Assert.Equal(2, pipeline.Outbound.Interrupts);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        async Task EvidenceAsync(TurnEvidence evidence)
        {
            var seen = reducer.Reduced;
            await pipeline.Evidence.Writer.WriteAsync(evidence);
            await WaitUntilAsync(() => reducer.Reduced > seen, $"the reducer takes {evidence}");
        }

        async Task TranscriptAsync(string text)
        {
            var seen = reducer.Reduced;
            await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m1", text, IsFinal: false, TimeSpan.Zero));
            await WaitUntilAsync(() => reducer.Reduced > seen, $"the reducer takes '{text}'");
        }
    }

    [Fact]
    public async Task ManualCommit_CommitsAtEachEndOfSpeech_AndTheTurnWaitsForThatCommitsFinal()
    {
        var time = new ManualTimeProvider();
        var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings(), manualCommit: true);
        var client = new ScriptedChatClient { Reply = "Sure" };
        await using var runtime = await BuildAsync(client, pipeline: pipeline);
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var reducer = pipeline.Reducer;

        // First speech: committed as c1 at its end (not at the end of the turn).
        await EvidenceAsync(Started(0));
        await EvidenceAsync(Stopped(1.0), extra: 1); // the stop and the commit request
        Assert.Equal([(TimeSpan.FromSeconds(1.0), "c1")], pipeline.CommitsRequested);

        // The caller goes on; c1's final arrives meanwhile; the second speech is committed as c2.
        await EvidenceAsync(Started(1.2));
        await TranscriptAsync(new CallerTranscript("m1", "I want", true, TimeSpan.Zero, "c1"));
        await EvidenceAsync(Stopped(2.0), extra: 1);
        await EvidenceAsync(Score(2.2, 0.9));
        await EvidenceAsync(Silent(2.3, since: 2.0));
        Assert.Equal(0, reducer.Commits); // c1's final does not cover the second speech
        Assert.Empty(client.Requests);

        await TranscriptAsync(new CallerTranscript("m2", "a pizza", true, TimeSpan.Zero, "c2"));
        await WaitUntilAsync(() => client.Requests.Count == 1, "c2's final sends the turn");
        Assert.Equal("I want a pizza", Assert.Single(client.Requests.Single(), m => m.Role == ChatRole.User).Text);
        Assert.Equal(["c1", "c2"], pipeline.CommitsRequested.Select(c => c.Id));

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);

        async Task EvidenceAsync(TurnEvidence evidence, int extra = 0)
        {
            var seen = reducer.Reduced;
            await pipeline.Evidence.Writer.WriteAsync(evidence);
            await WaitUntilAsync(() => reducer.Reduced > seen + extra, $"the reducer takes {evidence}");
        }

        async Task TranscriptAsync(CallerTranscript transcript)
        {
            var seen = reducer.Reduced;
            await pipeline.Transcripts.Writer.WriteAsync(transcript);
            await WaitUntilAsync(() => reducer.Reduced > seen, $"the reducer takes '{transcript.Text}'");
        }
    }

    [Fact]
    public async Task ManualCommit_AFinalForACommitAlreadySent_IsDropped()
    {
        var time = new ManualTimeProvider();
        var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings(), manualCommit: true);
        var client = new ScriptedChatClient { Reply = "Sure" };
        await using var runtime = await BuildAsync(client, pipeline: pipeline);
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);
        var reducer = pipeline.Reducer;

        await pipeline.Evidence.Writer.WriteAsync(Started(0));
        await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m1", "I want piz", false, TimeSpan.Zero));
        await WaitUntilAsync(() => reducer.Reduced == 2, "the speech and the interim");
        await pipeline.Evidence.Writer.WriteAsync(Stopped(1.0));
        await pipeline.Evidence.Writer.WriteAsync(Score(1.2, 0.9));
        await pipeline.Evidence.Writer.WriteAsync(Silent(1.3, since: 1.0));
        await WaitUntilAsync(() => reducer.Reduced == 6, "the stop, its commit, the score and the silence");
        await WaitUntilAsync(() => time.PendingTimers == 1, "the turn loop waits for c1's final");
        time.Advance(TimeSpan.FromMilliseconds(700)); // c1's final is late: the interim goes
        await WaitUntilAsync(() => client.Requests.Count == 1, "the interim is sent");

        // c1's final, under a new utterance id: the commit was sent, so it is dropped.
        await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m5", "I want pizza", true, TimeSpan.Zero, "c1"));
        await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m6", "thanks", true, TimeSpan.Zero));
        await WaitUntilAsync(() => client.Requests.Count == 2, "the next turn is sent");
        var users = client.Requests.Last().Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
        Assert.Equal(["I want piz", "thanks"], users);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task AFinalInsideTheWait_SendsTheFinalText_AtOnce()
    {
        var time = new ManualTimeProvider();
        var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings());
        var client = new ScriptedChatClient();
        await using var runtime = await BuildAsync(client, pipeline: pipeline);
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);

        await pipeline.Evidence.Writer.WriteAsync(Started(0));
        await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m7", "what are", false, TimeSpan.Zero));
        await WaitUntilAsync(() => pipeline.Reducer.Reduced == 2, "the reducer takes the speech and the interim");
        await pipeline.Evidence.Writer.WriteAsync(Stopped(1.0));
        await pipeline.Evidence.Writer.WriteAsync(Score(1.2, 0.9));
        await pipeline.Evidence.Writer.WriteAsync(Silent(1.3, since: 1.0));
        await WaitUntilAsync(() => pipeline.Reducer.Reduced == 5, "the turn is over acoustically");
        Assert.Equal(0, pipeline.Reducer.Commits);

        await pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m7", "what are your hours", true, TimeSpan.Zero));
        await WaitUntilAsync(() => client.Requests.Count == 1, "the final sends the turn");
        var user = Assert.Single(client.Requests.Single(), m => m.Role == ChatRole.User);
        Assert.Equal("what are your hours", user.Text);
        Assert.Equal("m7", user.MessageId);
        Assert.Equal(0, pipeline.Reducer.Ticks);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }
}
