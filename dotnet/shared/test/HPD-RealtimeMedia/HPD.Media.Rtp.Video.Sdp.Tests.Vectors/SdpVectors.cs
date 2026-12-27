#nullable enable

using HPD.Media.Sdp;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

internal static class SdpVectors
{
    public static SdpMediaFormat Format(byte payloadType, string name, string? fmtp = null) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = payloadType, EncodingName = name, ClockRate = 90000 },
        Fmtp = fmtp
    };

    public static SdpMediaOfferOptions Local(params SdpMediaFormat[] formats) => new()
    {
        Kind = SdpMediaKind.Video,
        Mid = "v1",
        Formats = formats
    };

    public static SdpMediaSection Offer(params SdpMediaFormat[] formats) =>
        SdpMediaNegotiator.CreateOffer(Local(formats), "UDP/TLS/RTP/SAVPF");

    public static SdpMediaSection Parse(string sdp)
    {
        Assert.Equal(SdpStatus.Success, new SdpParser(new SdpParserOptions { Tolerant = true }).TryParse(sdp, out SdpSessionDescription description));
        return description.MediaSections.Span[0];
    }

    public static bool Answer(in SdpMediaSection offer, SdpMediaOfferOptions local, out SdpMediaSection answer, SdpFormatRules? rules = null) =>
        SdpMediaNegotiator.TryAnswer(offer, local, "UDP/TLS/RTP/SAVPF", SdpAnswerPolicy.Default, rules ?? VideoSdpFormatRules.Default, out answer);

    public static string? FmtpOf(in SdpMediaSection section, byte payloadType)
    {
        foreach (SdpFmtp fmtp in section.Fmtps.Span)
        {
            if (fmtp.PayloadType == payloadType)
            {
                return fmtp.Parameters;
            }
        }

        return null;
    }

    public static string H264(string profileLevelId, int mode = 1, bool asymmetry = true) =>
        (asymmetry ? "level-asymmetry-allowed=1;" : string.Empty) + $"packetization-mode={mode};profile-level-id={profileLevelId}";
}
