using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.Evidence;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// Barge-in on a chat call that pauses first (D18, <see cref="VoiceBargeInSettings.ResumeAfterFalseInterruption"/>): caller
/// speech over the agent pauses it; a turn that is a real interruption cuts it and stores the heard text before the turn;
/// quiet with no turn resumes it; hang-up keeps the heard text. The session's turn loop runs with the real reducer on a
/// test clock.
/// </summary>
public sealed class BargeInPauseTests
{
    private const string Caller = "+15557654321";

    [Fact]
    public async Task AFalseInterruption_Pauses_AndResumesAfterTheTimeoutOfQuiet_WhichSpeechRestarts()
    {
        await using var scene = await Scene.StartAsync(voice => voice with
        {
            BargeIn = voice.BargeIn with { FalseInterruptionTimeout = TimeSpan.FromSeconds(2) }
        });
        var outbound = scene.Pipeline.Outbound;
        outbound.Speaking = true;

        await scene.EvidenceAsync(Started(0));
        await scene.EvidenceAsync(new TurnEvidence.Speaking(S(0.2)));
        Assert.Equal(0, outbound.Pauses); // under MinSpeech (300 ms)
        await scene.EvidenceAsync(new TurnEvidence.Speaking(S(0.4)));
        Assert.Equal(1, outbound.Pauses);
        Assert.True(outbound.Paused);
        await scene.EvidenceAsync(Stopped(0.6));

        // Speech within the timeout starts it over.
        await scene.AdvanceAsync(TimeSpan.FromSeconds(1.5));
        Assert.Equal(0, outbound.Resumes);
        await scene.EvidenceAsync(Started(2.1));
        await scene.EvidenceAsync(Stopped(2.3));
        await scene.AdvanceAsync(TimeSpan.FromSeconds(1.5));
        Assert.Equal(0, outbound.Resumes);

        // The boundary: a tick short of the timeout still paused, at the timeout resumed.
        await scene.AdvanceAsync(TimeSpan.FromSeconds(0.5) - TimeSpan.FromTicks(1));
        Assert.Equal(0, outbound.Resumes);
        scene.Time.Advance(TimeSpan.FromTicks(1));
        await WaitUntilAsync(() => outbound.Resumes == 1, "the speech resumes after 2 s of quiet");
        Assert.False(outbound.Paused);
        Assert.Equal(1, outbound.Pauses); // the second stretch found it paused already
        Assert.Equal(0, outbound.Interrupts);
        Assert.Empty(scene.Client.Requests);
    }

    [Fact]
    public async Task ARealInterruption_CutsThePausedSpeech_AndTheHeardTextIsInHistoryBeforeTheTurn()
    {
        await using var scene = await Scene.StartAsync();
        var messageId = await scene.FirstReplyAsync();
        var outbound = scene.Pipeline.Outbound;
        outbound.Speaking = true;
        outbound.Cut = new SpeechCut(messageId, "Hello", S(0.5));

        await scene.EvidenceAsync(Started(5));
        await scene.EvidenceAsync(new TurnEvidence.Speaking(S(5.4)));
        Assert.Equal(1, outbound.Pauses);
        Assert.Equal(0, outbound.Interrupts);

        await scene.SayAsync("wait a moment", from: 5, to: 6, started: false);
        await WaitUntilAsync(() => scene.Client.Requests.Count == 2, "the caller's turn is sent");

        Assert.Equal(1, outbound.Interrupts);
        Assert.Equal(0, outbound.Resumes);
        var messages = scene.Client.Requests.Last();
        var heard = messages.ToList().FindIndex(m => m.Role == ChatRole.Assistant);
        var turn = messages.ToList().FindLastIndex(m => m.Role == ChatRole.User);
        Assert.Equal("Hello", messages[heard].Text);
        Assert.Equal("wait a moment", messages[turn].Text);
        Assert.True(heard < turn);
    }

    [Fact]
    public async Task TooFewWords_OverTheAgent_NeitherPauseNorSendATurn()
    {
        await using var scene = await Scene.StartAsync(voice => voice with { BargeIn = voice.BargeIn with { MinWords = 2 } });
        var outbound = scene.Pipeline.Outbound;
        outbound.Speaking = true;

        await scene.EvidenceAsync(Started(0));
        await scene.EvidenceAsync(new TurnEvidence.Speaking(S(0.4)));
        await scene.TranscriptAsync("no", final: false);
        Assert.Equal(0, outbound.Pauses);
        await scene.SayAsync("no", from: 0, to: 1, started: false);

        Assert.Equal(0, outbound.Pauses);
        Assert.Equal(0, outbound.Interrupts);
        Assert.Empty(scene.Client.Requests);

        // Two words pause, and a two-word turn is a real interruption.
        await scene.EvidenceAsync(Started(3));
        await scene.TranscriptAsync("no stop", final: false);
        await scene.EvidenceAsync(new TurnEvidence.Speaking(S(3.4)));
        Assert.Equal(1, outbound.Pauses);
        await scene.SayAsync("no stop", from: 3, to: 4, started: false);
        await WaitUntilAsync(() => scene.Client.Requests.Count == 1, "the turn is sent");
        Assert.Equal(1, outbound.Interrupts);
    }

    [Fact]
    public async Task ABackchannel_OverTheAgent_PausesIt_ThenItResumes_AndNoTurnIsSent()
    {
        await using var scene = await Scene.StartAsync();
        var outbound = scene.Pipeline.Outbound;
        outbound.Speaking = true;

        await scene.EvidenceAsync(Started(0));
        await scene.EvidenceAsync(new TurnEvidence.Speaking(S(0.4)));
        Assert.Equal(1, outbound.Pauses);
        await scene.SayAsync("mm-hm", from: 0, to: 0.6, started: false);

        await scene.AdvanceAsync(TimeSpan.FromSeconds(1.9));
        Assert.Equal(0, outbound.Resumes);
        scene.Time.Advance(TimeSpan.FromSeconds(0.1));
        await WaitUntilAsync(() => outbound.Resumes == 1, "the speech resumes");
        Assert.Equal(0, outbound.Interrupts);
        Assert.Empty(scene.Client.Requests);
    }

    [Fact]
    public async Task WithResumeOff_BargeInCutsAtOnce()
    {
        await using var scene = await Scene.StartAsync(voice => voice with
        {
            BargeIn = voice.BargeIn with { ResumeAfterFalseInterruption = false }
        });
        var outbound = scene.Pipeline.Outbound;
        outbound.Speaking = true;

        await scene.EvidenceAsync(Started(0));
        await scene.EvidenceAsync(new TurnEvidence.Speaking(S(0.4)));
        Assert.Equal(0, outbound.Pauses);
        Assert.Equal(1, outbound.Interrupts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HangingUp_WhilePausedOrSpeaking_KeepsTheHeardTextInHistory(bool paused)
    {
        var scene = await Scene.StartAsync();
        await using (scene)
        {
            var messageId = await scene.FirstReplyAsync();
            var outbound = scene.Pipeline.Outbound;
            outbound.Speaking = true;
            outbound.Cut = new SpeechCut(messageId, "Hel", S(0.2));
            var thread = (await OpenChannel(scene.Runtime, Caller).ResolveAsync(null)).Thread;
            if (paused)
            {
                await scene.EvidenceAsync(Started(5));
                await scene.EvidenceAsync(new TurnEvidence.Speaking(S(5.4)));
                Assert.True(outbound.Paused);
            }

            await scene.Call.HangUpAsync();
            await scene.Answering.WaitAsync(Wait);

            Assert.Equal(1, outbound.Interrupts);
            var history = await scene.Runtime.SessionStore.ProjectThreadAsync(
                thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None);
            Assert.Equal("Hel", history!.Messages.Last(m => m.Role == ChatRole.Assistant).Text);
        }
    }

    /// <summary>A chat call on the scripted turn pipeline and a test clock.</summary>
    private sealed class Scene : IAsyncDisposable
    {
        public required ManualTimeProvider Time { get; init; }

        public required ScriptedTurnPipeline Pipeline { get; init; }

        public required ScriptedChatClient Client { get; init; }

        public required AgentRuntime Runtime { get; init; }

        public required FakeCall Call { get; init; }

        public required Task Answering { get; init; }

        public static async Task<Scene> StartAsync(Func<VoiceSettings, VoiceSettings>? voice = null)
        {
            var time = new ManualTimeProvider();
            var pipeline = new ScriptedTurnPipeline(time, new VoiceTurnSettings());
            var client = new ScriptedChatClient { Reply = "Hello there my friend" };
            var runtime = await BuildAsync(client, pipeline: pipeline, agentVoice: voice);
            runtime.GetFeature<VoiceFeature>().TimeProvider = time;
            var call = new FakeCall(Caller);
            var answering = runtime.AnswerCallAsync(call);
            return new Scene { Time = time, Pipeline = pipeline, Client = client, Runtime = runtime, Call = call, Answering = answering };
        }

        /// <summary>A first turn and the agent's reply; returns the reply's message id.</summary>
        public async Task<string> FirstReplyAsync()
        {
            await SayAsync("hi", from: 0, to: 1);
            await WaitUntilAsync(
                () => Pipeline.Outbound.Outputs.OfType<ChannelOutput.TurnFinished>().Any(), "the agent answers the first turn");
            return Pipeline.Outbound.Outputs.OfType<ChannelOutput.TextStarted>().First().MessageId;
        }

        /// <summary>The caller says <paramref name="text"/>: speech, an end that sounds complete, then the final.</summary>
        public async Task SayAsync(string text, double from, double to, bool started = true)
        {
            if (started)
                await EvidenceAsync(Started(from));
            await TranscriptAsync(text, final: false);
            await EvidenceAsync(Stopped(to));
            await EvidenceAsync(Score(to + 0.2, 0.9));
            await EvidenceAsync(Silent(to + 0.3, since: to));
            await TranscriptAsync(text, final: true);
        }

        public async Task EvidenceAsync(TurnEvidence evidence)
        {
            var seen = Pipeline.Reducer.Reduced;
            await Pipeline.Evidence.Writer.WriteAsync(evidence);
            await WaitUntilAsync(() => Pipeline.Reducer.Reduced > seen, $"the reducer takes {evidence}");
        }

        public async Task TranscriptAsync(string text, bool final)
        {
            var seen = Pipeline.Reducer.Reduced;
            await Pipeline.Transcripts.Writer.WriteAsync(new CallerTranscript("m-" + text, text, final, TimeSpan.Zero));
            await WaitUntilAsync(() => Pipeline.Reducer.Reduced > seen, $"the reducer takes '{text}'");
        }

        /// <summary>Moves the clock once the turn loop waits on it, then waits for it to wait again.</summary>
        public async Task AdvanceAsync(TimeSpan by)
        {
            await WaitUntilAsync(() => Time.PendingTimers >= 1, "the turn loop waits on the clock");
            Time.Advance(by);
            await WaitUntilAsync(() => Time.PendingTimers >= 1, "the turn loop waits on the clock again");
        }

        public async ValueTask DisposeAsync()
        {
            if (!Answering.IsCompleted)
            {
                await Call.HangUpAsync();
                await Answering.WaitAsync(Wait);
            }
            await Runtime.DisposeAsync();
        }
    }
}
