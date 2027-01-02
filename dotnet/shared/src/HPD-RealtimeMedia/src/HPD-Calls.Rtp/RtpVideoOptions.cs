#nullable enable

using HPD.Audio.Primitives;
using HPD.Video.Codecs;
using HPD.Video.Pipeline;

namespace HPD.Calls.Rtp;

/// <summary>
/// The options of the sound of a shared screen (<see cref="Call.ScreenAudio"/>). The voice's options
/// (<see cref="CallOptions.Audio"/>) never apply to it: a sink for speech recognition must not get the sound of a video. It has
/// no phone keys, so it is a type of its own.
/// </summary>
public sealed record ScreenAudioOptions
{
    /// <summary>
    /// Gets a sink that receives the decoded sound directly, with no copy and no queue, on the call's media loop; frames are
    /// valid only during the call. When set, <see cref="CallAudio.Inbound"/> of <see cref="Call.ScreenAudio"/> is already
    /// completed. Frames are 48 kHz stereo on a LiveKit call, and on a browser call that has Opus.
    /// </summary>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many decoded frames <see cref="CallAudio.Inbound"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>
    /// Gets how the sound this side sends is encoded: music by default. A new <see cref="AudioEncodingOptions"/> is for
    /// speech, so adjust this one with <c>with { ... }</c>.
    /// </summary>
    public AudioEncodingOptions Encoding { get; init; } = new() { Content = AudioContent.Music };

    /// <summary>Checks the values.</summary>
    /// <exception cref="ArgumentException">A value is invalid; the message names it.</exception>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(InboundFrameCapacity, "options.Video.ScreenAudio.InboundFrameCapacity");
        ArgumentNullException.ThrowIfNull(Encoding, "options.Video.ScreenAudio.Encoding");
        Encoding.Validate();
    }
}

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
    /// Gets the order in which <see cref="Call.Video"/> tries the codecs, or null for the order of <see cref="Codecs"/>. A codec that is
    /// not named comes after those that are, and one the factory does not have is passed over. The peer may not take the first.
    /// </summary>
    /// <remarks>The order is for both directions of a call between two: a media section of SDP has one.</remarks>
    public IReadOnlyList<VideoEncoding>? CodecPreference { get; init; }

    /// <summary>
    /// Gets the order in which <see cref="Call.Screen"/> tries the codecs, as <see cref="CodecPreference"/> does for the camera. The default
    /// puts AV1 first: it has tools for text and for pictures that move as a whole, and is many times sharper at the same bitrate.
    /// </summary>
    public IReadOnlyList<VideoEncoding>? ScreenCodecPreference { get; init; } = [VideoEncoding.Av1];

    /// <summary>
    /// Gets how <see cref="Call.Video"/> is sent. Its <see cref="VideoSendOptions.PlayoutDelay"/> must be null: any maximum
    /// the sender states caps what a browser may add to keep the lips in step with the voice.
    /// </summary>
    public VideoSendOptions Send { get; init; } = new();

    /// <summary>Gets how <see cref="Call.Screen"/> is sent. Its content hint, when null, is <see cref="VideoContentHint.Detail"/>.</summary>
    public VideoSendOptions ScreenSend { get; init; } = new();

    /// <summary>
    /// Gets what every call asks to receive of <see cref="Call.Video"/> at first; the application changes it per call with
    /// <see cref="CallVideo.ReceiveRequest"/>.
    /// </summary>
    public VideoReceiveRequest Receive { get; init; } = VideoReceiveRequest.Full;

    /// <summary>Gets what every call asks to receive of <see cref="Call.Screen"/> at first.</summary>
    public VideoReceiveRequest ScreenReceive { get; init; } = VideoReceiveRequest.Full;

    /// <summary>
    /// Gets the options of the sound of a shared screen (<see cref="Call.ScreenAudio"/>), which goes with the video; null turns
    /// it off. On by default. It is carried by browser (WebRTC) and LiveKit calls.
    /// </summary>
    public ScreenAudioOptions? ScreenAudio { get; init; } = new();

    /// <summary>
    /// Gets how long after the last read a video counts as unread: the other side is then told to send nothing and nothing is
    /// decoded. The default is 60 s; null means never. Until the first read it is unread whatever this says.
    /// </summary>
    public TimeSpan? UnreadTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets when received frames are delivered. The default is <see cref="VideoPlayout.Immediate"/>.</summary>
    public VideoPlayout Playout { get; init; } = VideoPlayout.Immediate;

    /// <summary>Gets how many decoded frames each video holds for a reader before it drops the oldest.</summary>
    public int InboundFrameCapacity { get; init; } = 3;

    /// <summary>
    /// Gets the most the camera and the screen are encoded at together, in bit/s, or null for what each picture's size asks.
    /// While both are sent, the screen has two thirds of it and the camera one third, as their priorities weigh.
    /// </summary>
    public long? MaxBitrate { get; init; }

    /// <summary>Gets what <see cref="Codecs"/> encodes and decodes, in the order that a video tries it.</summary>
    /// <param name="screen">Whether the video is <see cref="Call.Screen"/>, not <see cref="Call.Video"/>.</param>
    public IReadOnlyList<VideoCodecCapability> CapabilitiesInOrder(bool screen)
    {
        IReadOnlyList<VideoCodecCapability> all = Codecs.Capabilities;
        if ((screen ? ScreenCodecPreference : CodecPreference) is not { Count: > 0 } preference)
        {
            return all;
        }

        // A stable sort: what the preference does not tell apart stays in the factory's order.
        return [.. all.OrderBy(capability => RankOf(capability.Encoding))];

        int RankOf(VideoEncoding encoding)
        {
            for (int i = 0; i < preference.Count; i++)
            {
                if (preference[i] == encoding)
                {
                    return i;
                }
            }

            return preference.Count;
        }
    }

    /// <summary>Checks the options, where a bad value is the caller's mistake rather than a failed call later.</summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Codecs, "options.Video.Codecs");
        RequireDefined(CodecPreference, "options.Video.CodecPreference");
        RequireDefined(ScreenCodecPreference, "options.Video.ScreenCodecPreference");
        ArgumentNullException.ThrowIfNull(Send, "options.Video.Send");
        ArgumentNullException.ThrowIfNull(ScreenSend, "options.Video.ScreenSend");
        ArgumentNullException.ThrowIfNull(Playout, "options.Video.Playout");
        ArgumentNullException.ThrowIfNull(Receive, "options.Video.Receive");
        ArgumentNullException.ThrowIfNull(ScreenReceive, "options.Video.ScreenReceive");
        if (UnreadTimeout is { } unread && unread <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("options.Video.UnreadTimeout", unread, "The timeout must be above zero, or null for never.");
        }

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

        ScreenAudio?.Validate();
        VideoPipeline.Validate(Send);
        VideoPipeline.Validate(ScreenSend);
    }

    private static void RequireDefined(IReadOnlyList<VideoEncoding>? preference, string name)
    {
        foreach (VideoEncoding encoding in preference ?? [])
        {
            if (!Enum.IsDefined(encoding))
            {
                throw new ArgumentException($"{encoding} is not a video codec.", name);
            }
        }
    }
}
