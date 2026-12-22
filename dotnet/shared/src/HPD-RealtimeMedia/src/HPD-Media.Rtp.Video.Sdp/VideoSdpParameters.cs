#nullable enable

using System.Globalization;
using HPD.Media.Sdp;
using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Sdp;

/// <summary>
/// Reads what the fmtp of a negotiated video format says to the codecs and the depacketiser.
/// </summary>
public static class VideoSdpParameters
{
    /// <summary>
    /// Reads the profile, level, packetization mode and level asymmetry of an H.264 fmtp (RFC 6184 section 8.1). An absent
    /// <c>profile-level-id</c> is the Baseline profile at level 1, an absent <c>packetization-mode</c> is mode 0, and level
    /// asymmetry is allowed only by the value <c>1</c>.
    /// </summary>
    /// <param name="fmtp">The fmtp text, or null for a format with none.</param>
    /// <param name="parameters">The parameters.</param>
    /// <returns>
    /// False for a <c>profile-level-id</c> that is not six hexadecimal digits or names no known profile class or level, and
    /// for a <c>packetization-mode</c> other than 0 or 1.
    /// </returns>
    public static bool TryReadH264Parameters(string? fmtp, out H264Parameters parameters)
    {
        bool read = H264Fmtp.TryRead(fmtp, out H264Fmtp result);
        parameters = result.Parameters;
        return read;
    }

    /// <summary>
    /// Reads the limits on the VP8 sent to a peer from the <c>max-fs</c> and <c>max-fr</c> of the peer's fmtp (RFC 7742
    /// section 6.1). A parameter that is absent, or is not a positive number, limits nothing.
    /// </summary>
    /// <param name="peerFmtp">The fmtp of the format in the peer's description, or null.</param>
    public static VideoEncoderLimits ReadVp8EncoderLimits(string? peerFmtp) => VideoEncoderLimits.FromVp8(
        (int?)ReadPositive(peerFmtp, "max-fs", int.MaxValue),
        (int?)ReadPositive(peerFmtp, "max-fr", int.MaxValue));

    /// <summary>
    /// Reads the limits on the H.264 sent to a peer: those of the level of this direction (ITU-T H.264 Table A-1), with the
    /// peer's <c>max-fs</c>, <c>max-mbps</c> and <c>max-br</c> in place of the level's values where it declares them. The
    /// level is the peer's when both descriptions allow level asymmetry, and the lower of the two otherwise (RFC 6184
    /// section 8.2.2).
    /// </summary>
    /// <param name="peerFmtp">The fmtp of the format in the peer's description, or null.</param>
    /// <param name="localFmtp">The fmtp of the format in this side's description, or null.</param>
    /// <param name="limits">The limits.</param>
    /// <returns>False when either fmtp cannot be read (<see cref="TryReadH264Parameters"/>).</returns>
    public static bool TryReadH264EncoderLimits(string? peerFmtp, string? localFmtp, out VideoEncoderLimits limits)
    {
        if (!H264Fmtp.TryRead(peerFmtp, out H264Fmtp peer) || !H264Fmtp.TryRead(localFmtp, out H264Fmtp local))
        {
            limits = default;
            return false;
        }

        limits = VideoEncoderLimits.FromH264(
            peer.Profile,
            H264Fmtp.CommonLevel(peer, local, peer.Level),
            (int?)ReadPositive(peerFmtp, "max-fs", int.MaxValue),
            ReadPositive(peerFmtp, "max-mbps", long.MaxValue),
            ReadPositive(peerFmtp, "max-br", long.MaxValue));
        return true;
    }

    /// <summary>
    /// Returns whether an H.264 fmtp has <c>sps-pps-idr-in-keyframe</c>, with or without a value: a keyframe of the stream
    /// must then hold its SPS, its PPS and an IDR slice.
    /// </summary>
    /// <param name="fmtp">The fmtp text, or null.</param>
    public static bool RequiresSpsPpsIdrInKeyFrame(string? fmtp) => SdpFormatText.TryGetParameter(fmtp, "sps-pps-idr-in-keyframe", out _);

    private static long? ReadPositive(string? fmtp, string name, long maximum) =>
        SdpFormatText.TryGetParameter(fmtp, name, out ReadOnlySpan<char> text) &&
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) &&
        value > 0 && value <= maximum
            ? value
            : null;
}
