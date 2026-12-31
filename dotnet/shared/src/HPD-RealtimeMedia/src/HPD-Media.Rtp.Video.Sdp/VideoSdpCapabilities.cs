#nullable enable

using System.Globalization;
using HPD.Media.Sdp;
using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Sdp;

/// <summary>
/// Describes video codec capabilities as SDP formats, each with its RTCP feedback.
/// </summary>
public static class VideoSdpCapabilities
{
    private const int VideoClockRate = 90000;
    private const int LastPayloadType = 127;

    private static readonly SdpRtcpFeedback[] Feedback =
    [
        new() { Type = "nack" },
        new() { Type = "nack", Parameters = "pli" },
        new() { Type = "ccm", Parameters = "fir" },
        new() { Type = "transport-cc" },
        new() { Type = "goog-remb" }
    ];

    /// <summary>
    /// Gets HPD's H.264 capabilities, in order of preference. Baseline, Constrained Baseline and Main are encoded and
    /// decoded: the encoder writes Constrained Baseline, which a decoder of any of them reads. Constrained High and High are
    /// decoded only.
    /// </summary>
    public static IReadOnlyList<VideoCodecCapability> H264 { get; } = Array.AsReadOnly(
    [
        H264Capability(H264Profile.Baseline, encodes: true),
        H264Capability(H264Profile.ConstrainedBaseline, encodes: true),
        H264Capability(H264Profile.Main, encodes: true),
        H264Capability(H264Profile.ConstrainedHigh, encodes: false),
        H264Capability(H264Profile.High, encodes: false)
    ]);

    /// <summary>
    /// Gets the RTCP feedback of every video format: <c>nack</c>, <c>nack pli</c>, <c>ccm fir</c>,
    /// <c>transport-cc</c> and <c>goog-remb</c> (draft-alvestrand-rmcat-remb-03), which says what the side that lists it can receive.
    /// </summary>
    public static ReadOnlyMemory<SdpRtcpFeedback> RtcpFeedback => Feedback;

    /// <summary>
    /// Creates the formats of capabilities, in their order: one for VP8, and two for an H.264 profile, packetization mode 1
    /// then mode 0, each at level 3.1 with level asymmetry allowed. The first format takes
    /// <paramref name="firstPayloadType"/> and each next one the payload type two above, which leaves the one after each
    /// format for its retransmission. No RTX format is created.
    /// </summary>
    /// <param name="capabilities">The capabilities.</param>
    /// <param name="firstPayloadType">The payload type of the first format.</param>
    /// <exception cref="ArgumentException">A capability cannot be described, or the payload types pass 127.</exception>
    public static SdpMediaFormat[] CreateFormats(IEnumerable<VideoCodecCapability> capabilities, byte firstPayloadType)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var formats = new List<SdpMediaFormat>();
        int payloadType = firstPayloadType;
        foreach (VideoCodecCapability capability in capabilities)
        {
            if (capability.Encoding == VideoEncoding.H264)
            {
                Add(capability, H264PacketizationMode.NonInterleaved);
                Add(capability, H264PacketizationMode.SingleNal);
            }
            else
            {
                Add(capability, H264PacketizationMode.SingleNal);
            }
        }

        return [.. formats];

        void Add(in VideoCodecCapability capability, H264PacketizationMode mode)
        {
            if (payloadType > LastPayloadType)
            {
                throw new ArgumentException("The formats need payload types above 127.", nameof(firstPayloadType));
            }

            formats.Add(CreateFormat(capability, (byte)payloadType, mode));
            payloadType += 2;
        }
    }

    /// <summary>
    /// Creates one format of a capability. An H.264 format is at level 3.1 with level asymmetry allowed.
    /// </summary>
    /// <param name="capability">The capability.</param>
    /// <param name="payloadType">The payload type.</param>
    /// <param name="mode">The H.264 packetization mode; not used for other encodings.</param>
    /// <exception cref="ArgumentException">
    /// The encoding or the H.264 profile is unknown, an H.264 capability names no profile, the mode is unknown, or the
    /// payload type is above 127.
    /// </exception>
    public static SdpMediaFormat CreateFormat(
        in VideoCodecCapability capability,
        byte payloadType,
        H264PacketizationMode mode = H264PacketizationMode.NonInterleaved)
    {
        if (payloadType > LastPayloadType)
        {
            throw new ArgumentException($"The payload type {payloadType} is above 127.", nameof(payloadType));
        }

        (string name, string? fmtp) = capability.Encoding switch
        {
            VideoEncoding.Vp8 => ("VP8", null),
            VideoEncoding.H264 => ("H264", H264FmtpOf(capability.H264Profile, mode)),
            _ => throw new ArgumentException($"The encoding {capability.Encoding} has no SDP format.", nameof(capability)),
        };

        return new SdpMediaFormat
        {
            RtpMap = new SdpRtpMap { PayloadType = payloadType, EncodingName = name, ClockRate = VideoClockRate },
            Fmtp = fmtp,
            RtcpFeedback = Feedback
        };
    }

    private static string H264FmtpOf(H264Profile? profile, H264PacketizationMode mode)
    {
        string bytes = profile switch
        {
            H264Profile.Baseline => "4200",
            H264Profile.ConstrainedBaseline => "42e0",
            H264Profile.Main => "4d00",
            H264Profile.High => "6400",
            H264Profile.ConstrainedHigh => "640c",
            H264Profile.PredictiveHigh444 => "f400",
            _ => throw new ArgumentException("An H.264 capability names a known profile.", nameof(profile)),
        };

        if (mode is not (H264PacketizationMode.SingleNal or H264PacketizationMode.NonInterleaved))
        {
            throw new ArgumentException($"The packetization mode {mode} is not supported.", nameof(mode));
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"level-asymmetry-allowed=1;packetization-mode={(int)mode};profile-level-id={bytes}1f");
    }

    private static VideoCodecCapability H264Capability(H264Profile profile, bool encodes) =>
        new() { Encoding = VideoEncoding.H264, H264Profile = profile, CanEncode = encodes, CanDecode = true };
}
