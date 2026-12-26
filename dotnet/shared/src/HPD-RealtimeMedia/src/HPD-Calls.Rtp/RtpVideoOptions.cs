#nullable enable

using HPD.Video.Codecs;
using HPD.Video.Pipeline;

namespace HPD.Calls.Rtp;

/// <summary>
/// How a call that carries video over RTP sends and receives it: <see cref="Call.Video"/> (a camera, or an avatar) and
/// <see cref="Call.Screen"/>. Video is off unless a call is given these options.
/// </summary>
public sealed record RtpVideoOptions
{
    /// <summary>
    /// Gets the factory that says which video codecs the call offers and accepts, and creates their encoders and decoders.
    /// A factory that reports none, such as a bundled library that does not load on the platform, leaves a call without video.
    /// </summary>
    public required IVideoCodecFactory Codecs { get; init; }

    /// <summary>
    /// Gets how <see cref="Call.Video"/> is sent. Its <see cref="VideoSendOptions.PlayoutDelay"/> must be null: any maximum
    /// the sender states caps what a browser may add to keep the lips in step with the voice.
    /// </summary>
    public VideoSendOptions Send { get; init; } = new();

    /// <summary>Gets how <see cref="Call.Screen"/> is sent. Its content hint, when null, is <see cref="VideoContentHint.Detail"/>.</summary>
    public VideoSendOptions ScreenSend { get; init; } = new();

    /// <summary>Gets when received frames are delivered. The default is <see cref="VideoPlayout.Immediate"/>.</summary>
    public VideoPlayout Playout { get; init; } = VideoPlayout.Immediate;

    /// <summary>Gets how many decoded frames each video holds for a reader before it drops the oldest.</summary>
    public int InboundFrameCapacity { get; init; } = 3;

    /// <summary>
    /// Gets the most the camera and the screen are encoded at together, in bit/s, or null for what each picture's size asks.
    /// While both are sent, the screen has two thirds of it and the camera one third, as their priorities weigh.
    /// </summary>
    public long? MaxBitrate { get; init; }

    /// <summary>Checks the options, where a bad value is the caller's mistake rather than a failed call later.</summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Codecs, "options.Video.Codecs");
        ArgumentNullException.ThrowIfNull(Send, "options.Video.Send");
        ArgumentNullException.ThrowIfNull(ScreenSend, "options.Video.ScreenSend");
        ArgumentNullException.ThrowIfNull(Playout, "options.Video.Playout");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(InboundFrameCapacity, "options.Video.InboundFrameCapacity");
        if (MaxBitrate is <= 0)
        {
            throw new ArgumentOutOfRangeException("options.Video.MaxBitrate", MaxBitrate, "The bit rate must be above zero.");
        }

        if (Send.PlayoutDelay is not null)
        {
            throw new ArgumentException(
                "A camera is sent without a playout delay: a maximum caps what a browser may add for lip sync, and one of up to 500 ms also turns Chrome to low-latency playout. Set it on ScreenSend only.",
                "options.Video.Send.PlayoutDelay");
        }

        VideoPipeline.Validate(Send);
        VideoPipeline.Validate(ScreenSend);
    }
}
