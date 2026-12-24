#nullable enable

using HPD.Video.Codecs;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Pipeline;

/// <summary>The receiving side's messages, event ids 7200-7249. Never a packet, a frame or a payload.</summary>
internal static partial class VideoPipelineLog
{
    [LoggerMessage(EventId = 7200, EventName = "VideoReceiveStarted", Level = LogLevel.Debug,
        Message = "Video pipeline: receiving started ({Playout} playout).")]
    public static partial void ReceiveStarted(ILogger logger, string playout);

    [LoggerMessage(EventId = 7201, EventName = "VideoReceiveStopped", Level = LogLevel.Debug,
        Message = "Video pipeline: receiving stopped after {Received} frames received and {Delivered} delivered.")]
    public static partial void ReceiveStopped(ILogger logger, long received, long delivered);

    [LoggerMessage(EventId = 7202, EventName = "VideoReceiveStreamStarted", Level = LogLevel.Debug,
        Message = "Video pipeline: receiving {Encoding} from SSRC {Ssrc} on payload type {PayloadType}.")]
    public static partial void StreamStarted(ILogger logger, VideoEncoding encoding, uint ssrc, byte payloadType);

    [LoggerMessage(EventId = 7203, EventName = "VideoReceiveSizeChanged", Level = LogLevel.Debug,
        Message = "Video pipeline: the received picture is {Width}x{Height}.")]
    public static partial void SizeChanged(ILogger logger, int width, int height);

    [LoggerMessage(EventId = 7204, EventName = "VideoReceiveWaitingForKeyFrame", Level = LogLevel.Debug,
        Message = "Video pipeline: waiting for a keyframe ({Reason}).")]
    public static partial void WaitingForKeyFrame(ILogger logger, VideoKeyFrameRequestReason reason);

    [LoggerMessage(EventId = 7205, EventName = "VideoReceiveRecovered", Level = LogLevel.Debug,
        Message = "Video pipeline: the picture no longer needs a keyframe.")]
    public static partial void Recovered(ILogger logger);

    [LoggerMessage(EventId = 7206, EventName = "VideoReceiveNoPictureLossIndication", Level = LogLevel.Warning,
        Message = "Video pipeline: the peer did not negotiate 'nack pli' for payload type {PayloadType}; a lost picture returns only by retransmission or the peer's next keyframe.")]
    public static partial void NoPictureLossIndication(ILogger logger, byte payloadType);

    [LoggerMessage(EventId = 7207, EventName = "VideoReceiveSizeRefused", Level = LogLevel.Warning,
        Message = "Video pipeline: the decoder does not take the stream's size ({Width}x{Height}); nothing is asked until a keyframe that may fit begins.")]
    public static partial void SizeRefused(ILogger logger, int width, int height);

    [LoggerMessage(EventId = 7208, EventName = "VideoReceiveStaleParameterSets", Level = LogLevel.Warning,
        Message = "Video pipeline: a keyframe without parameter sets waits, because a lost packet may have carried newer ones.")]
    public static partial void StaleParameterSets(ILogger logger);

    [LoggerMessage(EventId = 7209, EventName = "VideoReceiveNoDecoder", Level = LogLevel.Error,
        Message = "Video pipeline: no decoder for {Encoding}: {Reason}")]
    public static partial void NoDecoder(ILogger logger, VideoEncoding encoding, string reason);

    [LoggerMessage(EventId = 7210, EventName = "VideoReceiveDecoderThrew", Level = LogLevel.Error,
        Message = "Video pipeline: the decoder threw {ExceptionType}; it is logged once until a frame decodes.")]
    public static partial void DecoderThrew(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 7211, EventName = "VideoReceiveSinkThrew", Level = LogLevel.Error,
        Message = "Video pipeline: the sink threw {ExceptionType}; it is logged once until a frame is taken.")]
    public static partial void SinkThrew(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 7212, EventName = "VideoReceiveFailed", Level = LogLevel.Error,
        Message = "Video pipeline: receiving failed with {ExceptionType}.")]
    public static partial void ReceiveFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 7213, EventName = "VideoReceiveMediaMapUpdated", Level = LogLevel.Debug,
        Message = "Video pipeline: the media map was updated (receiving {CanReceive}).")]
    public static partial void MediaMapUpdated(ILogger logger, bool canReceive);
}
