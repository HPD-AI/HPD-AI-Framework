#nullable enable

using HPD.Video.Codecs;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Pipeline;

/// <summary>Event ids 7250 to 7299, the sending side. Changes and errors only: nothing per frame, and never a payload.</summary>
internal static partial class VideoPipelineLog
{
    [LoggerMessage(EventId = 7250, EventName = "VideoEncoderConfigured", Level = LogLevel.Information,
        Message = "Sending {Encoding} {Width}x{Height} at up to {FrameRate} frames per second.")]
    public static partial void SendConfigured(ILogger logger, VideoEncoding encoding, int width, int height, double frameRate);

    [LoggerMessage(EventId = 7251, EventName = "VideoSendPaused", Level = LogLevel.Information, Message = "Video sending paused.")]
    public static partial void SendPaused(ILogger logger);

    [LoggerMessage(EventId = 7252, EventName = "VideoSendResumed", Level = LogLevel.Information, Message = "Video sending resumed.")]
    public static partial void SendResumed(ILogger logger);

    [LoggerMessage(EventId = 7253, EventName = "VideoEncoderRefused", Level = LogLevel.Error,
        Message = "No video encoder for {Width}x{Height}: {Reason}")]
    public static partial void EncoderRefused(ILogger logger, int width, int height, string reason);

    [LoggerMessage(EventId = 7254, EventName = "VideoEncodeFailed", Level = LogLevel.Error, Message = "Video encoding started to fail: {Status}.")]
    public static partial void EncodeFailed(ILogger logger, VideoCodecStatus status);

    [LoggerMessage(EventId = 7257, EventName = "VideoEncodeThrew", Level = LogLevel.Error, Message = "The video encoder threw.")]
    public static partial void EncodeThrew(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7255, EventName = "VideoSourceTooSmall", Level = LogLevel.Warning,
        Message = "A {Width}x{Height} video frame is too small to encode; such frames are dropped.")]
    public static partial void SourceTooSmall(ILogger logger, int width, int height);

    [LoggerMessage(EventId = 7258, EventName = "VideoSendStarted", Level = LogLevel.Debug, Message = "Video sending started.")]
    public static partial void SendStarted(ILogger logger);

    [LoggerMessage(EventId = 7259, EventName = "VideoSendStopped", Level = LogLevel.Debug,
        Message = "Video sending stopped: {FramesCaptured} frames written, {FramesSent} sent.")]
    public static partial void SendStopped(ILogger logger, long framesCaptured, long framesSent);

    [LoggerMessage(EventId = 7260, EventName = "VideoSendFailed", Level = LogLevel.Error,
        Message = "Video pipeline: sending failed with {ExceptionType}.")]
    public static partial void SendFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 7261, EventName = "VideoSizeOffProcessor", Level = LogLevel.Information,
        Message = "Video size {Encoding} is off: encoding takes too long.")]
    public static partial void SizeOffProcessor(ILogger logger, int encoding);

    [LoggerMessage(EventId = 7262, EventName = "VideoSizeBackProcessor", Level = LogLevel.Information, Message = "Video size {Encoding} is on again.")]
    public static partial void SizeBackProcessor(ILogger logger, int encoding);

    [LoggerMessage(EventId = 7263, EventName = "VideoSizeSourceTooSmall", Level = LogLevel.Debug,
        Message = "Video size {Encoding} is off while the source is too small for it: {Off}.")]
    public static partial void SizeTooSmall(ILogger logger, int encoding, bool off);

    [LoggerMessage(EventId = 7256, EventName = "VideoFrameNotSent", Level = LogLevel.Debug,
        Message = "An encoded video frame was not sent whole; a keyframe follows.")]
    public static partial void FrameNotSent(ILogger logger);
}
