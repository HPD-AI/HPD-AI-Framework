namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Where a call's pipeline publishes events: the conversation thread of the call's channel. Durable events are committed
/// before this returns; live-only events only reach observers.
/// </summary>
internal interface IVoiceEventSink
{
    /// <summary>Publishes <paramref name="evt"/> on the call's conversation thread.</summary>
    ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken = default);
}
