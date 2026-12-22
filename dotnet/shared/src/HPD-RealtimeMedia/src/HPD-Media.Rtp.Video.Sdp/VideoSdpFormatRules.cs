#nullable enable

using HPD.Media.Sdp;
using HPD.Video.Codecs;

namespace HPD.Media.Rtp.Video.Sdp;

/// <summary>
/// The SDP rules of the video formats: VP8 (RFC 7741 section 6) and H.264 (RFC 6184 section 8). They hold no RTX and no
/// static payload types. A session with audio composes them with the audio rules
/// (<see cref="SdpFormatRules.With(SdpFormatRules)"/>), whose RTX rules then serve both.
/// </summary>
/// <remarks>
/// <c>red</c>, <c>ulpfec</c> and <c>flexfec-03</c> are not formats of <see cref="VideoSdpCapabilities"/>, so an offer of them
/// is left unanswered, and with it an <c>rtx</c> whose <c>apt</c> names one of them: RTX is answered only for an answered
/// primary.
/// </remarks>
public static class VideoSdpFormatRules
{
    /// <summary>
    /// Gets the video rules.
    /// </summary>
    /// <remarks>
    /// <para>
    /// VP8 matches by name and clock rate, and the answer carries the local fmtp: <c>max-fr</c> and <c>max-fs</c> say what
    /// their side receives, so they are never combined with the offer's (RFC 7741 section 6.1). The offer's values bound
    /// what is sent to it (<see cref="VideoSdpParameters.ReadVp8EncoderLimits"/>).
    /// </para>
    /// <para>
    /// H.264 matches by name, clock rate, the profile class of <c>profile-level-id</c> and an equal
    /// <c>packetization-mode</c> (RFC 6184 section 8.2.2). The answer keeps the local parameters in the local order. Its
    /// <c>profile-level-id</c> has the offer's <c>profile_idc</c> and constraint bytes, with the local level when both sides
    /// allow level asymmetry and the lower of the two otherwise; only for level 1b and level 1.1 of the Baseline and Main
    /// profiles does <c>constraint_set3_flag</c> follow the level. <c>packetization-mode</c> and
    /// <c>level-asymmetry-allowed=1</c> are always written, and <c>sprop-parameter-sets</c> never (RFC 7742 section 6.2).
    /// </para>
    /// </remarks>
    public static SdpFormatRules Default { get; } = SdpFormatRules.Empty
        .With("VP8", SdpCodecFormatRules.Instance)
        .With("H264", H264FormatRules.Instance);

    private sealed class H264FormatRules : ISdpFormatRules
    {
        public static H264FormatRules Instance { get; } = new();

        public bool TryMatch(in SdpMediaFormat offered, in SdpMediaFormat local) =>
            SdpFormatText.SameEncoding(offered.RtpMap, local.RtpMap) &&
            H264Fmtp.TryRead(offered.Fmtp, out H264Fmtp theirs) &&
            H264Fmtp.TryRead(local.Fmtp, out H264Fmtp ours) &&
            theirs.Profile == ours.Profile &&
            theirs.Mode == ours.Mode;

        public bool AnswerFmtp(in SdpMediaFormat offered, in SdpMediaFormat local, out string? fmtp)
        {
            if (!H264Fmtp.TryRead(offered.Fmtp, out H264Fmtp theirs) || !H264Fmtp.TryRead(local.Fmtp, out H264Fmtp ours))
            {
                fmtp = null;
                return false;
            }

            string? profileLevelId = theirs.HasProfileLevelId || ours.HasProfileLevelId
                ? theirs.ProfileLevelIdAt(H264Fmtp.CommonLevel(theirs, ours, ours.Level))
                : null;
            fmtp = Write(local.Fmtp, profileLevelId, theirs.Mode);
            return true;
        }

        public bool IsAuxiliary(in SdpMediaFormat format) => false;

        public SdpPairing Pair(in SdpMediaFormat offeredAuxiliary, in SdpMediaFormat localAuxiliary, ReadOnlySpan<SdpFormatMatch> primaries) => SdpPairing.Paired;

        public bool IsDuplicate(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered) => false;

        public bool Validate(in SdpMediaFormat format, ReadOnlySpan<SdpMediaFormat> section, out string? reason)
        {
            reason = null;
            return true;
        }

        // The local parameters in their order, with the three negotiated ones written in place or, when the local side
        // leaves one out, at the end.
        private static string Write(string? local, string? profileLevelId, H264PacketizationMode mode)
        {
            string modeItem = "packetization-mode=" + (mode == H264PacketizationMode.NonInterleaved ? "1" : "0");
            string? idItem = profileLevelId is null ? null : "profile-level-id=" + profileLevelId;
            const string AsymmetryItem = "level-asymmetry-allowed=1";

            var items = new List<string>();
            bool asymmetryWritten = false;
            bool modeWritten = false;
            bool idWritten = false;
            foreach (string item in (local ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int equals = item.IndexOf('=');
                string name = (equals < 0 ? item : item[..equals]).TrimEnd();
                if (name.Equals("level-asymmetry-allowed", StringComparison.OrdinalIgnoreCase))
                {
                    if (!asymmetryWritten)
                    {
                        items.Add(AsymmetryItem);
                        asymmetryWritten = true;
                    }
                }
                else if (name.Equals("packetization-mode", StringComparison.OrdinalIgnoreCase))
                {
                    if (!modeWritten)
                    {
                        items.Add(modeItem);
                        modeWritten = true;
                    }
                }
                else if (name.Equals("profile-level-id", StringComparison.OrdinalIgnoreCase))
                {
                    if (!idWritten && idItem is not null)
                    {
                        items.Add(idItem);
                        idWritten = true;
                    }
                }
                else if (!name.Equals("sprop-parameter-sets", StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(item);
                }
            }

            if (!asymmetryWritten)
            {
                items.Add(AsymmetryItem);
            }

            if (!modeWritten)
            {
                items.Add(modeItem);
            }

            if (!idWritten && idItem is not null)
            {
                items.Add(idItem);
            }

            return string.Join(';', items);
        }
    }
}
