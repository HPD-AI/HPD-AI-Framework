using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Turns;
using static HPD.Agent.Voice.Pipeline.EndOfTurnDecision;
using static HPD.Agent.Voice.Tests.Evidence;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// The end-of-turn decision ladder over the default <see cref="VoiceTurnSettings"/>: CompleteSilence 300 ms,
/// IncompleteSilence 1.5 s, CompleteThreshold 0.5, TranscriptWait 1 s (decision D14 (a)).
/// </summary>
public sealed class EndOfTurnReducerTests
{
    private readonly ManualTimeProvider _time = new();

    private EndOfTurnReducer Reducer(VoiceTurnSettings? turn = null) => new(turn ?? new VoiceTurnSettings(), _time);

    private static EndOfTurnDecision[] Feed(IEndOfTurnReducer reducer, params TurnEvidence[] evidence) =>
        [.. evidence.Select(reducer.Reduce)];

    [Fact]
    public void CompleteScore_CommitsAfterTheCompleteSilence()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("what are"), Stopped(1.0), Final("what are your hours"));

        Assert.Equal(Wait, reducer.Reduce(Score(1.2, 0.9)));
        Assert.Equal(TimeSpan.FromMilliseconds(100), reducer.DueIn);
        Assert.Equal(Commit, reducer.Reduce(Silent(1.3, since: 1.0)));
    }

    [Fact]
    public void CompleteScore_CommitsOnTheClock_WhenNoMoreEvidenceComes()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Final("what are your hours"), Score(1.2, 0.9));

        _time.Advance(TimeSpan.FromMilliseconds(99));
        Assert.Equal(Wait, reducer.Tick());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void IncompleteScore_WaitsTheIncompleteSilence()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Final("I was wondering"), Stopped(1.0), Score(1.2, 0.2));

        Assert.Equal(Wait, reducer.Reduce(Silent(1.3, since: 1.0)));
        Assert.Equal(TimeSpan.FromMilliseconds(1200), reducer.DueIn);
        Assert.Equal(Wait, reducer.Reduce(Silent(2.4, since: 1.0)));
        Assert.Equal(Commit, reducer.Reduce(Silent(2.5, since: 1.0)));
    }

    [Fact]
    public void ScoreAtTheThreshold_CountsAsComplete()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Final("thanks"), Score(1.2, 0.5));

        Assert.Equal(Commit, reducer.Reduce(Silent(1.3, since: 1.0)));
    }

    [Fact]
    public void WithNoDetector_SilenceAloneEndsTheTurn_AfterTheIncompleteSilence()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Final("what are your hours"), Stopped(1.0));

        Assert.Equal(Wait, reducer.Reduce(Silent(1.3, since: 1.0)));
        Assert.Equal(Wait, reducer.Reduce(Silent(2.0, since: 1.0)));
        _time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void ProviderCommits_AFinalWhileTheCallerSpeaks_DoesNotCoverTheSpeech()
    {
        var reducer = Reducer();
        // No commit awaited (the provider commits): a final mid-speech is of earlier speech.
        Feed(reducer, Started(0), Final("I want"), Stopped(1.0), Score(1.2, 0.9));

        // Over acoustically at 1.3 s, but the speech that just ended has no final: wait for it until 2.0 s.
        Assert.Equal(Wait, reducer.Reduce(Silent(1.3, since: 1.0)));
        Assert.Equal(TimeSpan.FromMilliseconds(700), reducer.DueIn);
        Assert.Equal(Commit, reducer.Reduce(Final("a pizza", "m2")));
    }

    [Fact]
    public void ProviderCommits_AMidSpeechFinalsText_IsStillSent_WhenTheWaitRunsOut()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Final("I want a pizza"), Stopped(1.0), Score(1.2, 0.9));

        Assert.Equal(Wait, reducer.Reduce(Silent(1.3, since: 1.0)));
        _time.Advance(TimeSpan.FromMilliseconds(700));
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void ProviderEndOfTurn_ChoosesTheCompleteSilence()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Final("book it"), new TurnEvidence.ProviderEndOfTurn(S(1.1)));

        Assert.Equal(Commit, reducer.Reduce(Silent(1.3, since: 1.0)));
    }

    [Fact]
    public void MissingFinal_IsWaitedFor_FromTheEndOfSpeech_NotFromTheSilence()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("what are your"), Stopped(1.0), Score(1.2, 0.9));

        // Over acoustically at 1.3 s, but the final is missing: wait until 1.0 s + TranscriptWait, not 1.3 s + 1 s.
        Assert.Equal(Wait, reducer.Reduce(Silent(1.3, since: 1.0)));
        Assert.Equal(TimeSpan.FromMilliseconds(700), reducer.DueIn);
    }

    [Fact]
    public void FinalInsideTheWait_CommitsAtOnce()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("what are your"), Stopped(1.0), Score(1.2, 0.9), Silent(1.3, since: 1.0));

        _time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(Commit, reducer.Reduce(Final("what are your hours")));
    }

    [Fact]
    public void WaitRunningOut_CommitsTheInterimText()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("what are your"), Stopped(1.0), Score(1.2, 0.9), Silent(1.3, since: 1.0));

        _time.Advance(TimeSpan.FromMilliseconds(699));
        Assert.Equal(Wait, reducer.Tick());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void WithNoTranscriptAtAll_TheFirstFinalToArriveCommits()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Score(1.2, 0.9), Silent(1.3, since: 1.0));

        _time.Advance(TimeSpan.FromMilliseconds(700));
        Assert.Equal(Wait, reducer.Tick());
        Assert.Null(reducer.DueIn); // nothing timed is left: the transcript decides
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(Commit, reducer.Reduce(Final("what")));
    }

    // The first real call: the turn went to the model as "Hey" (the first interim, 1.5 s after the speech ended) and
    // the final "Hey, how's it going?" 0.5 s later was dropped. An interim arriving after the wait ran out waits for its
    // final, up to another TranscriptWait from its arrival.
    [Fact]
    public void WithNoTranscriptAtAll_ALateInterimWaitsForItsFinal()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Score(1.2, 0.9), Silent(1.3, since: 1.0));
        _time.Advance(TimeSpan.FromMilliseconds(1200)); // 2.5 s: the wait ran out with nothing
        Assert.Equal(Wait, reducer.Tick());

        Assert.Equal(Wait, reducer.Reduce(Interim("Hey")));
        Assert.Equal(TimeSpan.FromSeconds(1), reducer.DueIn);
        _time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(Wait, reducer.Reduce(Interim("Hey, how's it going?")));
        Assert.Equal(Commit, reducer.Reduce(Final("Hey, how's it going?")));
    }

    [Fact]
    public void WithNoTranscriptAtAll_ALateInterimWhoseFinalNeverComes_IsSentAfterTheSecondWait()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Score(1.2, 0.9), Silent(1.3, since: 1.0));
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(Wait, reducer.Reduce(Interim("Hey")));

        _time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(Wait, reducer.Tick());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void AnInterimHeardBeforeTheWaitRanOut_IsSentWhenItRunsOut()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("what are"), Stopped(1.0), Score(1.2, 0.9), Silent(1.3, since: 1.0));

        _time.Advance(TimeSpan.FromMilliseconds(699));
        Assert.Equal(Wait, reducer.Tick());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Commit, reducer.Tick());
    }

    // The first real call: "No, never mind." then "Um," was sent 1.5 s after the "um", and the caller went on 2 s after it.
    [Fact]
    public void ATurnEndingInAHesitation_WaitsTwiceTheIncompleteSilence_WhateverTheScore()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Final("No, never mind."), Started(1.2), Stopped(1.7), Final("Um,"),
            Score(1.8, 0.9), Silent(1.8, since: 1.7));

        Assert.Equal(TimeSpan.FromMilliseconds(2900), reducer.DueIn); // 1.7 + 3 s
        _time.Advance(TimeSpan.FromMilliseconds(2899));
        Assert.Equal(Wait, reducer.Tick());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void AHesitationFollowedByWords_NoLongerHolds()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("Yeah, um"), Interim("Yeah, um, Friday"), Stopped(1.0), Final("Yeah, um, Friday."));

        Assert.Equal(Commit, reducer.Reduce(Score(1.3, 0.9)));
    }

    [Fact]
    public void SpeechStartingAgain_DiscardsThePendingConclusion()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Final("I want"), Stopped(1.0), Score(1.2, 0.9));

        Assert.Equal(Wait, reducer.Reduce(Started(1.25)));
        Assert.Null(reducer.DueIn);
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(Wait, reducer.Tick());

        // The new speech needs a transcript of its own, and a score of its own.
        Assert.Equal(Wait, reducer.Reduce(Stopped(2.0)));
        Assert.Equal(Wait, reducer.Reduce(Silent(2.1, since: 2.0)));
        Assert.Equal(TimeSpan.FromMilliseconds(1400), reducer.DueIn); // no score yet: the incomplete silence
        Assert.Equal(Wait, reducer.Reduce(Score(2.2, 0.9)));
        Assert.Equal(TimeSpan.FromMilliseconds(100), reducer.DueIn);
        Assert.Equal(Wait, reducer.Reduce(Silent(2.3, since: 2.0)));
        Assert.Equal(TimeSpan.FromMilliseconds(700), reducer.DueIn); // over acoustically; waiting for its own final
        Assert.Equal(Commit, reducer.Reduce(Final("a pizza")));
    }

    [Fact]
    public void NothingTranscribed_IsDiscarded()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(0.4), Final(""));

        Assert.Equal(Discard, reducer.Reduce(Silent(1.9, since: 0.4)));
    }

    [Fact]
    public void WithoutVoiceActivity_AFinalCommitsAtOnce_AndAnInterimWaitsForItsFinal()
    {
        var reducer = Reducer();
        Assert.Equal(Commit, reducer.Reduce(Final("hello")));
        reducer.Reset();

        Assert.Equal(Wait, reducer.Reduce(Interim("good morn")));
        Assert.Equal(TimeSpan.FromSeconds(1), reducer.DueIn);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Commit, reducer.Tick());
    }

    // The reducer alone treats a transcript after a reset as a transcript-only turn; the session never gives it a final
    // of speech already sent (CallerTurnText refuses it, D16).
    [Fact]
    public void AFinalAfterACommit_IsATranscriptOnlyTurn_ThatCommitsAtOnce()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("I want piz"), Stopped(1.0), Score(1.2, 0.9));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Commit, reducer.Tick());
        reducer.Reset();

        // Still paused: the VAD keeps reporting the old silence, which does not reopen the old turn.
        Assert.Equal(Wait, reducer.Reduce(Silent(2.1, since: 1.0)));
        Assert.Equal(Commit, reducer.Reduce(Final("I want pizza")));
    }

    [Fact]
    public void ShortTranscriptWait_SendsTheInterimAsSoonAsTheTurnIsOverAcoustically()
    {
        var reducer = Reducer(new VoiceTurnSettings { TranscriptWait = TimeSpan.Zero });
        Feed(reducer, Started(0), Interim("yes please"), Stopped(1.0), Score(1.2, 0.9));

        Assert.Equal(Commit, reducer.Reduce(Silent(1.3, since: 1.0)));
    }

    // ---- Commit on end of speech (D16) ----

    [Fact]
    public void ACommittedSpeech_IsCoveredOnlyByItsOwnCommitsFinal()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Requested(1.0, "c1"), Stopped(1.0), Started(1.2));
        // c1's final arrives while the caller speaks again, then the new speech is committed as c2.
        Feed(reducer, Final("I want", "m1", commit: "c1"), Requested(2.0, "c2"), Stopped(2.0), Score(2.2, 0.9));

        Assert.Equal(Wait, reducer.Reduce(Silent(2.3, since: 2.0)));
        Assert.Equal(TimeSpan.FromMilliseconds(700), reducer.DueIn); // over acoustically; waiting for c2's final
        Assert.Equal(Commit, reducer.Reduce(Final("a pizza", "m2", commit: "c2")));
    }

    [Fact]
    public void AnotherCommitsFinal_DoesNotEndTheWait()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Requested(0.5, "c1"), Stopped(0.5), Started(0.6), Requested(1.0, "c2"), Stopped(1.0),
            Score(1.2, 0.9), Silent(1.3, since: 1.0));

        Assert.Equal(Wait, reducer.Reduce(Final("I want", "m1", commit: "c1")));
        Assert.Equal(Commit, reducer.Reduce(Final("a pizza", "m2", commit: "c2")));
    }

    [Fact]
    public void ACommitsFinalMissing_SendsTheInterimWhenTheWaitRunsOut()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("what are your"), Requested(1.0, "c1"), Stopped(1.0), Score(1.2, 0.9),
            Silent(1.3, since: 1.0));

        _time.Advance(TimeSpan.FromMilliseconds(699));
        Assert.Equal(Wait, reducer.Tick());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void ACommitWhoseFinalNeverArrives_DoesNotHoldTheTurn_WhenTheTurnHasText()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Requested(1.0, "c1"), Stopped(1.0), Final("hello", "m1", commit: "c1"),
            Started(1.2), Requested(2.0, "c2"), Stopped(2.0), Score(2.2, 0.9));

        Assert.Equal(Wait, reducer.Reduce(Silent(2.3, since: 2.0)));
        _time.Advance(TimeSpan.FromMilliseconds(700)); // c2 transcribed nothing in time: send what the turn has
        Assert.Equal(Commit, reducer.Tick());
    }

    [Fact]
    public void AnEmptyCommit_IsAnsweredAtOnce()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Requested(0.4, "c1"), Stopped(0.4), Final("", "e1", commit: "c1"));
        Assert.Equal(Discard, reducer.Reduce(Silent(1.9, since: 0.4)));
        reducer.Reset();

        Feed(reducer, Started(2.0), Requested(3.0, "c2"), Stopped(3.0), Final("book it", "m2", commit: "c2"),
            Started(3.1), Requested(3.2, "c3"), Stopped(3.2), Score(3.3, 0.9));
        Assert.Equal(Wait, reducer.Reduce(Final("", "e2", commit: "c3")));
        Assert.Equal(Commit, reducer.Reduce(Silent(3.5, since: 3.2))); // no waiting on the empty commit
    }

    // ---- Ported from HPD-Agent.LiveAudio.Contracts.Tests, without authority types ----

    // EndpointReducerTests.Provider_finality_alone_never_commits
    [Fact]
    public void Ported_ProviderFinalityAlone_NeverCommits()
    {
        var reducer = Reducer();
        Assert.Equal(Wait, reducer.Reduce(Started(0)));
        Assert.Equal(Wait, reducer.Reduce(Stopped(1.0)));                  // no silence yet
        Assert.Equal(Wait, reducer.Reduce(Final("hello there")));          // final, but no silence yet
        Assert.Equal(Wait, reducer.Reduce(new TurnEvidence.ProviderEndOfTurn(S(1.1))));
        Assert.Equal(Commit, reducer.Reduce(Silent(1.3, since: 1.0)));      // the provider's end of turn chose the short silence
    }

    // EndpointReducerTests.Backchannel_and_incomplete_semantics_remain_independent_noncommit_evidence
    [Fact]
    public void Ported_IncompleteSemantics_DoNotCommitAtTheCompleteSilence()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Final("so I was thinking that"), Stopped(1.0), Score(1.2, 0.1));

        Assert.Equal(Wait, reducer.Reduce(Silent(1.3, since: 1.0)));
        Assert.Equal(Wait, reducer.Reduce(Silent(1.6, since: 1.0)));
    }

    // EndpointReducerTests.Complete_semantics_prepare_exactly_one_handoff_intent
    [Fact]
    public void Ported_CompleteSemantics_CommitExactlyOnce_UntilReset()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Final("what are your hours"), Score(1.2, 0.9));

        var decisions = Feed(reducer, Silent(1.3, since: 1.0), Silent(1.4, since: 1.0), Final("what are your hours"));
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal([Commit, Wait, Wait], decisions);
        Assert.Equal(Wait, reducer.Tick());
        Assert.Null(reducer.DueIn);

        reducer.Reset();
        Assert.Equal(Commit, reducer.Reduce(Final("and on Sunday")));
    }

    // EndpointReducerTests.Authority_sequence_deadline_capacity_and_terminal_states_fail_closed (deadline and terminal parts)
    [Fact]
    public void Ported_ADeadlineNotYetDue_ChangesNothing_AndADecidedTurnStaysDecided()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Interim("hi"), Stopped(1.0), Score(1.2, 0.9), Silent(1.3, since: 1.0));
        var due = reducer.DueIn;

        _time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(Wait, reducer.Tick());
        Assert.Equal(due - TimeSpan.FromMilliseconds(100), reducer.DueIn);
        _time.Advance(due!.Value);
        Assert.Equal(Commit, reducer.Tick());
        Assert.Equal(Wait, reducer.Tick());
        Assert.Equal(Wait, reducer.Reduce(Final("hi there")));
    }

    // EndpointReducerTests.Reducer_is_deterministic_for_non_identity_creating_transitions
    [Fact]
    public void Ported_TheSameEvidenceAndClock_GiveTheSameDecisions()
    {
        TurnEvidence[] script =
        [
            Started(0), Interim("I'd like"), Stopped(0.8), Score(1.0, 0.3), Started(1.1), Final("I'd like a table"),
            Stopped(2.0), Score(2.2, 0.8), Silent(2.3, since: 2.0), Interim("for two"), Silent(2.5, since: 2.0)
        ];
        string Run()
        {
            var time = new ManualTimeProvider();
            var reducer = new EndOfTurnReducer(new VoiceTurnSettings(), time);
            var log = new List<string>();
            foreach (var item in script)
            {
                log.Add($"{reducer.Reduce(item)}:{reducer.DueIn}");
                time.Advance(TimeSpan.FromMilliseconds(50));
                log.Add($"{reducer.Tick()}:{reducer.DueIn}");
            }
            return string.Join(",", log);
        }

        Assert.Equal(Run(), Run());
    }

    // SemanticAssessmentTests.Independent_axes_coexist_without_collapsing_backchannel_into_completion
    [Theory]
    [InlineData("Mm-hm.", true)]
    [InlineData("uh huh", true)]
    [InlineData("Right.", true)]
    [InlineData("Okay, okay", true)]
    [InlineData("Got it!", true)]
    [InlineData("Right, so what about Tuesday?", false)]
    [InlineData("Okay, book it.", false)]
    [InlineData("", false)]
    public void Ported_ABackchannelIsNotCompletion(string text, bool backchannel) =>
        Assert.Equal(backchannel, Backchannels.IsBackchannel(text));

    // TranscriptFinalityTests.Provider_finality_requires_scope_and_source_guaranteed_immutability:
    // an interim (volatile) transcript never stands in for a final before the wait runs out.
    [Fact]
    public void Ported_AnInterim_IsNotFinal()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Stopped(1.0), Score(1.2, 0.9));

        Assert.Equal(Wait, reducer.Reduce(Interim("hello")));
        Assert.Equal(Wait, reducer.Reduce(Silent(1.5, since: 1.0)));
        Assert.Equal(Commit, reducer.Reduce(Final("hello")));
    }

    // TranscriptFinalityTests / pipecat: an interim after a final means more is coming; the final no longer covers the speech.
    [Fact]
    public void Ported_AnInterimAfterAFinal_ReopensTheWait()
    {
        var reducer = Reducer();
        Feed(reducer, Started(0), Final("I want a pizza"), Interim("and a"), Stopped(1.0), Score(1.2, 0.9));

        Assert.Equal(Wait, reducer.Reduce(Silent(1.3, since: 1.0)));
        Assert.Equal(Commit, reducer.Reduce(Final("and a coke")));
    }
}

/// <summary>The pending turn's text, ported from the transcript assembler and observation scenarios.</summary>
public sealed class CallerTurnTextTests
{
    private static CallerTranscript T(string text, bool final, string id = "m1") => new(id, text, final, TimeSpan.Zero);

    // TranscriptAssemblerTests.Open_append_correct_retract_and_finality_are_revision_bound
    [Fact]
    public void Ported_AnInterimReplacesTheInterimBeforeIt_AndAFinalClosesTheUtterance()
    {
        var turn = new CallerTurnText();
        turn.Add(T("hello", false));
        turn.Add(T("hello wor", false));
        Assert.Equal("hello wor", turn.Text);
        Assert.True(turn.EndsWithInterim);

        turn.Add(T("hello world", true));
        Assert.Equal("hello world", turn.Text);
        Assert.False(turn.EndsWithInterim);

        turn.Add(T("how are", false, "m2"));
        Assert.Equal("hello world how are", turn.Text);
        turn.Add(T("how are you", true, "m2"));
        Assert.Equal("hello world how are you", turn.Text);
        Assert.Equal("m1", turn.MessageId);
    }

    // TranscriptAssemblerTests.Duplicate_is_idempotent_and_same_sequence_different_digest_fences_source
    [Fact]
    public void Ported_ARepeatedFinal_IsTakenOnce()
    {
        var turn = new CallerTurnText();
        turn.Add(T("book it", true));
        turn.Add(T("book it", true));
        Assert.Equal("book it", turn.Text);
    }

    // TranscriptObservationTests.Equal_text_does_not_collapse_distinct_observations_or_sources
    [Fact]
    public void Ported_EqualTextFromAnotherUtterance_IsKept()
    {
        var turn = new CallerTurnText();
        turn.Add(T("yes", true, "m1"));
        turn.Add(T("yes", true, "m2"));
        Assert.Equal("yes yes", turn.Text);
    }

    // TranscriptObservationTests.Text_is_normalized_owned_and_bound_to_expected_revision
    [Fact]
    public void Ported_TextIsTrimmedAndNormalized()
    {
        var turn = new CallerTurnText();
        turn.Add(T("  café ", true));
        Assert.Equal("café", turn.Text);
        turn.Add(T("   ", false));
        turn.Add(T("", true, "m2"));
        Assert.Equal("café", turn.Text);
    }

    [Fact]
    public void ALateFinal_OfAnUtteranceAlreadySent_IsDropped()
    {
        var turn = new CallerTurnText();
        Assert.True(turn.Add(T("I want piz", false, "m1")));
        Assert.Equal("m1", turn.MessageId);
        turn.Sent();
        Assert.True(turn.IsEmpty);

        Assert.False(turn.Add(T("I want pizza", true, "m1")));
        Assert.True(turn.IsEmpty);
        Assert.Null(turn.MessageId);
    }

    [Fact]
    public void ALateFinal_OfACommitAlreadySent_IsDropped_AndLaterSpeechIsKept()
    {
        var turn = new CallerTurnText();
        turn.CommitRequested("c1");
        Assert.True(turn.Add(T("I want piz", false, "m1")));
        turn.Sent();

        Assert.False(turn.Add(new CallerTranscript("m9", "I want pizza", true, TimeSpan.Zero, "c1")));
        Assert.True(turn.IsEmpty);
        Assert.True(turn.Add(new CallerTranscript("m2", "and a coke", true, TimeSpan.Zero, "c2")));
        Assert.Equal("and a coke", turn.Text);
        Assert.Equal("m2", turn.MessageId);
    }

    [Fact]
    public void AnEmptyCommitAnswer_AddsNoText()
    {
        var turn = new CallerTurnText();
        Assert.True(turn.Add(new CallerTranscript("e1", "", true, TimeSpan.Zero, "c1")));
        Assert.True(turn.IsEmpty);
        Assert.Null(turn.MessageId);
    }
}
