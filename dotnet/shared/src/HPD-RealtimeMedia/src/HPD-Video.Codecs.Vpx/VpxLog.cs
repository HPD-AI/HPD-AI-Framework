#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Video.Codecs.Vpx;

/// <summary>Event ids 7300 to 7349. Lifecycle and errors only: nothing per frame, and never a payload.</summary>
internal static partial class VpxLog
{
    [LoggerMessage(EventId = 7300, EventName = "VpxLibraryLoaded", Level = LogLevel.Debug, Message = "Loaded {Implementation}.")]
    public static partial void LibraryLoaded(ILogger logger, string implementation);

    [LoggerMessage(EventId = 7301, EventName = "VpxLibraryRefused", Level = LogLevel.Warning, Message = "libvpx was not loaded: {Reason}")]
    public static partial void LibraryRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 7302, EventName = "Vp8EncoderConfigured", Level = LogLevel.Debug,
        Message = "VP8 encoder configured: {Width}x{Height} at {FrameRate} frames per second, {Threads} threads.")]
    public static partial void EncoderConfigured(ILogger logger, int width, int height, double frameRate, int threads);

    [LoggerMessage(EventId = 7303, EventName = "Vp8ConfigurationRefused", Level = LogLevel.Warning, Message = "VP8 configuration refused: {Reason}")]
    public static partial void ConfigurationRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 7304, EventName = "Vp8EncodeFailed", Level = LogLevel.Error, Message = "VP8 encoding started to fail: {Status}.")]
    public static partial void EncodeFailed(ILogger logger, VideoCodecStatus status);

    [LoggerMessage(EventId = 7305, EventName = "Vp8RatesRefused", Level = LogLevel.Warning,
        Message = "VP8 encoder refused {Bitrate} bit/s at {FrameRate} frames per second: {Status}.")]
    public static partial void RatesRefused(ILogger logger, long bitrate, double frameRate, VideoCodecStatus status);

    [LoggerMessage(EventId = 7306, EventName = "Vp8DecodeFailed", Level = LogLevel.Debug,
        Message = "VP8 decoding failed ({Status}); waiting for a keyframe.")]
    public static partial void DecodeFailed(ILogger logger, VideoCodecStatus status);

    [LoggerMessage(EventId = 7307, EventName = "Vp8CodecClosed", Level = LogLevel.Debug, Message = "VP8 {Codec} closed.")]
    public static partial void CodecClosed(ILogger logger, string codec);

    [LoggerMessage(EventId = 7308, EventName = "Vp8DecodeSizeRefused", Level = LogLevel.Warning,
        Message = "VP8 keyframe of {Width}x{Height} is beyond the decode limits; refused.")]
    public static partial void DecodeSizeRefused(ILogger logger, int width, int height);
}
