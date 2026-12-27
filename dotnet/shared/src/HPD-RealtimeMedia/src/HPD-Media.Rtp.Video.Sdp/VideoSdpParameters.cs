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
    /// <summary>The most parameter sets a <c>sprop-parameter-sets</c> may list.</summary>
    public const int MaxParameterSets = 32;

    /// <summary>The most bytes the parameter sets of a <c>sprop-parameter-sets</c> may hold together.</summary>
    public const int MaxParameterSetBytes = 4096;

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

    /// <summary>
    /// Reads the parameter sets of the peer's <c>sprop-parameter-sets</c> (RFC 6184 section 8.1) that may be used to decode
    /// what the peer sends: comma-separated base64, each a sequence or picture parameter set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sets are those of the peer's <c>profile-level-id</c>, so they are used only for a stream of that profile and level
    /// (RFC 6184 section 8.2.2). Nothing is returned unless both fmtps name one profile and the level of the peer's direction
    /// is the peer's: this side's level when both allow level asymmetry, the lower of the two otherwise. A sequence
    /// parameter set of another profile or level is left out, and with it the picture parameter sets that refer to it.
    /// </para>
    /// <para>Of sets with one identifier the last listed counts, as in a stream.</para>
    /// </remarks>
    /// <param name="peerFmtp">The fmtp of the format in the peer's description, or null.</param>
    /// <param name="localFmtp">The fmtp of the format in this side's description, or null.</param>
    /// <param name="parameterSets">
    /// The usable sets as NAL units, header byte first: the sequence parameter sets, then the picture parameter sets. Empty
    /// when there are none, none may be used, or the method returns false.
    /// </param>
    /// <returns>
    /// False when an fmtp cannot be read (<see cref="TryReadH264Parameters"/>), or the peer's <c>sprop-parameter-sets</c> is
    /// broken, whether or not it would be used: it lists more than <see cref="MaxParameterSets"/> sets or
    /// <see cref="MaxParameterSetBytes"/> bytes, a part is not base64 or not a parameter set that
    /// <see cref="H264Sps.TryParse"/> or <see cref="H264Pps.TryParse"/> reads, or a picture parameter set refers to a sequence
    /// parameter set that is not listed. An fmtp without the parameter returns true.
    /// </returns>
    public static bool TryReadParameterSets(string? peerFmtp, string? localFmtp, out IReadOnlyList<ReadOnlyMemory<byte>> parameterSets)
    {
        parameterSets = [];
        if (!H264Fmtp.TryRead(peerFmtp, out H264Fmtp peer) || !H264Fmtp.TryRead(localFmtp, out H264Fmtp local))
        {
            return false;
        }

        if (!SdpFormatText.TryGetParameter(peerFmtp, "sprop-parameter-sets", out ReadOnlySpan<char> text))
        {
            return true;
        }

        var sequenceSets = new SortedDictionary<int, (byte[] Unit, H264Sps Sps)>();
        var pictureSets = new SortedDictionary<int, (byte[] Unit, int SpsId)>();
        Span<byte> buffer = stackalloc byte[MaxParameterSetBytes];
        int used = 0;
        int count = 0;
        foreach (Range part in text.Split(','))
        {
            // A part that does not fit in what is left of the buffer fails to decode, which is the byte limit.
            if (++count > MaxParameterSets ||
                !Convert.TryFromBase64Chars(text[part], buffer[used..], out int length) ||
                length == 0)
            {
                return false;
            }

            ReadOnlySpan<byte> unit = buffer.Slice(used, length);
            used += length;
            if (H264Sps.TryParse(unit, out H264Sps sps))
            {
                sequenceSets[sps.Id] = (unit.ToArray(), sps);
            }
            else if (H264Pps.TryParse(unit, out H264Pps pps))
            {
                pictureSets[pps.Id] = (unit.ToArray(), pps.SpsId);
            }
            else
            {
                return false;
            }
        }

        foreach ((_, int spsId) in pictureSets.Values)
        {
            if (!sequenceSets.ContainsKey(spsId))
            {
                return false;
            }
        }

        if (peer.Profile != local.Profile || H264Fmtp.CommonLevel(peer, local, local.Level) != peer.Level)
        {
            return true;
        }

        var usable = new List<ReadOnlyMemory<byte>>();
        foreach ((byte[] unit, H264Sps sps) in sequenceSets.Values)
        {
            if (Matches(sps, peer))
            {
                usable.Add(unit);
            }
        }

        foreach ((byte[] unit, int spsId) in pictureSets.Values)
        {
            if (Matches(sequenceSets[spsId].Sps, peer))
            {
                usable.Add(unit);
            }
        }

        parameterSets = usable;
        return true;

        static bool Matches(in H264Sps sps, in H264Fmtp fmtp) => sps.Profile == fmtp.Profile && sps.Level == fmtp.Level;
    }

    private static long? ReadPositive(string? fmtp, string name, long maximum) =>
        SdpFormatText.TryGetParameter(fmtp, name, out ReadOnlySpan<char> text) &&
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) &&
        value > 0 && value <= maximum
            ? value
            : null;
}
