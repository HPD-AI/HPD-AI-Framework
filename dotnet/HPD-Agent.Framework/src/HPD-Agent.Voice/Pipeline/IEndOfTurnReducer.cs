namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Decides when the caller's turn ended (tracker item 3). It combines voice activity, end-of-turn scores, STT finality and
/// provider evidence, all as <see cref="TurnEvidence"/> in audio order, and answers each with commit, wait or discard.
/// One instance per call; the session calls it from one task.
/// </summary>
/// <remarks>
/// <para>Commit only on a confirmed end of turn: there is no eager start.</para>
/// <para>
/// Some rules are timed (a silence long enough, the wait for the final transcript), and time passes without evidence.
/// After each call, <see cref="DueIn"/> says when the reducer next needs the clock; the session calls <see cref="Tick"/>
/// then, unless evidence comes first. The reducer reads its own <see cref="TimeProvider"/>, which must be the session's.
/// </para>
/// <para>
/// On <see cref="EndOfTurnDecision.Commit"/> the session sends the turn's final transcripts followed by the latest interim
/// transcript after them, if any: the reducer commits with interim text only when the wait for the final ran out.
/// </para>
/// </remarks>
internal interface IEndOfTurnReducer
{
    /// <summary>Takes one piece of evidence and says what to do with the caller's pending speech.</summary>
    EndOfTurnDecision Reduce(TurnEvidence evidence);

    /// <summary>The clock moved on with no new evidence: says what to do with the caller's pending speech now.</summary>
    /// <remarks>A reducer with no timed rules keeps the default: wait.</remarks>
    EndOfTurnDecision Tick() => EndOfTurnDecision.Wait;

    /// <summary>How long from now until <see cref="Tick"/> is due, or null when no timed rule is pending.</summary>
    /// <remarks>A reducer with no timed rules keeps the default: null.</remarks>
    TimeSpan? DueIn => null;

    /// <summary>Forgets the pending turn, after a commit or a discard.</summary>
    void Reset();
}

/// <summary>What to do with the caller's pending speech.</summary>
internal enum EndOfTurnDecision
{
    /// <summary>Keep listening.</summary>
    Wait,

    /// <summary>The turn ended: send the pending transcript to the channel.</summary>
    Commit,

    /// <summary>It was not a turn (a backchannel, a cough, noise): drop the pending transcript.</summary>
    Discard
}

/// <summary>One piece of end-of-turn evidence, at a position in the call's inbound audio.</summary>
internal abstract record TurnEvidence(TimeSpan Position)
{
    /// <summary>Voice activity started.</summary>
    public sealed record SpeechStarted(TimeSpan Position) : TurnEvidence(Position);

    /// <summary>
    /// The caller is still speaking at <see cref="TurnEvidence.Position"/>: reported about every 100 ms of speech, so
    /// barge-in can measure speech that has not stopped yet.
    /// </summary>
    public sealed record Speaking(TimeSpan Position) : TurnEvidence(Position);

    /// <summary>Voice activity stopped.</summary>
    public sealed record SpeechStopped(TimeSpan Position) : TurnEvidence(Position);

    /// <summary>The caller has been silent for <paramref name="Duration"/>.</summary>
    public sealed record Silence(TimeSpan Position, TimeSpan Duration) : TurnEvidence(Position);

    /// <summary>An end-of-turn model's probability that the turn is complete.</summary>
    public sealed record EndOfTurnScore(TimeSpan Position, double Probability) : TurnEvidence(Position);

    /// <summary>A transcript from the STT leg; <see cref="CallerTranscript.IsFinal"/> is STT finality.</summary>
    public sealed record Transcript(TimeSpan Position, CallerTranscript Text) : TurnEvidence(Position);

    /// <summary>A provider's own end-of-turn signal, such as a streaming STT's end of utterance.</summary>
    public sealed record ProviderEndOfTurn(TimeSpan Position) : TurnEvidence(Position);

    /// <summary>
    /// The STT leg commits the caller's speech that ends at <see cref="TurnEvidence.Position"/> under
    /// <paramref name="CommitId"/> (decision D16): the speech is covered only by the final that names this commit. The
    /// session sends it with the speech stop it belongs to, before it.
    /// </summary>
    public sealed record CommitRequested(TimeSpan Position, string CommitId) : TurnEvidence(Position);
}
