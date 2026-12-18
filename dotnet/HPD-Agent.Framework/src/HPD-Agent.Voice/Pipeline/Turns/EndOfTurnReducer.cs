namespace HPD.Agent.Voice.Pipeline.Turns;

/// <summary>
/// The end-of-turn decision ladder (proposal 7.2, tracker item 3, decisions D14 (a) and D16) over <see cref="VoiceTurnSettings"/>.
/// </summary>
/// <remarks>
/// <para>The rules, for a turn whose speech the VAD heard:</para>
/// <list type="number">
/// <item>While the caller speaks, wait. Speech starting again drops any conclusion reached so far: the score, and which
/// transcript covers the speech (the new speech needs a transcript of its own). Text already heard stays in the turn.</item>
/// <item>When speech stops, the turn is over acoustically after <see cref="VoiceTurnSettings.CompleteSilence"/> if the
/// end-of-turn score (Smart Turn, or a provider's end of turn, which counts as 1) is at least
/// <see cref="VoiceTurnSettings.CompleteThreshold"/>, otherwise after <see cref="VoiceTurnSettings.IncompleteSilence"/>. The
/// score only chooses the silence; with no detector configured there is no score and the longer silence applies. A
/// turn whose latest transcript ends with a hesitation ("um", "uh": <see cref="Fillers"/>) sounds unfinished whatever the
/// score, and waits <see cref="HesitationSilence"/> (twice <see cref="VoiceTurnSettings.IncompleteSilence"/>, 3 s by
/// default, as LiveKit's <c>max_delay</c>): the caller is thinking, not done.</item>
/// <item>A turn over acoustically commits once the final transcript of its latest speech is in. When the STT leg committed
/// that speech (<see cref="TurnEvidence.CommitRequested"/>, manual commit) only the final that names the commit counts;
/// a final of an earlier commit adds its text but does not cover the latest speech. Without a commit (the provider commits
/// on its own) any final that arrives after the speech stopped counts; one that arrives while the caller speaks only adds
/// text. Silence alone never commits while that final is missing: the reducer
/// waits until <see cref="VoiceTurnSettings.TranscriptWait"/> after the end of speech (the position speech stopped at, not
/// when the silence was detected). A final inside the wait commits at once; when the wait runs out the turn commits with
/// the text it has (its finals, then the latest interim text), so a commit whose final never arrives does not hold the
/// turn. When nothing of the latest speech had arrived by then, its first transcript does not send the turn as an
/// interim: the final is on its way (the provider is slow, not silent), so the turn waits for it up to another
/// <see cref="VoiceTurnSettings.TranscriptWait"/> from that interim's arrival, then sends what it has.</item>
/// <item>A turn with no text (STT finalized nothing) is discarded instead of committed.</item>
/// </list>
/// <para>
/// A turn with no speech heard (no VAD) is decided by its transcripts: a final commits at once; an interim waits
/// <see cref="VoiceTurnSettings.TranscriptWait"/> from its arrival for its final, then commits as it is. A final for speech
/// already sent is the session's to drop (<see cref="CallerTurnText"/>), never given to the reducer.
/// </para>
/// <para>
/// Time is audio time: the position of the latest voice-activity evidence (speech, silence, score), carried forward by the
/// <see cref="TimeProvider"/> until the next. Transcript and provider positions come from another clock and do not move it.
/// After a commit or a discard the reducer waits until <see cref="Reset"/>.
/// </para>
/// </remarks>
internal sealed class EndOfTurnReducer : IEndOfTurnReducer
{
    private enum Covered
    {
        None,
        Interim,
        Final
    }

    private readonly VoiceTurnSettings _turn;
    private readonly TimeProvider _time;
    private readonly bool _transcribed;
    private TimeSpan _anchorPosition;
    private long _anchorTimestamp;

    private bool _speaking;
    private TimeSpan? _speechEnd;
    private double? _score;
    private Covered _covered;
    private bool _hasText;
    private string? _awaitedCommit;
    private TimeSpan? _transcriptOnlyUntil;
    private bool _latestHeard;
    private TimeSpan? _lateFinalUntil;
    private bool _hesitating;
    private TimeSpan? _deadline;
    private bool _decided;

    /// <param name="turn">The turn settings.</param>
    /// <param name="timeProvider">The session's clock.</param>
    /// <param name="transcribed">
    /// False for a call with no STT leg (the realtime transport, whose model transcribes the committed audio itself): a
    /// turn over acoustically commits at once, with no wait for a transcript, and is never discarded for lack of text.
    /// </param>
    public EndOfTurnReducer(VoiceTurnSettings turn, TimeProvider? timeProvider = null, bool transcribed = true)
    {
        ArgumentNullException.ThrowIfNull(turn);
        _turn = turn;
        _transcribed = transcribed;
        _time = timeProvider ?? TimeProvider.System;
        _anchorTimestamp = _time.GetTimestamp();
    }

    /// <summary>Audio time now: the latest voice-activity position plus the time since it arrived.</summary>
    internal TimeSpan Now => _anchorPosition + _time.GetElapsedTime(_anchorTimestamp);

    public TimeSpan? DueIn => _deadline is { } deadline
        ? (deadline - Now is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero)
        : null;

    public EndOfTurnDecision Reduce(TurnEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        switch (evidence)
        {
            case TurnEvidence.SpeechStarted started:
                Anchor(started.Position);
                _speaking = true;
                _speechEnd = null;
                _score = null;
                _covered = Covered.None;
                _awaitedCommit = null;
                _transcriptOnlyUntil = null;
                _latestHeard = false;
                _lateFinalUntil = null;
                break;
            case TurnEvidence.CommitRequested commit:
                // The latest speech is covered by this commit's final only, not by a final already in.
                _awaitedCommit = commit.CommitId;
                if (_covered == Covered.Final)
                    _covered = Covered.None;
                return EndOfTurnDecision.Wait; // decided with the speech stop that follows
            case TurnEvidence.SpeechStopped stopped:
                Anchor(stopped.Position);
                if (_speaking)
                {
                    _speaking = false;
                    _speechEnd = stopped.Position;
                    _score = null;
                }
                break;
            case TurnEvidence.Silence silence:
                Anchor(silence.Position);
                break;
            case TurnEvidence.Speaking speaking:
                Anchor(speaking.Position);
                break;
            case TurnEvidence.EndOfTurnScore score:
                Anchor(score.Position);
                if (!_speaking && _speechEnd is not null)
                    _score = Math.Max(_score ?? 0, score.Probability);
                break;
            case TurnEvidence.ProviderEndOfTurn:
                if (!_speaking)
                    _score = 1;
                break;
            case TurnEvidence.Transcript transcript:
                OnTranscript(transcript.Text);
                break;
        }
        return Evaluate();
    }

    public EndOfTurnDecision Tick() => Evaluate();

    /// <summary>The silence a turn ending in a hesitation waits: twice <see cref="VoiceTurnSettings.IncompleteSilence"/>.</summary>
    internal TimeSpan HesitationSilence => _turn.IncompleteSilence * 2;

    public void Reset()
    {
        _latestHeard = false;
        _lateFinalUntil = null;
        _hesitating = false;
        _speechEnd = null;
        _score = null;
        _covered = Covered.None;
        _hasText = false;
        _awaitedCommit = null;
        _transcriptOnlyUntil = null;
        _deadline = null;
        _decided = false;
    }

    private void OnTranscript(CallerTranscript transcript)
    {
        var hasText = !string.IsNullOrWhiteSpace(transcript.Text);
        if (transcript.IsFinal)
        {
            // Awaiting a commit: only its final covers the latest speech; another commit's final just adds text.
            // Without one (the provider commits), a final that arrives while the caller still speaks is of earlier
            // speech: it adds text but does not cover the speech going on.
            if (transcript.CommitId == _awaitedCommit && _awaitedCommit is not null ||
                _awaitedCommit is null && !_speaking)
            {
                _covered = Covered.Final;
                _awaitedCommit = null;
            }
            else if (!hasText)
            {
                return;
            }
        }
        else if (hasText)
            _covered = Covered.Interim; // more is coming: an earlier final no longer covers all of the speech
        else
            return;

        if (hasText)
        {
            _hesitating = Fillers.EndsWithFiller(transcript.Text);
            // The first words of the latest speech, arriving as an interim after the wait for its final ran out: the
            // final is on its way, so the turn gives it another wait from now instead of sending the interim.
            if (!_latestHeard && _covered == Covered.Interim && !_speaking && _speechEnd is { } end &&
                Now >= end + _turn.TranscriptWait)
                _lateFinalUntil = Now + _turn.TranscriptWait;
            if (!transcript.IsFinal || _covered == Covered.Final)
                _latestHeard = true; // a final of an earlier commit is not the latest speech
        }
        _hasText |= hasText;
        if (_covered == Covered.Interim && !_speaking && _speechEnd is null)
            _transcriptOnlyUntil ??= Now + _turn.TranscriptWait;
    }

    private EndOfTurnDecision Evaluate()
    {
        _deadline = null;
        if (_decided || _speaking)
            return EndOfTurnDecision.Wait;

        var now = Now;
        if (_speechEnd is not { } end)
        {
            // No speech heard in this turn: the transcripts decide.
            switch (_covered)
            {
                case Covered.Final:
                    return Decide();
                case Covered.Interim when _transcriptOnlyUntil is { } until:
                    if (now >= until)
                        return Decide();
                    _deadline = until;
                    return EndOfTurnDecision.Wait;
                default:
                    return EndOfTurnDecision.Wait;
            }
        }

        var silence = _hesitating ? HesitationSilence
            : _score >= _turn.CompleteThreshold ? _turn.CompleteSilence
            : _turn.IncompleteSilence;
        if (now < end + silence)
        {
            _deadline = end + silence;
            return EndOfTurnDecision.Wait;
        }

        if (!_transcribed)
        {
            _decided = true;
            return EndOfTurnDecision.Commit;
        }

        if (_covered == Covered.Final)
            return Decide();

        var transcriptWait = end + _turn.TranscriptWait;
        if (now < transcriptWait)
        {
            _deadline = transcriptWait;
            return EndOfTurnDecision.Wait;
        }

        // The latest speech's first words came only after the wait ran out, as an interim: wait for their final a little.
        if (_covered == Covered.Interim && _lateFinalUntil is { } lateUntil && now < lateUntil)
        {
            _deadline = lateUntil;
            return EndOfTurnDecision.Wait;
        }

        // The wait ran out: the text the turn has (finals, then the latest interim), or else the first transcript to arrive.
        return _covered == Covered.Interim || _hasText ? Decide() : EndOfTurnDecision.Wait;
    }

    private EndOfTurnDecision Decide()
    {
        _decided = true;
        _deadline = null;
        return _hasText ? EndOfTurnDecision.Commit : EndOfTurnDecision.Discard;
    }

    private void Anchor(TimeSpan position)
    {
        _anchorPosition = position;
        _anchorTimestamp = _time.GetTimestamp();
    }
}
