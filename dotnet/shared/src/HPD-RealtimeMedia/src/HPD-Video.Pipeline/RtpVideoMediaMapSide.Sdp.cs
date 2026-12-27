#nullable enable

using HPD.Media.RtpTransport;
using HPD.Media.Sdp;

namespace HPD.Video.Pipeline;

public sealed partial record RtpVideoMediaMapSide
{
    /// <summary>
    /// Reads the formats of an SDP video section, in the order it lists them, each with its fmtp line and the RTCP feedback
    /// the section gives it (RFC 4585 section 4.2), RTX formats included. A payload type without a usable rtpmap line is
    /// left out: video has no static payload types.
    /// </summary>
    /// <param name="media">The media section.</param>
    public static RtpVideoMediaMapSide FromSdp(in SdpMediaSection media)
    {
        var codecs = new List<RtpCodecParameters>(media.PayloadTypes.Length);
        foreach (byte payloadType in media.PayloadTypes.Span)
        {
            SdpRtpMap? map = null;
            foreach (SdpRtpMap candidate in media.RtpMaps.Span)
            {
                if (candidate.PayloadType == payloadType)
                {
                    map = candidate;
                    break;
                }
            }

            if (payloadType > 127 || map is not { ClockRate: > 0 } described || codecs.Exists(codec => codec.PayloadType == payloadType))
            {
                continue;
            }

            string? fmtp = null;
            foreach (SdpFmtp candidate in media.Fmtps.Span)
            {
                if (candidate.PayloadType == payloadType)
                {
                    fmtp = candidate.Parameters;
                    break;
                }
            }

            var feedback = new List<RtpRtcpFeedback>();
            foreach (SdpRtcpFeedback item in media.RtcpFeedback.Span)
            {
                if (item.PayloadType is null || item.PayloadType == payloadType)
                {
                    feedback.Add(new RtpRtcpFeedback(item.Type, string.IsNullOrEmpty(item.Parameters) ? null : item.Parameters));
                }
            }

            codecs.Add(new RtpCodecParameters
            {
                PayloadType = payloadType,
                MimeType = "video/" + described.EncodingName,
                ClockRate = described.ClockRate,
                SdpFmtpLine = fmtp,
                RtcpFeedback = feedback
            });
        }

        return new RtpVideoMediaMapSide { Codecs = codecs };
    }
}
