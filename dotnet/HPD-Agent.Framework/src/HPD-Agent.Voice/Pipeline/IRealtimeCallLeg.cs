namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// The call on a realtime model (tracker item 9), used instead of STT, end of turn and outbound speech when the answering
/// agent's resolved transport is <see cref="AgentModelTransportMode.Realtime"/>: run configuration, then agent
/// configuration, then the runtime default, then chat. A configured realtime client never selects it by itself.
/// </summary>
/// <remarks>
/// One realtime session per call. It streams the caller's audio to the run, plays the model's audio live (never
/// journaled), and adds its own <see cref="IPlaybackTracker"/> to the channel for truncation.
/// </remarks>
internal interface IRealtimeCallLeg : IAsyncDisposable
{
    /// <summary>Runs the call on the realtime model until <paramref name="cancellationToken"/> fires (the call ended).</summary>
    Task RunAsync(VoiceCallSetup call, System.Threading.Channels.ChannelReader<InboundAudioFrame> audio, CancellationToken cancellationToken);
}
