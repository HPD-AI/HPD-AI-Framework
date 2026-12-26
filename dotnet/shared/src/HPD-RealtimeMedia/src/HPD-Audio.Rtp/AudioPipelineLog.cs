#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Audio.Rtp;

/// <summary>
/// Log events of <see cref="AudioPipeline"/>, category <c>HPD.Audio.Rtp.AudioPipeline</c>; loggers come from
/// <see cref="AudioPipelineOptions.LoggerFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Event ids.</b> RTP audio owns the event id range 5200-5399; no other package uses it. 5200-5299 are the pipeline's
/// lifecycle and renegotiation, 5300-5399 its media pipeline. The ids of the events that belonged to the RTP session before
/// the RTP transport existed (keying, path and remote changes, the media timeout, expired keys) are retired: the transport logs
/// them in 5800-5899.
/// </para>
/// <para>
/// <b>Levels.</b> Debug reports the pipeline starting and stopping, renegotiated media, and a remote stream that restarted its
/// sequence or timestamp space. No event is written per packet: each event is written once per occurrence of a condition.
/// </para>
/// <para>
/// <b>Personal data and secrets.</b> Nothing about a peer's address or keys is written.
/// </para>
/// </remarks>
internal static partial class AudioPipelineLog
{
    /// <summary>The category of <see cref="AudioPipeline"/>.</summary>
    public const string Category = "HPD.Audio.Rtp.AudioPipeline";

    [LoggerMessage(EventId = 5200, EventName = "AudioPipelineStarted", Level = LogLevel.Debug,
        Message = "Audio pipeline started (receiving {CanReceive}, sending {CanSend}, {ReceiverCount} receivers).")]
    public static partial void Started(ILogger logger, bool canReceive, bool canSend, int receiverCount);

    [LoggerMessage(EventId = 5202, EventName = "AudioPipelineStopped", Level = LogLevel.Debug,
        Message = "Audio pipeline stopped: {ReceivedPackets} RTP packets received, {DroppedPackets} dropped.")]
    public static partial void Stopped(ILogger logger, long receivedPackets, long droppedPackets);

    [LoggerMessage(EventId = 5206, EventName = "AudioPipelineMediaMapUpdated", Level = LogLevel.Debug,
        Message = "Audio pipeline: renegotiated media applied (receiving {CanReceive}, sending {CanSend}).")]
    public static partial void MediaMapUpdated(ILogger logger, bool canReceive, bool canSend);

    [LoggerMessage(EventId = 5207, EventName = "AudioPipelineMediaMapRejected", Level = LogLevel.Debug,
        Message = "Audio pipeline: renegotiated media changes the sending codec; it needs a new pipeline.")]
    public static partial void MediaMapRejected(ILogger logger);

    [LoggerMessage(EventId = 5301, EventName = "AudioPipelinePacingFailed", Level = LogLevel.Warning,
        Message = "Audio pipeline: sending scheduled audio failed; it is tried again with the next tick.")]
    public static partial void PacingFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5300, EventName = "AudioPipelineStreamResynchronized", Level = LogLevel.Debug,
        Message = "Audio pipeline: the remote stream restarted its sequence numbers or timestamps on the same SSRC; the jitter buffer resynchronized ({Resyncs} so far).")]
    public static partial void StreamResynchronized(ILogger logger, long resyncs);
}
