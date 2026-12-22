#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Video.Codecs.OpenH264;

/// <summary>Lifecycle and error logs, event IDs 7350 to 7399. Nothing is logged per frame, and no payload ever.</summary>
internal static partial class OpenH264Log
{
    [LoggerMessage(EventId = 7350, Level = LogLevel.Information, Message = "Loaded OpenH264 {Version}.")]
    public static partial void LibraryLoaded(ILogger logger, string version);

    [LoggerMessage(EventId = 7351, Level = LogLevel.Warning, Message = "The OpenH264 library was refused: {Reason}")]
    public static partial void LibraryRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 7352, Level = LogLevel.Debug, Message = "H.264 encoder configured: {Width}x{Height} at {FrameRate} fps, {Mode}.")]
    public static partial void EncoderConfigured(ILogger logger, int width, int height, double frameRate, H264PacketizationMode mode);

    [LoggerMessage(EventId = 7353, Level = LogLevel.Warning, Message = "H.264 encoder configuration refused: {Reason}")]
    public static partial void EncoderRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 7354, Level = LogLevel.Error, Message = "The OpenH264 encoder failed to {Operation}: {Status}.")]
    public static partial void EncoderFailed(ILogger logger, string operation, VideoCodecStatus status);

    [LoggerMessage(EventId = 7355, Level = LogLevel.Debug, Message = "An H.264 keyframe is being forced.")]
    public static partial void KeyFrameForced(ILogger logger);

    [LoggerMessage(EventId = 7356, Level = LogLevel.Debug, Message = "H.264 decoder opened.")]
    public static partial void DecoderOpened(ILogger logger);

    [LoggerMessage(EventId = 7357, Level = LogLevel.Warning, Message = "H.264 decoding failed with state {State}; a keyframe is needed.")]
    public static partial void DecodeFailed(ILogger logger, OpenH264DecodingState state);

    [LoggerMessage(EventId = 7358, Level = LogLevel.Debug, Message = "H.264 {Codec} closed.")]
    public static partial void CodecClosed(ILogger logger, string codec);

    [LoggerMessage(EventId = 7359, Level = LogLevel.Warning, Message = "H.264 stream refused before decoding: {Reason}.")]
    public static partial void StreamRefused(ILogger logger, string reason);
}
