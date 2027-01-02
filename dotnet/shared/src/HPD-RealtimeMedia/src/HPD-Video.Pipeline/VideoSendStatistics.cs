#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Pipeline;

/// <summary>Why the video sent is less than it could be (W3C webrtc-stats <c>qualityLimitationReason</c>).</summary>
public enum VideoQualityLimitationReason
{
    /// <summary>Nothing limits it.</summary>
    None = 0,

    /// <summary>The bitrate lowered the size or the frame rate.</summary>
    Bandwidth = 1,

    /// <summary>The encoder is slower than the source.</summary>
    Cpu = 2,

    /// <summary>The peer's limits lowered the size or the frame rate.</summary>
    Other = 3
}

/// <summary>The statistics of the sending side of a video pipeline, by the names and definitions of W3C webrtc-stats.</summary>
public sealed record VideoSendStatistics
{
    /// <summary>Gets the frames the application wrote.</summary>
    public long FramesCaptured { get; internal set; }

    /// <summary>Gets the frames a newer one replaced before they were encoded.</summary>
    public long FramesSkippedReplaced { get; internal set; }

    /// <summary>Gets the frames a newer one replaced while sending was paused.</summary>
    public long FramesSkippedPaused { get; internal set; }

    /// <summary>Gets the frames skipped because the pacer held too much video, or a keyframe had yet to leave it.</summary>
    public long FramesSkippedQueue { get; internal set; }

    /// <summary>Gets the frames skipped to hold the frame rate.</summary>
    public long FramesSkippedFrameRate { get; internal set; }

    /// <summary>
    /// Gets the frames of which no encoder produced any size: it dropped them to hold its rate, it failed, or the frame is too
    /// small to encode.
    /// </summary>
    public long FramesSkippedEncoder { get; internal set; }

    /// <summary>Gets what was made of the frames for each encoding of the sender, in the order of its encodings.</summary>
    public IReadOnlyList<VideoSendEncodingStatistics> Encodings { get; internal set; } = [];
}

/// <summary>The statistics of one encoding, a size, of the sending side of a video pipeline.</summary>
public sealed record VideoSendEncodingStatistics
{
    /// <summary>Gets the encoding's rid, or null when the sender has one encoding.</summary>
    public string? Rid { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the size is being sent: its encoding is active, no reason holds it off
    /// (<see cref="HPD.Media.RtpTransport.RtpSender.IsSuspended"/>) and the bit rate carries it.
    /// </summary>
    public bool Active { get; internal set; }

    /// <summary>Gets the frames the encoder produced, repeats of a still source included.</summary>
    public long FramesEncoded { get; internal set; }

    /// <summary>Gets the keyframes among <see cref="FramesEncoded"/>.</summary>
    public long KeyFramesEncoded { get; internal set; }

    /// <summary>Gets the frames of which every packet was queued to be sent.</summary>
    public long FramesSent { get; internal set; }

    /// <summary>Gets the encoded frames at least 2.5 times the average size the target bitrate and frame rate give.</summary>
    public long HugeFramesSent { get; internal set; }

    /// <summary>Gets the width of the last encoded frame.</summary>
    public int FrameWidth { get; internal set; }

    /// <summary>Gets the height of the last encoded frame.</summary>
    public int FrameHeight { get; internal set; }

    /// <summary>Gets the scalability mode of the encoder.</summary>
    public VideoScalabilityMode ScalabilityMode { get; internal set; }

    /// <summary>Gets the rate the encoder was last given, in bit/s.</summary>
    public long TargetBitrate { get; internal set; }

    /// <summary>Gets the time spent in the encoder.</summary>
    public TimeSpan TotalEncodeTime { get; internal set; }

    /// <summary>Gets what limits the video now.</summary>
    public VideoQualityLimitationReason QualityLimitationReason { get; internal set; }

    /// <summary>Gets the time nothing limited the video.</summary>
    public TimeSpan QualityLimitationNoneDuration { get; internal set; }

    /// <summary>Gets the time the bitrate limited the video.</summary>
    public TimeSpan QualityLimitationBandwidthDuration { get; internal set; }

    /// <summary>Gets the time the encoder's speed limited the video.</summary>
    public TimeSpan QualityLimitationCpuDuration { get; internal set; }

    /// <summary>Gets the time the peer's limits limited the video.</summary>
    public TimeSpan QualityLimitationOtherDuration { get; internal set; }
}
