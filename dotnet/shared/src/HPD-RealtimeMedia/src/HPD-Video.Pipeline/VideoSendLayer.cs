#nullable enable

using HPD.Buffers;
using HPD.Media.Rtp.Video;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

/// <summary>What the sending half keeps of one encoding of its sender: its encoder, its packetizer and where its stream stands.</summary>
internal sealed class VideoSendLayer(int index, IRtpVideoPacketizer packetizer, IByteBufferPool? buffers)
{
    public int Index { get; } = index;

    // Guarded by the half's gate.

    /// <summary>Whether the size is sent: the allocator gives it something and no reason holds it off.</summary>
    public bool On;

    /// <summary>A broken stream takes no delta before a keyframe.</summary>
    public bool Broken = true;

    public bool Requested;

    /// <summary>A forced keyframe is made even while one is queued: a full intra request, or a new configuration.</summary>
    public bool Forced;

    /// <summary>No encoder takes the size, or the peer cannot receive it: it waits for nothing.</summary>
    public bool Unusable;

    public uint Ssrc;

    public readonly VideoSendEncodingStatistics Statistics = new();

    public VideoQualityLimitationReason Limitation;

    public long LimitationSince;

    // Only the stepping thread is here.

    public IRtpVideoPacketizer Packetizer = packetizer;

    public readonly RtpDependencyDescriptorWriter Descriptor = new();

    public IVideoEncoder? Encoder;

    public VideoEncoderSetting Setting;

    /// <summary>The mode of the encoder there is, which may have fewer layers than were asked for.</summary>
    public VideoScalabilityMode Mode;

    public VideoEncoderSetting? Refused;

    public long GivenBitrate;

    public double GivenFrameRate;

    public VideoRotation SentRotation;

    /// <summary>The buffers of this size's picture.</summary>
    public readonly VideoFramePreparer Preparer = new(buffers);

    /// <summary>The source's time from which a frame is taken again, when the size has a lower frame rate than another.</summary>
    public TimeSpan? FrameDue;

    public TimeSpan? Took;

    public bool OffForProcessor;

    public bool OffTooSmall;

    // Of the frame being encoded.
    public VideoSize Fitted;
    public VideoSize Scaled;
    public double Scale;
    public double AskedFrameRate;
    public double FrameRate;
    public bool Encode;
    public bool Needed;
    public VideoFrame Picture;
    public TimeSpan ScaleTook;

    public bool NeedsKeyFrame => Broken || Requested || Forced;
}

/// <summary>What an encoder is configured for.</summary>
internal readonly record struct VideoEncoderSetting(
    EncodedVideoFormat Format,
    int Width,
    int Height,
    double FrameRate,
    VideoScalabilityMode Mode,
    VideoEncoderLimits Limits,
    int Unit);
