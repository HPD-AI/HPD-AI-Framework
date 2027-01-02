#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Codecs;

namespace HPD.Video.Pipeline;

/// <summary>
/// What gives way when the bitrate does not carry the video at its size and frame rate (libwebrtc's
/// <c>degradationPreference</c>).
/// </summary>
public enum VideoDegradationPreference
{
    /// <summary>The picture is made smaller and the frame rate kept. The default for <see cref="VideoContentHint.Motion"/>.</summary>
    MaintainFrameRate = 0,

    /// <summary>
    /// The frame rate falls, to no less than 5 frames per second, and the size is kept. The default for
    /// <see cref="VideoContentHint.Detail"/> and <see cref="VideoContentHint.Text"/>.
    /// </summary>
    MaintainResolution = 1,

    /// <summary>Neither changes: the encoder drops frames to hold its rate.</summary>
    MaintainBoth = 2
}

/// <summary>How a video pipeline sends.</summary>
public sealed record VideoSendOptions
{
    /// <summary>
    /// Gets the most sizes a video is sent in (<see cref="VideoSendSizes"/>), 1 to 3. It has effect only where the peer takes several.
    /// </summary>
    public int MaxEncodings { get; init; } = 3;

    /// <summary>
    /// Gets the temporal layers each size is sent in, or null for the route's choice: three in a LiveKit room, whose server can then give a
    /// viewer on a weak path fewer pictures a second, and one between two, where more would only cost quality. An encoder that has fewer
    /// gives those it has. A pipeline that is started without a route reads it from
    /// <see cref="HPD.Media.RtpTransport.RtpEncodingParameters.ScalabilityMode"/>.
    /// </summary>
    public VideoScalabilityMode? ScalabilityMode { get; init; }

    /// <summary>Gets the most frames a second the encoder is given; frames beyond it are dropped before it.</summary>
    public double MaxFrameRate { get; init; } = 30;

    /// <summary>
    /// Gets what the video shows, which tunes the encoder and chooses the default <see cref="Degradation"/>, or null for the
    /// default of what is sent: <see cref="VideoContentHint.Motion"/> for a pipeline and for a call's camera,
    /// <see cref="VideoContentHint.Detail"/> for a call's screen.
    /// </summary>
    public VideoContentHint? ContentHint { get; init; }

    /// <summary>Gets what gives way when the bitrate is low, or null to choose by <see cref="ContentHint"/>.</summary>
    public VideoDegradationPreference? Degradation { get; init; }

    /// <summary>Gets the frames from one periodic keyframe to the next, or null to make keyframes on demand only.</summary>
    public int? KeyFrameInterval { get; init; }

    /// <summary>
    /// Gets the playout delay the receiver is asked to keep, or null to ask for none. It is written when the
    /// <c>playout-delay</c> extension is negotiated.
    /// </summary>
    public RtpPlayoutDelay? PlayoutDelay { get; init; }

    /// <summary>Gets the most queued video the pipeline encodes behind: while the pacer holds more, frames are skipped.</summary>
    public TimeSpan MaxSendQueue { get; init; } = TimeSpan.FromMilliseconds(250);

    internal bool IsScreenContent => EffectiveContentHint != VideoContentHint.Motion;

    internal VideoContentHint EffectiveContentHint => ContentHint ?? VideoContentHint.Motion;

    internal VideoDegradationPreference EffectiveDegradation => Degradation ??
        (EffectiveContentHint == VideoContentHint.Motion ? VideoDegradationPreference.MaintainFrameRate : VideoDegradationPreference.MaintainResolution);

    internal void Validate()
    {
        if (MaxEncodings is < 1 or > 3)
        {
            throw new ArgumentOutOfRangeException("options.Send.MaxEncodings", MaxEncodings, "A video is sent in 1 to 3 sizes.");
        }

        if (!(MaxFrameRate > 0) || double.IsPositiveInfinity(MaxFrameRate))
        {
            throw new ArgumentOutOfRangeException("options.Send.MaxFrameRate", MaxFrameRate, "The frame rate must be a number above zero.");
        }

        if (ScalabilityMode is { } mode && !Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException("options.Send.ScalabilityMode", mode, "The scalability mode is not defined.");
        }

        if (ContentHint is { } hint && !Enum.IsDefined(hint))
        {
            throw new ArgumentOutOfRangeException("options.Send.ContentHint", ContentHint, "The content hint is not defined.");
        }

        if (Degradation is { } degradation && !Enum.IsDefined(degradation))
        {
            throw new ArgumentOutOfRangeException("options.Send.Degradation", degradation, "The degradation preference is not defined.");
        }

        if (KeyFrameInterval is <= 0)
        {
            throw new ArgumentOutOfRangeException("options.Send.KeyFrameInterval", KeyFrameInterval, "The keyframe interval must be above zero.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxSendQueue, TimeSpan.Zero, "options.Send.MaxSendQueue");
    }
}
