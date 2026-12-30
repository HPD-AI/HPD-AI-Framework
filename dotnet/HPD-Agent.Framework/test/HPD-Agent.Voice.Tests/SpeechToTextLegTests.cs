using System.Runtime.CompilerServices;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.SpeechToText;
using HPD.Agent.Voice.Providers;
using HPD.Audio.Primitives;
using Microsoft.Extensions.AI;
using Pipe = System.Threading.Channels;
using Kind = HPD.Agent.Voice.Providers.StreamingSpeechToTextObservationKind;

namespace HPD.Agent.Voice.Tests;

/// <summary>The call's STT leg (tracker item 4) on a fake streaming STT client.</summary>
public sealed class SpeechToTextLegTests
{
    private const int FrameSamples = 320; // 20 ms at 16 kHz
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly AudioFormat Pcm16k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16_000, ChannelCount = 1 };

    [Fact]
    public async Task Frames_AreWrittenInOrder_AsCopies_WithManualCommitAnd16kMonoPcm16()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));

        // One buffer, overwritten for each frame once the leg has written the previous one: frames are reused.
        var buffer = new byte[FrameSamples * 2];
        for (var i = 0; i < 4; i++)
        {
            Array.Fill(buffer, (byte)(i + 1));
            await audio.Writer.WriteAsync(Frame(buffer, i));
            await stt.Participant.WaitForChunksAsync(i + 1);
        }
        Array.Fill(buffer, (byte)0xEE);
        audio.Writer.Complete();
        await transcribing.WaitAsync(Wait);

        var participant = stt.Participant;
        Assert.Equal(StreamingSpeechToTextCommitStrategy.Manual, participant.Connected!.CommitStrategy); // D16: the default
        Assert.Empty(participant.Commits); // no end of speech, no open utterance: nothing to commit
        Assert.Equal(16_000, participant.Connected.AudioFormat.SampleRateHz);
        Assert.Equal(1, participant.Connected.AudioFormat.ChannelCount);
        Assert.Equal(16, participant.Connected.AudioFormat.BitsPerSample);
        Assert.Equal("test-model", participant.Connected.ModelId);
        Assert.Equal([1UL, 2UL, 3UL, 4UL], participant.Chunks.Select(c => c.Sequence));
        Assert.Equal([1, 2, 3, 4], participant.Chunks.Select(c => (int)c.Payload.Span[0]));
        Assert.All(participant.Chunks, c => Assert.True(c.Payload.Span.ToArray().All(b => b == c.Payload.Span[0])));
        Assert.Equal(1, participant.Stops);
        Assert.True(participant.Disposed);
        Assert.Empty(sink.Events); // audio ended with nothing owed: no failure
    }

    [Fact]
    public async Task PartialsAndFinals_KeepOneMessageIdPerUtterance_AndPublishBeforeEachYield()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcripts = new List<CallerTranscript>();
        var reading = Task.Run(async () =>
        {
            await foreach (var transcript in leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None))
            {
                // The matching core event is already published.
                var last = sink.Events[^1];
                if (transcript.IsFinal)
                {
                    var completed = Assert.IsType<UserAudioTranscriptCompletedEvent>(last);
                    Assert.Equal((transcript.MessageId, transcript.Text), (completed.MessageId, completed.Text));
                }
                else
                {
                    var delta = Assert.IsType<UserAudioTranscriptDeltaEvent>(last);
                    Assert.Equal((transcript.MessageId, transcript.Text), (delta.MessageId, delta.Text));
                }
                transcripts.Add(transcript);
            }
        });
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;

        p.Emit(Kind.PartialTranscript, "hello");
        p.Emit(Kind.PartialTranscript, "hello");          // unchanged: dropped
        p.Emit(Kind.PartialTranscript, "hello there");
        p.Emit(Kind.CommittedTranscript, "Hello there.");
        p.Emit(Kind.Unknown, null);                       // ignored
        p.Emit(Kind.CommittedTranscript, "Book a table.");  // a final with no partial: its own utterance
        p.Emit(Kind.PartialTranscript, "for two");
        p.Emit(Kind.FinalTranscript, "For two.");
        audio.Writer.Complete();
        await reading.WaitAsync(Wait);

        Assert.Equal(
            [("m1", "hello", false), ("m1", "hello there", false), ("m1", "Hello there.", true),
             ("m2", "Book a table.", true),
             ("m3", "for two", false), ("m3", "For two.", true)],
            transcripts.Select(t => (t.MessageId, t.Text, t.IsFinal)));
        Assert.Equal(6, sink.Events.Count);
        Assert.DoesNotContain(sink.Events, e => e is UserAudioTranscriptFailedEvent);
    }

    [Fact]
    public async Task ACommitSentTwice_PlainThenWithTimestamps_IsOneFinal()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;

        p.Emit(Kind.PartialTranscript, "yes");
        p.Emit(Kind.CommittedTranscript, "Yes.");
        p.Emit(Kind.CommittedTranscriptWithTimestamps, "Yes.");
        p.Emit(Kind.PartialTranscript, "yes");
        p.Emit(Kind.CommittedTranscriptWithTimestamps, "Yes.");
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal(
            [("m1", "yes", false), ("m1", "Yes.", true), ("m2", "yes", false), ("m2", "Yes.", true)],
            transcripts.Select(t => (t.MessageId, t.Text, t.IsFinal)));
        Assert.Equal(2, sink.Events.OfType<UserAudioTranscriptCompletedEvent>().Count());
    }

    [Fact]
    public async Task AnErrorObservation_PublishesFailedWithTheOpenUtterancesId_AndEndsTheLeg()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);

        stt.Participant.Emit(Kind.PartialTranscript, "I want");
        stt.Participant.Emit(Kind.Error, null, safeCode: "quota_exceeded", detail: "Quota exceeded.");
        var transcripts = await transcribing.WaitAsync(Wait); // ends although the audio has not

        Assert.Single(transcripts);
        var failed = Assert.IsType<UserAudioTranscriptFailedEvent>(sink.Events[^1]);
        Assert.Equal("m1", failed.MessageId);
        Assert.Equal("Quota exceeded.", failed.ErrorMessage);
        Assert.Equal("quota_exceeded", failed.ErrorCode);
        Assert.Equal(1, stt.Participant.Stops);
        Assert.True(stt.Participant.Disposed);
    }

    [Fact]
    public async Task AFailedConnect_PublishesFailed_AndEnds()
    {
        var stt = new FakeStt { ConnectFailure = _ => new InvalidOperationException("401 unauthorized") };
        await using var leg = Leg(stt);
        var sink = new RecordingSink();

        var transcripts = await DrainAsync(leg.TranscribeAsync(Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, sink, CancellationToken.None))
            .WaitAsync(Wait);

        Assert.Empty(transcripts);
        var failed = Assert.IsType<UserAudioTranscriptFailedEvent>(Assert.Single(sink.Events));
        Assert.Equal("stt.connect_failed", failed.ErrorCode);
        Assert.Contains("401 unauthorized", failed.ErrorMessage);
        Assert.True(stt.Participant.Disposed);
    }

    [Fact]
    public async Task AClientThatDoesNotStream_PublishesFailed()
    {
        var stt = new FakeStt { HasFactory = false };
        await using var leg = Leg(stt);
        var sink = new RecordingSink();

        await DrainAsync(leg.TranscribeAsync(Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, sink, CancellationToken.None))
            .WaitAsync(Wait);

        Assert.Equal("stt.streaming_unsupported", Assert.IsType<UserAudioTranscriptFailedEvent>(Assert.Single(sink.Events)).ErrorCode);
    }

    [Fact]
    public async Task AProviderSessionThatClosesOnItsOwn_PublishesFailed()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);

        stt.Participant.Emit(Kind.SessionClosed, null);
        await transcribing.WaitAsync(Wait);

        Assert.Equal("stt.session_closed", Assert.IsType<UserAudioTranscriptFailedEvent>(Assert.Single(sink.Events)).ErrorCode);
    }

    [Fact]
    public async Task Cancellation_StopsAndDisposesTheParticipant_Quietly()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var sink = new RecordingSink();
        using var call = new CancellationTokenSource();
        var transcribing = DrainAsync(leg.TranscribeAsync(Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, sink, call.Token));
        await stt.Connected.Task.WaitAsync(Wait);
        stt.Participant.Emit(Kind.PartialTranscript, "half a");
        await WaitUntilAsync(() => sink.Events.Count == 1);

        await call.CancelAsync();
        try { await transcribing.WaitAsync(Wait); }
        catch (OperationCanceledException) { }

        Assert.Equal(1, stt.Participant.Stops);
        Assert.True(stt.Participant.Disposed);
        Assert.DoesNotContain(sink.Events, e => e is UserAudioTranscriptFailedEvent);
    }

    [Fact]
    public async Task Disposing_StopsARunningTranscription()
    {
        var stt = new FakeStt();
        var leg = Leg(stt);
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);

        await leg.DisposeAsync();
        await transcribing.WaitAsync(Wait);

        Assert.Equal(1, stt.Participant.Stops);
        Assert.Empty(sink.Events);
    }

    [Fact]
    public async Task ManualCommit_CommitsAtEachEndOfSpeech_OnceItsAudioIsWritten_AndTheFinalNamesItsCommit()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;
        Assert.Equal(1, stt.Created);

        // Speech ends at 100 ms; frames 0-9 cover 0-200 ms. The commit waits until the audio up to 100 ms is written.
        Assert.Equal("stt-commit-1", await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None));
        for (var i = 0; i < 4; i++)
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        await p.WaitForChunksAsync(4);
        Assert.Empty(p.Commits); // 80 ms written
        for (var i = 4; i < 10; i++)
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        await p.WaitForChunksAsync(10);
        await WaitUntilAsync(() => p.Commits.Count == 1);
        Assert.Equal("stt-commit-1", p.Commits[0].OperationId);

        // A second end of speech before the first commit's final: commits overlap, it does not wait.
        Assert.Equal("stt-commit-2", await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(220), CancellationToken.None));
        for (var i = 10; i < 12; i++)
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        await WaitUntilAsync(() => p.Commits.Count == 2);

        p.Emit(Kind.PartialTranscript, "one");
        p.Emit(Kind.CommittedTranscript, "One.", commit: "stt-commit-1");
        p.Emit(Kind.CommittedTranscript, "Two.", commit: "stt-commit-2");
        await WaitUntilAsync(() => sink.Events.Count == 3);
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        // A manual commit's final ends where the committed audio ended: 100 ms for the first (frame 4, at 80 ms, ends
        // at 100 ms), 220 ms for the second (the 11th frame, which reached the second target).
        Assert.Equal(
            [("m1", "one", false, null), ("m1", "One.", true, "stt-commit-1"), ("m2", "Two.", true, "stt-commit-2")],
            transcripts.Select(t => (t.MessageId, t.Text, t.IsFinal, t.CommitId)));
        Assert.Equal(TimeSpan.FromMilliseconds(100), transcripts[1].Position);
        Assert.Equal(TimeSpan.FromMilliseconds(220), transcripts[2].Position);
    }

    [Fact]
    public async Task ManualCommit_AFinalThatDoesNotNameItsCommit_AnswersTheOldest()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, new RecordingSink(), CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 0));
        await WaitUntilAsync(() => stt.Participant.Commits.Count == 1);

        stt.Participant.Emit(Kind.CommittedTranscript, "Hi.");
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal("stt-commit-1", Assert.Single(transcripts).CommitId);
    }

    [Fact]
    public async Task AnEmptyCommit_IsAnsweredWithAnEmptyFinal_AndNoEvent()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcripts = new List<CallerTranscript>();
        var reading = Task.Run(async () =>
        {
            await foreach (var transcript in leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None))
                lock (transcripts)
                    transcripts.Add(transcript);
        });
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;

        // Two ends of speech for the same audio: the second has no audio since the first commit and is not sent.
        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 0));
        await WaitUntilAsync(() => { lock (transcripts) return transcripts.Count == 1; });
        Assert.Single(p.Commits);

        // A commit the provider skips (Empty) and a commit the provider answers with no text.
        p.EmptyDispatch = true;
        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(40), CancellationToken.None);
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 1));
        await WaitUntilAsync(() => { lock (transcripts) return transcripts.Count == 2; });
        p.Emit(Kind.CommittedTranscript, "", commit: "stt-commit-1");
        await WaitUntilAsync(() => { lock (transcripts) return transcripts.Count == 3; });
        audio.Writer.Complete();
        await reading.WaitAsync(Wait);

        Assert.Equal(
            [("", true, "stt-commit-2"), ("", true, "stt-commit-3"), ("", true, "stt-commit-1")],
            transcripts.Select(t => (t.Text, t.IsFinal, t.CommitId)));
        Assert.Empty(sink.Events); // nothing published, nothing failed
        Assert.Equal(1, p.Stops);
    }

    [Fact]
    public async Task ARecoverableProviderError_DoesNotEndTheLeg()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;

        p.Emit(Kind.Error, null, safeCode: "commit_throttled");
        p.Emit(Kind.Error, null, safeCode: "openai-realtime-transcription-failed", commit: "stt-commit-9");
        p.Emit(Kind.CommittedTranscript, "Still here.");
        await WaitUntilAsync(() => sink.Events.Count == 1);
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal("Still here.", Assert.Single(transcripts).Text);
        Assert.DoesNotContain(sink.Events, e => e is UserAudioTranscriptFailedEvent);
    }

    [Fact]
    public async Task ACommitWhoseFinalNeverArrives_IsForgottenAfterTheCommitTimeout()
    {
        var time = new ManualTimeProvider();
        var stt = new FakeStt();
        await using var leg = Leg(stt, new StreamingSpeechToTextLegOptions
        {
            DrainTimeout = Wait,
            TimeProvider = time
        }, new VoiceTurnSettings { CommitTimeout = TimeSpan.FromSeconds(2) });
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, new RecordingSink(), CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 0));
        await WaitUntilAsync(() => stt.Participant.Commits.Count == 1);

        // Owed, so the drain would wait the whole DrainTimeout; once the commit times out a frame forgets it.
        time.Advance(TimeSpan.FromSeconds(2));
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 1));
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(transcripts);
        Assert.Equal(1, stt.Participant.Stops);
        Assert.Equal(TimeSpan.FromSeconds(2), stt.Participant.Connected!.CommitTimeout);
    }

    [Fact]
    public async Task AnEmptyProviderAnswerToOneCommit_LeavesAnotherCommitsUtteranceOpen()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;

        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 0));
        await WaitUntilAsync(() => p.Commits.Count == 1);
        p.Emit(Kind.PartialTranscript, "hello");
        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(40), CancellationToken.None);
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 1));
        await WaitUntilAsync(() => p.Commits.Count == 2);

        // The second commit had nothing to say; the first's utterance (m1) is still open and gets its final.
        p.Emit(Kind.CommittedTranscript, "", commit: "stt-commit-2");
        p.Emit(Kind.CommittedTranscript, "Hello.", commit: "stt-commit-1");
        await WaitUntilAsync(() => sink.Events.Count == 2);
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal(3, transcripts.Count);
        Assert.Equal(("m1", "hello", false), (transcripts[0].MessageId, transcripts[0].Text, transcripts[0].IsFinal));
        Assert.Equal(("", true, "stt-commit-2"), (transcripts[1].Text, transcripts[1].IsFinal, transcripts[1].CommitId));
        Assert.NotEqual("m1", transcripts[1].MessageId);
        Assert.Equal(("m1", "Hello.", "stt-commit-1"), (transcripts[2].MessageId, transcripts[2].Text, transcripts[2].CommitId));
        Assert.DoesNotContain(sink.Events, e => e is UserAudioTranscriptCompletedEvent { Text: "" });
    }

    [Fact]
    public async Task CommitPadding_MovesTheProvidersClock_SoWordTimingsAfterItMapToTheCall()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;
        p.PaddingSamples = 3_200; // 200 ms of silence after the first commit's 20 ms

        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
        await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], 0));
        await WaitUntilAsync(() => p.Commits.Count == 1);
        p.PaddingSamples = 0;
        await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(60), CancellationToken.None);
        for (var i = 1; i < 3; i++)
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        await WaitUntilAsync(() => p.Commits.Count == 2);

        // Provider time 250 ms = 20 ms of call audio + 200 ms padding + 30 ms: call position 50 ms.
        p.Emit(Kind.CommittedTranscriptWithTimestamps, "Yes.", words: [Word("Yes.", 0.23, 0.25)], commit: "stt-commit-2");
        await WaitUntilAsync(() => sink.Events.Count == 1);
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal(TimeSpan.FromMilliseconds(50), Assert.Single(transcripts).Position);
    }

    [Fact]
    public async Task AnEndOfSpeechFoundAfterTheLastFrame_IsCommittedWithoutMoreAudio()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, new RecordingSink(), CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        for (var i = 0; i < 4; i++)
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        await stt.Participant.WaitForChunksAsync(4);
        await Task.Delay(100);

        var id = await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(60), CancellationToken.None);

        await WaitUntilAsync(() => stt.Participant.Commits.Count == 1);
        Assert.Equal(id, stt.Participant.Commits[0].OperationId);
        audio.Writer.Complete();
        await transcribing.WaitAsync(Wait);
    }

    [Fact]
    public async Task ProviderTurnDetection_SendsNoCommits_AndEndOfSpeechHasNoCommit()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt, new StreamingSpeechToTextLegOptions
        {
            DrainTimeout = TimeSpan.FromMilliseconds(50)
        }, new VoiceTurnSettings { Commits = VoiceTranscriptCommits.Provider });
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, new RecordingSink(), CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);

        Assert.Null(await leg.EndOfSpeechAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
        for (var i = 0; i < 3; i++)
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        stt.Participant.Emit(Kind.PartialTranscript, "hi");
        stt.Participant.Emit(Kind.CommittedTranscript, "Hi.");
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal(StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection, stt.Participant.Connected!.CommitStrategy);
        Assert.Empty(stt.Participant.Commits);
        Assert.Null(transcripts[^1].CommitId);
    }

    [Fact]
    public async Task AProviderThatRefusesTheStrategy_FailsTheConnect_WithNoFallback()
    {
        var stt = new FakeStt { ConnectFailure = r => r.CommitStrategy == StreamingSpeechToTextCommitStrategy.Manual ? new NotSupportedException("VAD only") : null };
        await using var leg = Leg(stt);
        var sink = new RecordingSink();

        await DrainAsync(leg.TranscribeAsync(Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, sink, CancellationToken.None))
            .WaitAsync(Wait);

        Assert.Equal(1, stt.Created);
        Assert.Equal("stt.connect_failed", Assert.IsType<UserAudioTranscriptFailedEvent>(Assert.Single(sink.Events)).ErrorCode);
        Assert.Null(await leg.EndOfSpeechAsync(TimeSpan.Zero, CancellationToken.None)); // not transcribing
    }

    [Fact]
    public async Task ManualCommit_AtTheEndOfTheAudio_CommitsAnOpenUtterance_AndWaitsForItsFinal()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt, new StreamingSpeechToTextLegOptions { DrainTimeout = Wait });
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;
        for (var i = 0; i < 10; i++)
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        p.Emit(Kind.PartialTranscript, "goodbye");
        await WaitUntilAsync(() => sink.Events.Count == 1);

        audio.Writer.Complete();
        await WaitUntilAsync(() => p.Commits.Count == 1);
        p.Emit(Kind.CommittedTranscript, "Goodbye.");
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal([("m1", false), ("m1", true)], transcripts.Select(t => (t.MessageId, t.IsFinal)));
        Assert.Equal(TimeSpan.FromMilliseconds(200), transcripts[1].Position);
        Assert.Equal(1, p.Stops);
    }

    [Fact]
    public async Task Positions_ComeFromWordTimings_OnTheCallsClock_OrFromTheAudioWritten()
    {
        var stt = new FakeStt();
        await using var leg = Leg(stt);
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var sink = new RecordingSink();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, sink, CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);
        var p = stt.Participant;

        // Call frames 0-4 then 10-14: the STT buffer dropped frames 5-9 (100-200 ms of the call).
        foreach (var i in new[] { 0, 1, 2, 3, 4, 10, 11, 12, 13, 14 })
            await audio.Writer.WriteAsync(Frame(new byte[FrameSamples * 2], i));
        await WaitUntilAsync(() => leg.Clock?.End == TimeSpan.FromMilliseconds(300));

        p.Emit(Kind.PartialTranscript, "hi");
        // The provider heard 200 ms; its 140 ms is 40 ms into the second run, which starts at 200 ms in the call.
        p.Emit(Kind.CommittedTranscriptWithTimestamps, "Hi.", words: [Word("Hi.", 0.10, 0.14)]);
        p.Emit(Kind.PartialTranscript, "again");
        // A word end beyond the audio written is not on the provider's clock: the audio written is used.
        p.Emit(Kind.CommittedTranscriptWithTimestamps, "Again.", words: [Word("Again.", 0.2, 5.0)]);
        audio.Writer.Complete();
        var transcripts = await transcribing.WaitAsync(Wait);

        Assert.Equal(TimeSpan.FromMilliseconds(300), transcripts[0].Position); // the audio written when the partial came
        Assert.Equal(TimeSpan.FromMilliseconds(240), transcripts[1].Position);
        Assert.Equal(TimeSpan.FromMilliseconds(300), transcripts[3].Position);
    }

    [Fact]
    public void Clock_CountsPadding_OnTheProvidersClockOnly()
    {
        var clock = new SpeechToTextAudioClock(16_000);
        clock.Advance(TimeSpan.Zero, 1_600);          // 0-100 ms of call audio
        clock.Pad(3_200);                             // 200 ms of silence the provider heard
        clock.Advance(TimeSpan.FromMilliseconds(100), 1_600); // contiguous call audio, 100-200 ms

        Assert.Equal(TimeSpan.FromMilliseconds(200), clock.End);
        Assert.Equal(6_400, clock.Written);
        Assert.Equal(TimeSpan.FromMilliseconds(50), clock.ToCall(TimeSpan.FromMilliseconds(50)));
        Assert.Equal(TimeSpan.FromMilliseconds(100), clock.ToCall(TimeSpan.FromMilliseconds(200))); // inside the padding
        Assert.Equal(TimeSpan.FromMilliseconds(150), clock.ToCall(TimeSpan.FromMilliseconds(350)));
    }

    [Fact]
    public void Clock_MapsProviderTimeAcrossGaps()
    {
        var clock = new SpeechToTextAudioClock(16_000);
        clock.Advance(TimeSpan.FromSeconds(1), 16_000);   // provider 0-1 s = call 1-2 s
        clock.Advance(TimeSpan.FromSeconds(5), 8_000);    // provider 1-1.5 s = call 5-5.5 s

        Assert.Equal(TimeSpan.FromSeconds(1.25), clock.ToCall(TimeSpan.FromSeconds(0.25)));
        Assert.Equal(TimeSpan.FromSeconds(5.25), clock.ToCall(TimeSpan.FromSeconds(1.25)));
        Assert.Null(clock.ToCall(TimeSpan.FromSeconds(1.6)));
        Assert.Null(clock.ToCall(TimeSpan.FromSeconds(-1)));
        Assert.Equal(TimeSpan.FromSeconds(5.5), clock.End);
        Assert.Equal(24_000, clock.Written);
    }

    [Fact]
    public async Task Create_TakesWhoCommitsAndTheCommitTimeout_FromTheCallsTurnSettings()
    {
        var stt = new FakeStt();
        var agent = new AgentConfig { Name = "a" };
        agent.Clients = agent.Clients with { SpeechToText = new SpeechToTextClientSettings
        {
            Override = ClientOverride<ISpeechToTextClient>.Borrow(stt, "fake", "fake", "fake")
        } };
        var voice = new VoiceSettings
        {
            Turn = new VoiceTurnSettings { Commits = VoiceTranscriptCommits.Provider, CommitTimeout = TimeSpan.FromSeconds(3) }
        };
        var setup = new VoiceCallSetup(
            new FakeCall("+15550001111"), null!, null!, "a", agent, voice,
            AgentModelTransportMode.Chat, new RecordingSink(), null);

        await using var leg = StreamingSpeechToTextLeg.Create(setup)!;
        var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
        var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, new RecordingSink(), CancellationToken.None));
        await stt.Connected.Task.WaitAsync(Wait);

        Assert.Equal(StreamingSpeechToTextCommitStrategy.ProviderVoiceActivityDetection, stt.Participant.Connected!.CommitStrategy);
        Assert.Equal(TimeSpan.FromSeconds(3), stt.Participant.Connected.CommitTimeout);
        Assert.Null(await leg.EndOfSpeechAsync(TimeSpan.Zero, CancellationToken.None));
        audio.Writer.Complete();
        await transcribing.WaitAsync(Wait);
    }

    [Fact]
    public async Task Create_WithoutSpeechToText_IsNull_WithAnOverride_UsesIt_WithAProviderOnly_FailsUntilTheRuntimeResolvesIt()
    {
        Assert.Null(StreamingSpeechToTextLeg.Create(Setup(new AgentConfig { Name = "a" })));
        Assert.Null(StreamingSpeechToTextLeg.Create(Setup(null)));

        var stt = new FakeStt();
        var withOverride = new AgentConfig { Name = "a" };
        withOverride.Clients = withOverride.Clients with { SpeechToText = new SpeechToTextClientSettings
        {
            SpeechLanguage = "fr",
            Override = ClientOverride<ISpeechToTextClient>.Borrow(stt, "fake", "fake", "fake")
        } };
        await using (var leg = StreamingSpeechToTextLeg.Create(Setup(withOverride)))
        {
            Assert.NotNull(leg);
            var audio = Pipe.Channel.CreateUnbounded<InboundAudioFrame>();
            var transcribing = DrainAsync(leg.TranscribeAsync(audio.Reader, new RecordingSink(), CancellationToken.None));
            await stt.Connected.Task.WaitAsync(Wait);
            Assert.Equal("fr", stt.Participant.Connected!.LanguageCode);
            audio.Writer.Complete();
            await transcribing.WaitAsync(Wait);
        }

        var providerOnly = new AgentConfig { Name = "a" };
        providerOnly.Clients = providerOnly.Clients with { SpeechToText = new SpeechToTextClientSettings { ModelName = "scribe" } };
        await using (var leg = StreamingSpeechToTextLeg.Create(Setup(providerOnly)))
        {
            Assert.NotNull(leg);
            var sink = new RecordingSink();
            await DrainAsync(leg.TranscribeAsync(Pipe.Channel.CreateUnbounded<InboundAudioFrame>().Reader, sink, CancellationToken.None))
                .WaitAsync(Wait);
            Assert.Equal("stt.client_unresolved", Assert.IsType<UserAudioTranscriptFailedEvent>(Assert.Single(sink.Events)).ErrorCode);
        }
    }

    private static StreamingSpeechToTextLeg Leg(
        FakeStt stt, StreamingSpeechToTextLegOptions? options = null, VoiceTurnSettings? turn = null)
    {
        var ids = 0;
        return new StreamingSpeechToTextLeg(
            _ => ValueTask.FromResult<ISpeechToTextClient?>(stt),
            options ?? new StreamingSpeechToTextLegOptions { DrainTimeout = TimeSpan.FromMilliseconds(50) },
            newMessageId: () => "m" + Interlocked.Increment(ref ids),
            turn: turn);
    }

    private static VoiceCallSetup Setup(AgentConfig? agent) => new(
        new FakeCall("+15550001111"), null!, null!, "a", agent, new VoiceSettings(),
        AgentModelTransportMode.Chat, new RecordingSink(), null);

    private static InboundAudioFrame Frame(byte[] pcm, int index) =>
        new(pcm, Pcm16k, FrameSamples, TimeSpan.FromMilliseconds(20 * index));

    private static StreamingSpeechToTextWordTiming Word(string text, double start, double end) =>
        new() { Text = text, Start = TimeSpan.FromSeconds(start), End = TimeSpan.FromSeconds(end) };

    private static async Task<List<CallerTranscript>> DrainAsync(IAsyncEnumerable<CallerTranscript> transcripts)
    {
        var all = new List<CallerTranscript>();
        await foreach (var transcript in transcripts)
            all.Add(transcript);
        return all;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Wait);
        while (!condition())
            await Task.Delay(5, timeout.Token);
    }

    private sealed class RecordingSink : IVoiceEventSink
    {
        private readonly List<AgentEvent> _events = [];

        public IReadOnlyList<AgentEvent> Events
        {
            get { lock (_events) return _events.ToArray(); }
        }

        public ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken = default)
        {
            lock (_events)
                _events.Add(evt);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeStt : ISpeechToTextClient, IStreamingSpeechToTextParticipantFactory
    {
        private FakeParticipant? _participant;

        public bool HasFactory { get; init; } = true;
        public Func<StreamingSpeechToTextConnectRequest, Exception?>? ConnectFailure { get; init; }
        public int Created;
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FakeParticipant Participant => _participant ?? throw new InvalidOperationException("No participant yet.");

        public StreamingSpeechToTextParticipantConfiguration Configuration { get; } = new()
        {
            ProviderKey = "fake",
            ModelId = "test-model",
            Safety = StreamingSpeechToTextContributionSafety.Complete,
            IncludeTimestamps = true
        };

        public ValueTask<IStreamingSpeechToTextParticipant> CreateAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Created);
            _participant = new FakeParticipant(this);
            return ValueTask.FromResult<IStreamingSpeechToTextParticipant>(_participant);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            HasFactory && serviceType == typeof(IStreamingSpeechToTextParticipantFactory) ? this : null;

        public Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Dispose() { }

        internal void OnConnected() => Connected.TrySetResult();
    }

    private sealed class FakeParticipant(FakeStt owner) : IStreamingSpeechToTextParticipant
    {
        private readonly Pipe.Channel<StreamingSpeechToTextObservation> _observations = Pipe.Channel.CreateUnbounded<StreamingSpeechToTextObservation>();
        private readonly List<StreamingSpeechToTextAudioChunk> _chunks = [];
        private readonly List<StreamingSpeechToTextCommitRequest> _commits = [];
        private ulong _sequence;
        private int _stops;

        public StreamingSpeechToTextConnectRequest? Connected { get; private set; }
        public bool Disposed { get; private set; }
        public int Stops => Volatile.Read(ref _stops);
        public StreamingSpeechToTextParticipantState State { get; private set; }
        public ulong ProviderSessionEpoch => 1;

        public IReadOnlyList<StreamingSpeechToTextAudioChunk> Chunks
        {
            get { lock (_chunks) return _chunks.ToArray(); }
        }

        public IReadOnlyList<StreamingSpeechToTextCommitRequest> Commits
        {
            get { lock (_commits) return _commits.ToArray(); }
        }

        public async Task WaitForChunksAsync(int count) => await WaitUntilAsync(() => Chunks.Count >= count);

        public bool EmptyDispatch { get; set; }

        /// <summary>Silence the fake says it added before each commit.</summary>
        public long PaddingSamples { get; set; }

        public void Emit(Kind kind, string? text, string? safeCode = null, string? detail = null, StreamingSpeechToTextWordTiming[]? words = null,
            string? commit = null) =>
            _observations.Writer.TryWrite(new StreamingSpeechToTextObservation
            {
                ProviderSessionEpoch = 1,
                Sequence = Interlocked.Increment(ref _sequence),
                Kind = kind,
                Text = text,
                CommitOperationId = commit,
                SafeCode = safeCode,
                Detail = detail,
                WordTimings = words ?? []
            });

        public ValueTask<StreamingSpeechToTextReady> ConnectAsync(StreamingSpeechToTextConnectRequest request, CancellationToken cancellationToken = default)
        {
            if (owner.ConnectFailure?.Invoke(request) is { } failure)
                throw failure;
            Connected = request;
            State = StreamingSpeechToTextParticipantState.Ready;
            owner.OnConnected();
            return ValueTask.FromResult(new StreamingSpeechToTextReady
            {
                ProviderSessionEpoch = 1,
                ProviderSessionId = "session",
                EffectiveAudioFormat = request.AudioFormat
            });
        }

        public ValueTask WriteAudioAsync(StreamingSpeechToTextAudioChunk chunk, CancellationToken cancellationToken = default)
        {
            lock (_chunks)
                _chunks.Add(chunk);
            return ValueTask.CompletedTask;
        }

        public ValueTask<StreamingSpeechToTextCommitDispatch> CommitAsync(StreamingSpeechToTextCommitRequest request, CancellationToken cancellationToken = default)
        {
            if (Connected?.CommitStrategy != StreamingSpeechToTextCommitStrategy.Manual)
                throw new InvalidOperationException("Explicit commit is unavailable under provider VAD.");
            if (EmptyDispatch)
                return ValueTask.FromResult(new StreamingSpeechToTextCommitDispatch
                {
                    OperationId = request.OperationId,
                    ProviderSessionEpoch = 1,
                    DispatchSequence = 0,
                    Outcome = StreamingSpeechToTextCommitDispatchOutcome.Empty
                });
            lock (_commits)
                _commits.Add(request);
            return ValueTask.FromResult(new StreamingSpeechToTextCommitDispatch
            {
                OperationId = request.OperationId,
                ProviderSessionEpoch = 1,
                DispatchSequence = (ulong)Commits.Count,
                PaddingSamples = PaddingSamples
            });
        }

        public async IAsyncEnumerable<StreamingSpeechToTextObservation> ReadObservationsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var observation in _observations.Reader.ReadAllAsync(cancellationToken))
                yield return observation;
        }

        public ValueTask<StreamingSpeechToTextUpdateDisposition> UpdateAsync(StreamingSpeechToTextUpdateRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(StreamingSpeechToTextUpdateDisposition.Unchanged);

        public ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _stops);
            State = StreamingSpeechToTextParticipantState.Stopped;
            _observations.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
