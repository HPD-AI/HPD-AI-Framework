using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Outbound;
using HPD.Agent.Voice.Pipeline.Realtime;
using HPD.Audio.Calls;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

public class OutboundSpeechTests
{
    private const string CallId = "call-1";

    private static OutboundSpeech Speech(
        ISpeechSynthesizer synthesizer,
        ISpeechPlayer player,
        RecordingEvents events,
        Func<TimeSpan>? clock = null,
        VoiceOutputConfig? output = null,
        TimeSpan? progress = null) =>
        new(CallId, events, output ?? new VoiceOutputConfig(), synthesizer, player, clock,
            new OutboundSpeechOptions { ProgressInterval = progress ?? TimeSpan.FromMilliseconds(500) });

    private static Task WaitForAsync(RecordingEvents events, string messageId, string name) =>
        WaitUntilAsync(() => events.Names(messageId).Contains(name), $"{messageId} is {name}");

    // D20 (a): the live transcript is the text spoken so far (Spoken), or the text as the model writes it (Generated);
    // one publishing mechanism, the switch only decides when the text is released.
    [Theory]
    [InlineData(VoiceTranscriptTiming.Spoken)]
    [InlineData(VoiceTranscriptTiming.Generated)]
    public async Task TranscriptTiming_DecidesWhenTheReplysTextIsReleased(VoiceTranscriptTiming timing)
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synthesizer = new ScriptedSynthesizer { Hold = hold };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, new FakePlayer(), events,
            output: new VoiceOutputConfig { TranscriptTiming = timing }, progress: TimeSpan.FromMilliseconds(10));

        await speech.OnOutputAsync(Outputs.Started("m1"), default);
        await speech.OnOutputAsync(Outputs.Delta("m1", "Hello there. How are"), default);
        await WaitUntilAsync(() => !synthesizer.Pieces.IsEmpty, "the first piece is in synthesis");
        await Task.Delay(100);

        // No audio yet: Spoken has shown nothing; Generated has shown what was written.
        var before = events.Of("m1").OfType<SpeechOutputProgressEvent>().Select(p => p.Text).ToList();
        Assert.DoesNotContain(events.Events, e => e is SpeechOutputStartedEvent);
        if (timing == VoiceTranscriptTiming.Spoken)
            Assert.Empty(before);
        else
            Assert.Equal(["Hello there. How are"], before);

        hold.SetResult();
        await speech.OnOutputAsync(Outputs.Completed("m1", "Hello there. How are you?"), default);
        await WaitForAsync(events, "m1", "Completed");

        var names = events.Names("m1");
        var texts = events.Of("m1").OfType<SpeechOutputProgressEvent>().Select(p => p.Text).ToList();
        Assert.Equal("Hello there. How are you?", texts[^1]);
        Assert.Equal("Completed", names[^1]);
        if (timing == VoiceTranscriptTiming.Spoken)
            Assert.True(names.IndexOf("Started") < names.IndexOf("Progress"), string.Join(",", names));
        // Each release only grows the text.
        Assert.All(texts.Zip(texts.Skip(1)), pair => Assert.StartsWith(pair.First, pair.Second));
    }

    [Fact]
    public async Task Milestones_MarkTheFirstPieceAndTheFirstAudio_OfEachMessage()
    {
        var synthesizer = new ScriptedSynthesizer();
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, new FakePlayer(), events);
        var marks = new System.Collections.Concurrent.ConcurrentQueue<(string, SpeechMilestoneKind)>();
        speech.Milestones = mark => marks.Enqueue((mark.MessageId, mark.Kind));

        await Outputs.SayAsync(speech, "m1", "One. ", "Two.");
        await WaitForAsync(events, "m1", "Completed");

        Assert.Equal([("m1", SpeechMilestoneKind.FirstPiece), ("m1", SpeechMilestoneKind.FirstAudio)], marks);
    }

    [Fact]
    public async Task AProviderRefusal_ReachesTheFailedEvent_AsTheProvidersErrorHandlerClassifiesIt()
    {
        // ElevenLabs refusing a library voice on a free plan, as its client throws it.
        var refusal = new HttpRequestException(
            "ElevenLabs API call failed: HTTP 402 (Payment Required). Body: {\"detail\":{\"code\":\"paid_plan_required\"," +
            "\"message\":\"Free users cannot use library voices via the API.\"}}",
            inner: null,
            System.Net.HttpStatusCode.PaymentRequired);
        var client = new FakeTextToSpeechClient { StreamingFailure = refusal, ErrorHandler = new PaidPlanHandler() };
        var events = new RecordingEvents();
        await using var speech = Speech(
            TextToSpeechSynthesizer.Create(client, null, new VoiceOutputConfig(), CallId), new FakePlayer(), events);

        await Outputs.SayAsync(speech, "m1", "Hello there.");
        await WaitForAsync(events, "m1", "Failed");

        var error = events.Of("m1").OfType<SpeechOutputFailedEvent>().Single().Error;
        Assert.Equal("paid_plan_required", error.Code);
        Assert.Equal("Free users cannot use library voices via the API.", error.Message);
        Assert.Equal(402, error.StatusCode);
        Assert.Equal(ErrorCategory.RateLimitTerminal, error.Category);
        Assert.False(error.IsRetryable);
        Assert.Equal("req-1", error.RequestId);
    }

    [Fact]
    public async Task AProviderRefusal_WithoutAnErrorHandler_KeepsItsStatus()
    {
        var refusal = new HttpRequestException("Payment required.", inner: null, System.Net.HttpStatusCode.PaymentRequired);
        var client = new FakeTextToSpeechClient { StreamingFailure = refusal };
        var events = new RecordingEvents();
        await using var speech = Speech(
            TextToSpeechSynthesizer.Create(client, null, new VoiceOutputConfig(), CallId), new FakePlayer(), events);

        await Outputs.SayAsync(speech, "m1", "Hello there.");
        await WaitForAsync(events, "m1", "Failed");

        var error = events.Of("m1").OfType<SpeechOutputFailedEvent>().Single().Error;
        Assert.Equal("tts.synthesis_failed", error.Code);
        Assert.Equal("Payment required.", error.Message);
        Assert.Equal(402, error.StatusCode);
    }

    private sealed class PaidPlanHandler : IProviderErrorHandler
    {
        public ProviderErrorDetails? ParseError(Exception exception) => exception is HttpRequestException http
            ? new ProviderErrorDetails
            {
                StatusCode = (int?)http.StatusCode,
                ErrorCode = "paid_plan_required",
                Message = "Free users cannot use library voices via the API.",
                Category = ErrorCategory.RateLimitTerminal,
                RequestId = "req-1"
            }
            : null;

        public TimeSpan? GetRetryDelay(ProviderErrorDetails details, int attempt, TimeSpan initialDelay, double multiplier, TimeSpan maxDelay) => null;

        public bool RequiresSpecialHandling(ProviderErrorDetails details) => false;
    }

    [Fact]
    public async Task TheSpeechConnection_IsWarmedWhenTheCallOpens()
    {
        var client = new FakeTextToSpeechClient { Warmable = true };
        var output = new VoiceOutputConfig();
        await using var speech = Speech(TextToSpeechSynthesizer.Create(client, null, output, CallId), new FakePlayer(), new RecordingEvents());

        await WaitUntilAsync(() => Volatile.Read(ref client.Warmups) == 1, "the connection is warmed");
        // Used a moment ago: speech starting again does not warm it again.
        speech.KeepWarm();
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref client.Warmups));
    }

    [Fact]
    public async Task Messages_AreSpokenInTheOrderTheyStarted_OnePlaybackAtATime()
    {
        var synthesizer = new ScriptedSynthesizer();
        var player = new FakePlayer();
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await speech.OnOutputAsync(Outputs.Started("m1"), default);
        await speech.OnOutputAsync(Outputs.Delta("m1", "The first reply starts here. "), default);
        await speech.OnOutputAsync(Outputs.Started("m2"), default);
        await speech.OnOutputAsync(Outputs.Delta("m2", "A second message, said with the core SayAsync. "), default);
        Assert.True(speech.IsSpeaking);
        await speech.OnOutputAsync(Outputs.Delta("m1", "And it ends here."), default);
        await speech.OnOutputAsync(Outputs.Completed("m2", "A second message, said with the core SayAsync. "), default);
        await speech.OnOutputAsync(Outputs.Completed("m1", "The first reply starts here. And it ends here."), default);

        await WaitForAsync(events, "m2", "Completed");
        Assert.Equal(
            [
                ("m1", "The first reply starts here."),
                ("m1", "And it ends here."),
                ("m2", "A second message, said with the core SayAsync.")
            ],
            synthesizer.Pieces);
        Assert.Equal(1, player.MaxConcurrent);
        Assert.Equal(
            ["Started:m1", "Completed:m1", "Started:m2", "Completed:m2"],
            events.Events.Where(e => e is not SpeechOutputProgressEvent).Select(e => e.GetType().Name.Replace("SpeechOutput", "").Replace("Event", "") + ":" + (e as SpeechOutputStartedEvent)?.MessageId
                + (e as SpeechOutputCompletedEvent)?.MessageId));
        var completed = events.Of("m1").OfType<SpeechOutputCompletedEvent>().Single();
        Assert.Equal(CallId, completed.CallId);
        Assert.Equal(ScriptedSynthesizer.DurationOf("The first reply starts here.") + ScriptedSynthesizer.DurationOf("And it ends here."), completed.Played);
        await WaitUntilAsync(() => !speech.IsSpeaking, "speech ends");

        Assert.True(speech.Tracker.TryGetHeard("m1", out var heard));
        Assert.Equal(new HeardText("m1", "The first reply starts here. And it ends here.", true, completed.Played), heard);
        Assert.Null(speech.Tracker.PlayingMessageId);
    }

    [Fact]
    public async Task OnlyLiveConversationText_IsSpoken()
    {
        var synthesizer = new ScriptedSynthesizer();
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, new FakePlayer(), events);

        // A subagent's or a workflow node's text arrives as Other; history is not live; a request is not text.
        await speech.OnOutputAsync(Outputs.Other("inner", "A subagent thinks out loud at length."), default);
        await speech.OnOutputAsync(Outputs.Started("old") with { IsLive = false }, default);
        await speech.OnOutputAsync(Outputs.Completed("old", "Something said yesterday, long ago.") with { IsLive = false }, default);
        await speech.OnOutputAsync(Outputs.Request("r1"), default);
        await speech.OnOutputAsync(Outputs.Replaced("unknown", "A replacement of a message never heard here."), default);
        Assert.False(speech.IsSpeaking);

        // A message whose text only arrives whole is spoken whole.
        await speech.OnOutputAsync(Outputs.Completed("said", "Hold on, let me check that for you."), default);
        await WaitForAsync(events, "said", "Completed");

        Assert.Equal([("said", "Hold on, let me check that for you.")], synthesizer.Pieces);
        Assert.Equal(["Started", "Progress", "Completed"], events.Names("said"));
        Assert.Equal(["said"], events.Events.Select(e => e switch
        {
            SpeechOutputStartedEvent s => s.MessageId,
            SpeechOutputProgressEvent p => p.MessageId,
            SpeechOutputCompletedEvent c => c.MessageId,
            _ => "other",
        }).Distinct());
    }

    [Fact]
    public async Task AReplacement_ChangesTheTextNotYetSpoken()
    {
        var synthesizer = new ScriptedSynthesizer { Hold = new TaskCompletionSource() };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, new FakePlayer(), events);

        // m1's first piece is taken and held in synthesis; its second piece and all of m2 and m3 wait.
        await Outputs.SayAsync(speech, "m1", "First sentence is right here. ", "Second one was planned.");
        await Outputs.SayAsync(speech, "m2", "The old answer was wrong and long.");
        await Outputs.SayAsync(speech, "m3", "Alpha sentence is spoken soon. Beta follows.");
        await WaitUntilAsync(() => synthesizer.Pieces.Count == 1, "m1's first piece is taken");

        await speech.OnOutputAsync(Outputs.Replaced("m1", "First sentence is right here. Second one is different."), default);
        await speech.OnOutputAsync(Outputs.Replaced("m2", "The new answer is right here."), default);
        synthesizer.Hold.SetResult();
        await WaitForAsync(events, "m3", "Completed");

        Assert.Equal(
            [
                ("m1", "First sentence is right here."),
                ("m1", "Second one is different."),
                ("m2", "The new answer is right here."),
                ("m3", "Alpha sentence is spoken soon."),
                ("m3", "Beta follows.")
            ],
            synthesizer.Pieces);
        Assert.True(speech.Tracker.TryGetHeard("m1", out var heard));
        Assert.Equal("First sentence is right here. Second one is different.", heard.Text);
    }

    [Fact]
    public async Task AReplacementThatDropsTheSpokenText_DropsTheRest()
    {
        var synthesizer = new ScriptedSynthesizer { Hold = new TaskCompletionSource() };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, new FakePlayer(), events);

        await Outputs.SayAsync(speech, "m1", "Alpha sentence is spoken first. Beta follows.");
        await WaitUntilAsync(() => synthesizer.Pieces.Count == 1, "the first piece is taken");
        await speech.OnOutputAsync(Outputs.Replaced("m1", "Totally different."), default);
        synthesizer.Hold.SetResult();
        await WaitForAsync(events, "m1", "Completed");

        Assert.Equal([("m1", "Alpha sentence is spoken first.")], synthesizer.Pieces);
    }

    [Fact]
    public async Task InterruptAsync_ClearsTheAudio_AndReturnsTheCut_WithTheHeardTextFromWordTimings()
    {
        var synthesizer = new ScriptedSynthesizer { WithWords = true };
        var player = new FakePlayer { HoldUntilCleared = true, PlayedOnClear = TimeSpan.FromMilliseconds(165) };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await Outputs.SayAsync(speech, "m1", "One two three four five six seven eight.");
        await WaitForAsync(events, "m1", "Started");
        Assert.Equal("m1", speech.Tracker.PlayingMessageId);

        var cut = await speech.InterruptAsync(default);

        // "four" (140-180 ms) is half played at 160 ms; "five" (190-230 ms) is not.
        Assert.Equal(new SpeechCut("m1", "One two three four", TimeSpan.FromMilliseconds(165)), cut);
        Assert.Equal(1, player.Clears);
        Assert.Equal(["Started", "Interrupted"], events.Names("m1"));
        var interrupted = events.Of("m1").OfType<SpeechOutputInterruptedEvent>().Single();
        Assert.Equal("One two three four", interrupted.HeardText);
        Assert.Equal(TimeSpan.FromMilliseconds(165), interrupted.Played);
        Assert.True(speech.Tracker.TryGetHeard("m1", out var heard));
        Assert.Equal(new HeardText("m1", "One two three four", false, TimeSpan.FromMilliseconds(165)), heard);
        Assert.Null(speech.Tracker.PlayingMessageId);
        Assert.False(speech.IsSpeaking);
    }

    [Fact]
    public async Task PauseAndResume_HoldTheHeardTextAtThePausePoint_AndAnInterruptWhilePausedCutsThere()
    {
        var synthesizer = new ScriptedSynthesizer { WithWords = true };
        var player = new FakePlayer
        {
            HoldUntilCleared = true,
            PlayedOnPause = TimeSpan.FromMilliseconds(165),
            PlayedOnClear = TimeSpan.FromMilliseconds(165)
        };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);
        Assert.False(await speech.PauseAsync(default)); // nothing speaking
        Assert.False(await speech.ResumeAsync(default));

        await Outputs.SayAsync(speech, "m1", "One two three four five six seven eight.");
        await WaitForAsync(events, "m1", "Started");

        Assert.True(await speech.PauseAsync(default));
        Assert.True(speech.IsPaused);
        Assert.True(speech.IsSpeaking);
        Assert.True(await speech.PauseAsync(default)); // already paused: no second pause
        Assert.Equal(1, player.Pauses);
        var paused = events.Of("m1").OfType<SpeechOutputPausedEvent>().Single();
        Assert.Equal((CallId, TimeSpan.FromMilliseconds(165), "One two three four".Length), (paused.CallId, paused.Played, paused.HeardTextLength));
        // While paused, what was heard stays at the pause point.
        Assert.True(speech.Tracker.TryGetHeard("m1", out var live));
        Assert.Equal("One two three four", live.Text);

        Assert.True(await speech.ResumeAsync(default));
        Assert.False(speech.IsPaused);
        Assert.Equal(1, player.Resumes);
        Assert.Equal(TimeSpan.FromMilliseconds(165), events.Of("m1").OfType<SpeechOutputResumedEvent>().Single().Played);

        Assert.True(await speech.PauseAsync(default));
        var cut = await speech.InterruptAsync(default);
        Assert.Equal(new SpeechCut("m1", "One two three four", TimeSpan.FromMilliseconds(165)), cut);
        Assert.False(speech.IsPaused);
        Assert.Equal(["Started", "Paused", "Resumed", "Paused", "Interrupted"], events.Names("m1"));
    }

    [Fact]
    public async Task TheCallEndingUnderPausedSpeech_LeavesTheCut_ForTheNextInterruptOnce()
    {
        var synthesizer = new ScriptedSynthesizer { WithWords = true };
        var player = new FakePlayer { HoldUntilCleared = true, PlayedOnPause = TimeSpan.FromMilliseconds(165), PlayedOnClear = TimeSpan.FromMilliseconds(165) };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await Outputs.SayAsync(speech, "m1", "One two three four five six seven eight.");
        await WaitForAsync(events, "m1", "Started");
        Assert.True(await speech.PauseAsync(default));
        player.EndCall();
        await WaitForAsync(events, "m1", "Interrupted");
        await WaitUntilAsync(() => !speech.IsSpeaking, "the speech ends");

        Assert.Equal(new SpeechCut("m1", "One two three four", TimeSpan.FromMilliseconds(165)), await speech.InterruptAsync(default));
        Assert.Null(await speech.InterruptAsync(default));
        Assert.Equal(0, player.Clears);
    }

    [Fact]
    public async Task ThroughARealCall_AMessageStartedWhilePaused_WaitsForTheResume_AndPlaysWhole()
    {
        var call = new FakeCall("+15550001111");
        try
        {
            var client = new FakeTextToSpeechClient();
            var events = new RecordingEvents();
            var player = new CallAudioPlayer(call);
            await using var speech = new OutboundSpeech(
                call.Id, events, new VoiceOutputConfig(),
                TextToSpeechSynthesizer.Create(client, null, new VoiceOutputConfig(), call.Id),
                player, () => call.Playback.Played);

            // Paused between messages: the next one is queued, and its playback waits.
            await Outputs.SayAsync(speech, "first", "Hi.");
            await WaitForAsync(events, "first", "Completed");
            await speech.OnOutputAsync(Outputs.Started("second"), default);
            Assert.True(await speech.PauseAsync(default));
            await speech.OnOutputAsync(Outputs.Completed("second", "Hello caller, this is a short test."), default);
            await Task.Delay(TimeSpan.FromMilliseconds(600));
            Assert.DoesNotContain("Completed", events.Names("second"));

            Assert.True(await speech.ResumeAsync(default));
            await WaitForAsync(events, "second", "Completed");
            var played = events.Of("second").OfType<SpeechOutputCompletedEvent>().Single().Played;
            Assert.InRange(played.TotalMilliseconds, 250, 1000);

            // Paused while waiting, a clear ends the waiting playback with nothing played.
            Assert.False((await player.PauseAsync(default)).Playing);
            var waiting = player.PlayAsync(Frames(), default);
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            Assert.False(waiting.IsCompleted);
            await player.ClearAsync(default);
            Assert.Equal(new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Cleared), await waiting.WaitAsync(Wait));
        }
        finally
        {
            await call.HangUpAsync(AudioCallEnd.HungUp, CancellationToken.None);
        }

        static async IAsyncEnumerable<HPD.Audio.Primitives.AudioFrame> Frames()
        {
            await Task.Yield();
            yield return ScriptedSynthesizer.Frame(320);
        }
    }

    [Fact]
    public async Task HeardText_SpansPieces_AndMapsBackToTheMessagesOwnText()
    {
        var synthesizer = new ScriptedSynthesizer { WithWords = true };
        // The first piece (290 ms) played, then 75 ms of the second: "Second" (0-60 ms) is heard, "one" (70-100 ms) is not.
        var player = new FakePlayer { HoldUntilCleared = true, PlayedOnClear = TimeSpan.FromMilliseconds(365) };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await Outputs.SayAsync(speech, "m1", "**First** sentence is right here. *Second* one follows now.");
        await WaitUntilAsync(() => player.Received >= TimeSpan.FromMilliseconds(520), "all the audio is out");

        var cut = await speech.InterruptAsync(default);

        Assert.Equal("**First** sentence is right here. *Second*", cut!.Heard);
    }

    [Fact]
    public async Task HeardText_WithoutWordTimings_IsEstimatedFromSyllables()
    {
        var synthesizer = new ScriptedSynthesizer();
        // 9 syllables in 400 ms: 22.5 a second, so 4.7 by 210 ms; "five" is the fifth syllable, half of it by 4.5.
        var player = new FakePlayer { HoldUntilCleared = true, PlayedOnClear = TimeSpan.FromMilliseconds(210) };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await Outputs.SayAsync(speech, "m1", "One two three four five six seven eight.");
        await WaitUntilAsync(() => player.Received >= TimeSpan.FromMilliseconds(400), "all the audio is out");

        var cut = await speech.InterruptAsync(default);

        Assert.Equal("One two three four five", cut!.Heard);
    }

    [Fact]
    public void TheSyllableEstimate_UsesTheStandardRate_UntilTheAudioIsComplete()
    {
        const string text = "One two three four five six";
        // 3.83 syllables a second: by 1 s, "four" (the fourth) is more than half heard, "five" is not.
        Assert.Equal("One two three four".Length,
            HeardTextEstimator.HeardLength(text, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), complete: false));
        // Complete audio paces the text by its own length: 6 syllables in 3 s, 2 by 1 s.
        Assert.Equal("One two".Length,
            HeardTextEstimator.HeardLength(text, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), complete: true));
        Assert.Equal(text.Length,
            HeardTextEstimator.HeardLength(text, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), complete: true));
        Assert.Equal(0, HeardTextEstimator.HeardLength(text, null, TimeSpan.Zero, TimeSpan.FromSeconds(3), complete: true));
        Assert.Equal([1, 1, 2, 1, 3, 4, 1, 0], new[] { "one", "three", "seven", "eight.", "banana", "2026", "好", "—" }
            .Select(word => HeardTextEstimator.Syllables(word)));
    }

    [Fact]
    public async Task InterruptAsync_DropsQueuedMessages_AndLaterMessagesAreSpoken()
    {
        var synthesizer = new ScriptedSynthesizer();
        var player = new FakePlayer { HoldUntilCleared = true, PlayedOnClear = TimeSpan.FromMilliseconds(50) };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await Outputs.SayAsync(speech, "m1", "The first message is being played.");
        await Outputs.SayAsync(speech, "m2", "The second message waits its turn.");
        await WaitForAsync(events, "m1", "Started");

        var cut = await speech.InterruptAsync(default);
        Assert.Equal("m1", cut!.MessageId);
        Assert.False(speech.IsSpeaking);
        // m1's turn goes on writing; nothing more of it is spoken.
        await speech.OnOutputAsync(Outputs.Delta("m1", " More text after the cut."), default);
        Assert.False(speech.IsSpeaking);

        player.HoldUntilCleared = false;
        await Outputs.SayAsync(speech, "m3", "A new turn after the caller spoke.");
        await WaitForAsync(events, "m3", "Completed");

        Assert.DoesNotContain(synthesizer.Pieces, piece => piece.MessageId == "m2");
        Assert.Empty(events.Of("m2"));
        Assert.Null(await speech.InterruptAsync(default));
        Assert.Equal(1, player.Clears);
    }

    // The first real call: a caller turn cancelled the turn writing "Okay, I'm listening…" just after its text arrived,
    // and the text was still spoken 2 s later, right before the next turn's reply.
    [Fact]
    public async Task CutTurnAsync_DropsTheCancelledTurnsSpeech_AndOtherTurnsGoOn()
    {
        var synthesizer = new ScriptedSynthesizer();
        var player = new FakePlayer { HoldUntilCleared = true, PlayedOnClear = TimeSpan.FromMilliseconds(50) };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await Outputs.SayInTurnAsync(speech, "m1", "turn-1", "An earlier turn's reply is playing.");
        await Outputs.SayInTurnAsync(speech, "m2", "turn-2", "The superseded turn's reply waits.");
        await WaitForAsync(events, "m1", "Started");

        // Turn 2 is cancelled while its message waits behind turn 1's: dropped, and turn 1 plays on.
        Assert.Null(await speech.CutTurnAsync("turn-2", default));
        await speech.OnOutputAsync(Outputs.TurnCancelled("turn-2"), default);
        Assert.Equal(0, player.Clears);
        Assert.True(speech.IsSpeaking);

        // Turn 1 is cancelled while its message plays: cut where the caller is, with what was heard.
        var cut = await speech.CutTurnAsync("turn-1", default);
        Assert.Equal("m1", cut!.MessageId);
        Assert.Equal(1, player.Clears);
        await WaitForAsync(events, "m1", "Interrupted");
        await WaitUntilAsync(() => !speech.IsSpeaking, "nothing is left to speak");
        Assert.DoesNotContain(synthesizer.Pieces, piece => piece.MessageId == "m2");
        Assert.Empty(events.Of("m2"));

        // A later turn speaks.
        player.HoldUntilCleared = false;
        await Outputs.SayInTurnAsync(speech, "m3", "turn-3", "The newer turn's reply is spoken.");
        await WaitForAsync(events, "m3", "Completed");
    }

    [Fact]
    public async Task CutTurnAsync_OfATurnWhoseTextIsStillComing_DropsWhatComesAfter()
    {
        var synthesizer = new ScriptedSynthesizer { Hold = new TaskCompletionSource() };
        var player = new FakePlayer();
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await speech.OnOutputAsync(Outputs.Started("m1", "turn-1"), default);
        await speech.OnOutputAsync(Outputs.Delta("m1", "Okay, I'm listening. This is Sam at Acme Dental. ", "turn-1"), default);
        await WaitUntilAsync(() => !synthesizer.Pieces.IsEmpty, "synthesis starts on the first piece");

        await speech.CutTurnAsync("turn-1", default);
        await speech.OnOutputAsync(Outputs.TurnCancelled("turn-1"), default);
        synthesizer.Hold.TrySetResult();
        await speech.OnOutputAsync(Outputs.Delta("m1", "How can I help?", "turn-1"), default);

        await WaitUntilAsync(() => !speech.IsSpeaking, "the cancelled turn says nothing");
        Assert.DoesNotContain(events.Events, e => e is SpeechOutputStartedEvent);
        Assert.Equal(TimeSpan.Zero, player.Received);
    }

    [Fact]
    public async Task Events_GoStartedProgressThenOneEnd_AndProgressFollowsThePlaybackClock()
    {
        var synthesizer = new ScriptedSynthesizer { WithWords = true };
        var player = new FakePlayer { HoldUntilCleared = true, PlayedOnClear = TimeSpan.FromMilliseconds(200) };
        var events = new RecordingEvents();
        var position = TimeSpan.Zero;
        await using var speech = Speech(synthesizer, player, events, clock: () => position, progress: TimeSpan.FromMilliseconds(10));

        await Outputs.SayAsync(speech, "m1", "One two three four five six seven eight.");
        await WaitForAsync(events, "m1", "Started");
        // "three" (80-130 ms) is half played at 105 ms.
        position = TimeSpan.FromMilliseconds(110);
        await WaitUntilAsync(
            () => events.Of("m1").OfType<SpeechOutputProgressEvent>().Any(p => p.Played == TimeSpan.FromMilliseconds(110)),
            "progress at 110 ms");

        // The tracker answers live while the message plays.
        Assert.True(speech.Tracker.TryGetHeard("m1", out var live));
        Assert.Equal("One two three", live.Text);
        Assert.False(live.Complete);

        await speech.InterruptAsync(default);
        var names = events.Names("m1");
        Assert.Equal("Started", names[0]);
        Assert.Equal("Interrupted", names[^1]);
        Assert.All(names[1..^1], name => Assert.Equal("Progress", name));
        var progress = events.Of("m1").OfType<SpeechOutputProgressEvent>().Last(p => p.Played == TimeSpan.FromMilliseconds(110));
        Assert.Equal("One two three", progress.Text);

        var count = events.Events.Count;
        await Task.Delay(50);
        Assert.Equal(count, events.Events.Count);
    }

    [Fact]
    public async Task ASynthesisFailure_IsReported_AndTheNextMessageIsSpoken()
    {
        var synthesizer = new ScriptedSynthesizer { FailOn = "This sentence will fail to synthesize." };
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, new FakePlayer(), events);

        await Outputs.SayAsync(speech, "m1", "This sentence will fail to synthesize.");
        await Outputs.SayAsync(speech, "m2", "This sentence is spoken afterwards.");
        await WaitForAsync(events, "m2", "Completed");

        Assert.Equal(["Failed"], events.Names("m1"));
        var error = events.Of("m1").OfType<SpeechOutputFailedEvent>().Single().Error;
        Assert.Equal("tts.synthesis_failed", error.Code);
        Assert.Equal("provider down", error.Message);
        Assert.Equal(["Started", "Progress", "Completed"], events.Names("m2"));
    }

    [Fact]
    public async Task TheTurnEnding_EndsAMessageThatNeverCompleted()
    {
        var synthesizer = new ScriptedSynthesizer();
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, new FakePlayer(), events);

        await speech.OnOutputAsync(Outputs.Started("m1"), default);
        await speech.OnOutputAsync(Outputs.Delta("m1", "A reply cut off by a cancelled turn"), default);
        await speech.OnOutputAsync(Outputs.TurnFinished(), default);
        await WaitForAsync(events, "m1", "Completed");

        Assert.Equal([("m1", "A reply cut off by a cancelled turn")], synthesizer.Pieces);
    }

    [Fact]
    public async Task ThroughARealCall_SpeechPlays_AndAnInterruptCutsIt()
    {
        var call = new FakeCall("+15550001111");
        try
        {
            var client = new FakeTextToSpeechClient();
            var events = new RecordingEvents();
            await using var speech = new OutboundSpeech(
                call.Id, events, new VoiceOutputConfig(),
                TextToSpeechSynthesizer.Create(client, null, new VoiceOutputConfig(), call.Id),
                new CallAudioPlayer(call), () => call.Playback.Played);

            await Outputs.SayAsync(speech, "short", "Hello caller, this is a short test.");
            await WaitForAsync(events, "short", "Completed");
            var played = events.Of("short").OfType<SpeechOutputCompletedEvent>().Single().Played;
            Assert.InRange(played.TotalMilliseconds, 250, 1000);

            // About 3 s of speech, cut after half a second.
            var sentence = "This is a much longer reply that keeps going for a while so it can be cut. ";
            await Outputs.SayAsync(speech, "long", string.Concat(Enumerable.Repeat(sentence, 4)));
            await WaitForAsync(events, "long", "Started");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromMilliseconds(500));

            var cut = await speech.InterruptAsync(default);

            // The clear stops the playback at once. A FakeCall has no transport reporting playback, so its playback
            // timeline (and the played time a clear reports) stays at zero: what was heard is then nothing.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"the cut took {clock.Elapsed}");
            Assert.NotNull(cut);
            Assert.Equal("long", cut.MessageId);
            Assert.True(cut.Heard.Length < sentence.Length * 4 - 1);
            Assert.Equal(["Started", "Interrupted"], events.Names("long").Where(n => n != "Progress"));
            Assert.False(speech.IsSpeaking);
        }
        finally
        {
            await call.HangUpAsync(AudioCallEnd.HungUp, CancellationToken.None);
        }
    }

    [Fact]
    public async Task InterruptAsync_StopsSynthesisBeforeClearing_SoNoFrameReachesTheCallAfterTheClear()
    {
        var synthesizer = new EndlessSynthesizer();
        var player = new ClearWatchingPlayer();
        var events = new RecordingEvents();
        await using var speech = Speech(synthesizer, player, events);

        await Outputs.SayAsync(speech, "m1", "This keeps on being spoken for ever and ever.");
        await WaitUntilAsync(() => Volatile.Read(ref player.Frames) > 10, "audio is flowing");

        await speech.InterruptAsync(default);
        await Task.Delay(50);

        Assert.Equal(0, Volatile.Read(ref player.FramesAfterClear));
    }

    /// <summary>Yields frames as fast as it can until cancelled, and says when it stopped.</summary>
    private sealed class EndlessSynthesizer : ISpeechSynthesizer
    {
        public volatile bool Stopped;

        public int SampleRate => ScriptedSynthesizer.Rate;

        public async IAsyncEnumerable<SpeechAudio> SynthesizeAsync(
            string messageId,
            IAsyncEnumerable<SpeechChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var chunk in chunks.WithCancellation(cancellationToken))
                {
                    while (true)
                    {
                        await Task.Yield();
                        if (cancellationToken.IsCancellationRequested)
                            yield break;
                        yield return new SpeechAudio(ScriptedSynthesizer.Frame(320), chunk.Index, chunk.Index);
                    }
                }
            }
            finally
            {
                Stopped = true;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Takes every frame; after a clear it ends the playback but counts any frame still handed to it.</summary>
    private sealed class ClearWatchingPlayer : ISpeechPlayer
    {
        private readonly TaskCompletionSource _cleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Frames;
        public int FramesAfterClear;

        public async Task<AudioPlaybackResult> PlayAsync(IAsyncEnumerable<HPD.Audio.Primitives.AudioFrame> audio, CancellationToken cancellationToken)
        {
            var feeding = Task.Run(async () =>
            {
                await foreach (var frame in audio.WithCancellation(cancellationToken))
                {
                    Interlocked.Increment(ref Frames);
                    if (_cleared.Task.IsCompleted)
                        Interlocked.Increment(ref FramesAfterClear);
                }
            }, CancellationToken.None);
            await Task.WhenAny(_cleared.Task, feeding);
            await feeding;
            return new AudioPlaybackResult(TimeSpan.FromMilliseconds(100), AudioPlaybackOutcome.Cleared);
        }

        public ValueTask<AudioPlaybackClear> ClearAsync(CancellationToken cancellationToken)
        {
            _cleared.TrySetResult();
            return ValueTask.FromResult(new AudioPlaybackClear(TimeSpan.Zero, TimeSpan.Zero));
        }

        public ValueTask<SpeechPlayerPause> PauseAsync(CancellationToken cancellationToken) => ValueTask.FromResult(default(SpeechPlayerPause));

        public bool Resume() => false;
    }
}
