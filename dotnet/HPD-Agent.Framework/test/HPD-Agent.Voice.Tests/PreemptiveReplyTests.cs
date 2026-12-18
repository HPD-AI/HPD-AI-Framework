using System.Collections.Concurrent;
using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.Evidence;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// Decision D20 (b) and (f) through a call: a preemptive reply started on a transcript commit, adopted at the end of the
/// turn when the words match, withdrawn when they change, and the turn's latency event.
/// </summary>
public sealed class PreemptiveReplyTests
{
    private const string Caller = "+15550001111";

    [Fact]
    public async Task AReplyPreparedOnTheCommit_IsAdoptedAtTheEndOfTheTurn_WithoutASecondModelCall()
    {
        var (runtime, pipeline, client, time) = await StartAsync();
        await using var _ = runtime;
        var latencies = new ConcurrentQueue<CallTurnLatencyEvent>();
        using var watch = runtime.Subscribe<CallTurnLatencyEvent>(latencies.Enqueue);
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);

        await EvidenceAsync(pipeline, Started(0));
        await EvidenceAsync(pipeline, Stopped(1.0));
        await TranscriptAsync(pipeline, new CallerTranscript("u1", "I'd like Friday.", true, TimeSpan.Zero, "c1"));
        await WaitUntilAsync(() => client.Requests.Count == 1, "the reply is prepared on the commit");
        // Prepared, not said: nothing is spoken and nothing is recorded before the end of the turn.
        Assert.DoesNotContain(pipeline.Outbound.Outputs, output => output is ChannelOutput.TextDelta or ChannelOutput.TextCompleted);
        Assert.DoesNotContain(await EventsAsync(runtime), e => e is UserMessageEvent or TextMessageEndEvent);

        await EvidenceAsync(pipeline, Score(1.1, 0.9));
        await EvidenceAsync(pipeline, Silent(1.3, since: 1.0));
        await WaitUntilAsync(() => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(), "the agent answers");
        await WaitUntilAsync(() => !latencies.IsEmpty, "the turn's latency is published");

        Assert.Single(client.Requests);
        Assert.Contains(pipeline.Outbound.Outputs, output => output is ChannelOutput.TextCompleted { Text: "Booked." });
        var events = await EventsAsync(runtime);
        Assert.Equal("I'd like Friday.", Assert.Single(events.OfType<UserMessageEvent>()).Text);
        var latency = Assert.Single(latencies);
        Assert.Equal("u1", latency.MessageId);
        Assert.Equal("adopted", latency.Preemptive);
        Assert.Equal(1, latency.PreemptiveAttempts);
        Assert.Single(latency.TranscriptCommits);
        Assert.NotNull(latency.ReplyStarted);
        Assert.True(latency.ReplyStarted <= latency.EndOfTurn);
        Assert.NotNull(latency.FirstText);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task MoreWords_WithdrawThePreparedReply_WhichLeavesNoTrace_AndTheNextCommitPreparesAnother()
    {
        var (runtime, pipeline, client, time) = await StartAsync();
        await using var _ = runtime;
        var latencies = new ConcurrentQueue<CallTurnLatencyEvent>();
        using var watch = runtime.Subscribe<CallTurnLatencyEvent>(latencies.Enqueue);
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);

        await EvidenceAsync(pipeline, Started(0));
        await EvidenceAsync(pipeline, Stopped(1.0));
        await TranscriptAsync(pipeline, new CallerTranscript("u1", "I'd like", true, TimeSpan.Zero, "c1"));
        await WaitUntilAsync(() => client.Requests.Count == 1, "a reply to 'I'd like' is prepared");

        await EvidenceAsync(pipeline, Started(1.5));
        await TranscriptAsync(pipeline, new CallerTranscript("u2", "Friday", false, TimeSpan.Zero));
        await EvidenceAsync(pipeline, Stopped(2.5));
        await TranscriptAsync(pipeline, new CallerTranscript("u2", "Friday.", true, TimeSpan.Zero, "c2"));
        await WaitUntilAsync(() => client.Requests.Count == 2, "a reply to the whole turn is prepared");
        await EvidenceAsync(pipeline, Score(2.6, 0.9));
        await EvidenceAsync(pipeline, Silent(2.8, since: 2.5));
        await WaitUntilAsync(() => pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(), "the agent answers");
        await WaitUntilAsync(() => !latencies.IsEmpty, "the turn's latency is published");

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal("I'd like", client.Requests.First().Last(m => m.Role == ChatRole.User).Text);
        // The withdrawn reply was never said nor recorded: one caller message, one reply, in the journal.
        var events = await EventsAsync(runtime);
        Assert.Equal("I'd like Friday.", Assert.Single(events.OfType<UserMessageEvent>()).Text);
        Assert.Single(events.OfType<TextMessageEndEvent>());
        Assert.Single(pipeline.Outbound.Outputs.OfType<ChannelOutput.TextCompleted>(), output => output.Text == "Booked.");
        var latency = Assert.Single(latencies);
        Assert.Equal("adopted", latency.Preemptive);
        Assert.Equal(2, latency.PreemptiveAttempts);
        Assert.Equal(2, latency.TranscriptCommits.Count);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Fact]
    public async Task WithPreemptiveRepliesOff_TheTurnCallsTheModelAtItsEnd()
    {
        var (runtime, pipeline, client, _) = await StartAsync(new VoicePreemptiveSettings { Enabled = false });
        await using var __ = runtime;
        var latencies = new ConcurrentQueue<CallTurnLatencyEvent>();
        using var watch = runtime.Subscribe<CallTurnLatencyEvent>(latencies.Enqueue);
        var call = new FakeCall(Caller);
        var answering = runtime.AnswerCallAsync(call);

        await EvidenceAsync(pipeline, Started(0));
        await EvidenceAsync(pipeline, Stopped(1.0));
        await TranscriptAsync(pipeline, new CallerTranscript("u1", "I'd like Friday.", true, TimeSpan.Zero, "c1"));
        await Task.Delay(100);
        Assert.Empty(client.Requests);
        await EvidenceAsync(pipeline, Score(1.1, 0.9));
        await EvidenceAsync(pipeline, Silent(1.3, since: 1.0));
        await WaitUntilAsync(() => !latencies.IsEmpty, "the turn's latency is published");

        Assert.Single(client.Requests);
        var latency = Assert.Single(latencies);
        Assert.Equal("none", latency.Preemptive);
        Assert.Equal(0, latency.PreemptiveAttempts);
        Assert.NotNull(latency.ReplyStarted);

        await call.HangUpAsync();
        await answering.WaitAsync(Wait);
    }

    [Theory]
    [InlineData("I'd like Friday.", "i'd like friday", true)]
    [InlineData("I'd like  Friday!", "I'd like, Friday", true)]
    [InlineData("I'd like", "I'd like Friday.", false)]
    [InlineData("Friday", "Thursday", false)]
    public void Transcripts_MatchIgnoringCasePunctuationAndSpacing(string a, string b, bool match) =>
        Assert.Equal(match, PreemptiveReplies.Matches(a, b));

    private static async Task<(AgentRuntime Runtime, ScriptedTurnPipeline Pipeline, ScriptedChatClient Client, ManualTimeProvider Time)> StartAsync(
        VoicePreemptiveSettings? preemptive = null)
    {
        var time = new ManualTimeProvider();
        var turn = new VoiceTurnSettings { Preemptive = preemptive ?? new VoicePreemptiveSettings() };
        var pipeline = new ScriptedTurnPipeline(time, turn, manualCommit: true);
        var client = new ScriptedChatClient { Reply = "Booked." };
        var runtime = await BuildAsync(client, pipeline: pipeline, agentVoice: voice => voice with { Turn = turn });
        runtime.GetFeature<VoiceFeature>().TimeProvider = time;
        return (runtime, pipeline, client, time);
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
