namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Turns the caller's audio into end-of-turn evidence: voice activity, silence and end-of-turn scores (tracker items 2
/// and 3: VAD and Smart Turn behind one source). The session gives each piece to the <see cref="IEndOfTurnReducer"/>
/// together with the STT leg's transcripts.
/// </summary>
internal interface ITurnEvidenceSource : IAsyncDisposable
{
    /// <summary>Reads <paramref name="audio"/> until it completes and yields evidence in audio order.</summary>
    IAsyncEnumerable<TurnEvidence> ReadAsync(
        System.Threading.Channels.ChannelReader<InboundAudioFrame> audio,
        CancellationToken cancellationToken);
}
