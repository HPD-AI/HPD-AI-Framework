namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// The call's speech-to-text (tracker item 4). It transcribes the caller's audio and, for each update, publishes the core
/// <see cref="UserAudioTranscriptDeltaEvent"/>, <see cref="UserAudioTranscriptCompletedEvent"/> or
/// <see cref="UserAudioTranscriptFailedEvent"/> through the event sink it is given before yielding it.
/// </summary>
/// <remarks>
/// On a call the session holds back the leg's transcript updates (delta and completed) and publishes its own, one per
/// caller turn: the turn's text so far under the turn's message id (its first utterance's), then its whole text as
/// completed when the turn is sent or let go. A turn can span several utterances, each with its own id here, and the
/// user message has one id, so readers see one transcript line per user message. Failures are published as the leg
/// gives them.
/// </remarks>
internal interface ISpeechToTextLeg : IAsyncDisposable
{
    /// <summary>Reads <paramref name="audio"/> until it completes and yields the transcripts.</summary>
    IAsyncEnumerable<CallerTranscript> TranscribeAsync(
        System.Threading.Channels.ChannelReader<InboundAudioFrame> audio,
        IVoiceEventSink events,
        CancellationToken cancellationToken);

    /// <summary>
    /// The caller stopped speaking at <paramref name="position"/> (the end of speech the session's turn evidence found,
    /// not the end of the turn). A leg that commits (manual commit, decision D16) commits the audio up to there and
    /// returns the commit's id: the final transcript that answers it carries that <see cref="CallerTranscript.CommitId"/>
    /// (an empty commit is answered by an empty final). A leg whose provider commits on its own, or that is not
    /// transcribing, returns null. <see cref="TimeSpan.MaxValue"/> says that the call ended before all the caller said was final: the leg
    /// still gives the final of what they said, if it comes in time. Never throws for a leg that is not transcribing.
    /// </summary>
    ValueTask<string?> EndOfSpeechAsync(TimeSpan position, CancellationToken cancellationToken) =>
        ValueTask.FromResult<string?>(null);
}

/// <summary>A transcript update of the caller's speech.</summary>
/// <param name="MessageId">The id of the user message the turn becomes.</param>
/// <param name="Text">The text so far of the utterance (a delta), or its final text.</param>
/// <param name="IsFinal">True when STT will not change <paramref name="Text"/> again.</param>
/// <param name="Position">Where in the call's inbound audio the update ends.</param>
/// <param name="CommitId">
/// For a final, the id of the commit it answers (from <see cref="ISpeechToTextLeg.EndOfSpeechAsync"/>); null for a
/// partial and for audio the provider committed on its own. A final with empty text and a commit id says the commit
/// had nothing to transcribe; the leg publishes no event for it.
/// </param>
internal sealed record CallerTranscript(string MessageId, string Text, bool IsFinal, TimeSpan Position, string? CommitId = null);
