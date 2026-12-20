#nullable enable

using HPD.Media.Sdp;

namespace HPD.Media.Rtp.Audio.Sdp;

/// <summary>
/// The SDP rules of the audio formats: Opus, PCMU, PCMA, G722 and L16 as ordinary codecs, telephone-event (RFC 4733),
/// comfort noise (RFC 3389) and RED (RFC 2198) as auxiliary formats, and the static payload types of RFC 3551 section 6. They
/// follow pjmedia's answer rules (<c>pjmedia/src/pjmedia/sdp_neg.c:1643, 1715-1780</c>), which SIP and WebRTC audio share.
/// </summary>
public static class AudioSdpFormatRules
{
    /// <summary>Gets the audio rules.</summary>
    public static SdpFormatRules Default { get; } = Create();

    /// <summary>
    /// Gets the audio rules of the WebRTC and LiveKit routes: <see cref="Default"/> with <c>rtx</c> (RFC 4588), answered when the offer has it and its
    /// primary is chosen. SIP shares <see cref="Default"/>, which has no RTX: a SIP answer never carries one.
    /// </summary>
    public static SdpFormatRules WithRtx { get; } = Default.With("rtx", RtxSdpFormatRules.Instance);

    private static SdpFormatRules Create()
    {
        SdpFormatRules rules = SdpFormatRules.Empty
            .With("opus", SdpCodecFormatRules.Instance)
            .With("PCMU", SdpCodecFormatRules.Instance)
            .With("PCMA", SdpCodecFormatRules.Instance)
            .With("G722", SdpCodecFormatRules.Instance)
            .With("L16", SdpCodecFormatRules.Instance)
            .With("telephone-event", TelephoneEventFormatRules.Instance)
            .With("CN", ComfortNoiseFormatRules.Instance)
            .With("red", RedundancyFormatRules.Instance);

        // RFC 3551 section 6: the static assignments a description may list without an rtpmap line.
        return rules.WithStaticPayloadTypes(
        [
            new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
            new SdpRtpMap { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000 },
            new SdpRtpMap { PayloadType = 9, EncodingName = "G722", ClockRate = 8000 },
            new SdpRtpMap { PayloadType = 10, EncodingName = "L16", ClockRate = 44100, ChannelCount = 2 },
            new SdpRtpMap { PayloadType = 11, EncodingName = "L16", ClockRate = 44100 },
            new SdpRtpMap { PayloadType = 13, EncodingName = "CN", ClockRate = 8000 },
            new SdpRtpMap { PayloadType = 18, EncodingName = "G729", ClockRate = 8000 }
        ]);
    }

    private static bool OfferedClockIsOfAPrimary(in SdpMediaFormat auxiliary, ReadOnlySpan<SdpFormatMatch> primaries)
    {
        foreach (SdpFormatMatch primary in primaries)
        {
            if (primary.Offered.RtpMap.ClockRate == auxiliary.RtpMap.ClockRate)
            {
                return true;
            }
        }

        return false;
    }

    private static bool AnswersAnotherAtTheClock(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered)
    {
        foreach (SdpFormatMatch match in answered)
        {
            if (match.Offered.RtpMap.EncodingName.Equals(candidate.RtpMap.EncodingName, StringComparison.OrdinalIgnoreCase) &&
                match.Offered.RtpMap.ClockRate == candidate.RtpMap.ClockRate)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// telephone-event (RFC 4733): the answered fmtp is the intersection of the local and offered event sets (an absent fmtp
    /// means events 0-15, section 2.4.1) and a format whose intersection is empty is dropped; a format is kept when its clock
    /// rate equals that of an answered codec, and otherwise the first one is a fallback so DTMF still works (older Asterisk
    /// answers Opus with telephone-event/8000); one format is answered per clock rate.
    /// </summary>
    private sealed class TelephoneEventFormatRules : ISdpFormatRules
    {
        public static TelephoneEventFormatRules Instance { get; } = new();

        public bool TryMatch(in SdpMediaFormat offered, in SdpMediaFormat local) => SdpCodecFormatRules.Instance.TryMatch(offered, local);

        public bool AnswerFmtp(in SdpMediaFormat offered, in SdpMediaFormat local, out string? fmtp)
        {
            TelephoneEventSet events = TelephoneEventSet.Parse(local.Fmtp).Intersect(TelephoneEventSet.Parse(offered.Fmtp));
            fmtp = events.IsEmpty ? null : events.Format();
            return !events.IsEmpty;
        }

        public bool IsAuxiliary(in SdpMediaFormat format) => true;

        public SdpPairing Pair(in SdpMediaFormat offeredAuxiliary, in SdpMediaFormat localAuxiliary, ReadOnlySpan<SdpFormatMatch> primaries) =>
            OfferedClockIsOfAPrimary(offeredAuxiliary, primaries) ? SdpPairing.Paired : SdpPairing.Fallback;

        public bool IsDuplicate(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered) => AnswersAnotherAtTheClock(candidate, answered);

        public bool Validate(in SdpMediaFormat format, ReadOnlySpan<SdpMediaFormat> section, out string? reason)
        {
            reason = null;
            return true;
        }
    }

    /// <summary>
    /// Comfort noise (RFC 3389 section 5): CN uses the clock rate of the audio it replaces, so a format is kept only when its
    /// clock rate equals that of an answered codec; one format is answered per clock rate.
    /// </summary>
    private sealed class ComfortNoiseFormatRules : ISdpFormatRules
    {
        public static ComfortNoiseFormatRules Instance { get; } = new();

        public bool TryMatch(in SdpMediaFormat offered, in SdpMediaFormat local) => SdpCodecFormatRules.Instance.TryMatch(offered, local);

        public bool AnswerFmtp(in SdpMediaFormat offered, in SdpMediaFormat local, out string? fmtp) =>
            SdpCodecFormatRules.Instance.AnswerFmtp(offered, local, out fmtp);

        public bool IsAuxiliary(in SdpMediaFormat format) => true;

        public SdpPairing Pair(in SdpMediaFormat offeredAuxiliary, in SdpMediaFormat localAuxiliary, ReadOnlySpan<SdpFormatMatch> primaries) =>
            OfferedClockIsOfAPrimary(offeredAuxiliary, primaries) ? SdpPairing.Paired : SdpPairing.Unpaired;

        public bool IsDuplicate(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered) => AnswersAnotherAtTheClock(candidate, answered);

        public bool Validate(in SdpMediaFormat format, ReadOnlySpan<SdpMediaFormat> section, out string? reason)
        {
            reason = null;
            return true;
        }
    }

    /// <summary>
    /// RED (RFC 2198) is never answered and never counts as the codec an answer needs: its fmtp names payload types of the
    /// offer, and the audio path does not decode redundancy.
    /// </summary>
    private sealed class RedundancyFormatRules : ISdpFormatRules
    {
        public static RedundancyFormatRules Instance { get; } = new();

        public bool TryMatch(in SdpMediaFormat offered, in SdpMediaFormat local) => false;

        public bool AnswerFmtp(in SdpMediaFormat offered, in SdpMediaFormat local, out string? fmtp)
        {
            fmtp = null;
            return false;
        }

        public bool IsAuxiliary(in SdpMediaFormat format) => true;

        public SdpPairing Pair(in SdpMediaFormat offeredAuxiliary, in SdpMediaFormat localAuxiliary, ReadOnlySpan<SdpFormatMatch> primaries) => SdpPairing.Unpaired;

        public bool IsDuplicate(in SdpMediaFormat candidate, ReadOnlySpan<SdpFormatMatch> answered) => false;

        public bool Validate(in SdpMediaFormat format, ReadOnlySpan<SdpMediaFormat> section, out string? reason)
        {
            reason = null;
            return true;
        }
    }
}
