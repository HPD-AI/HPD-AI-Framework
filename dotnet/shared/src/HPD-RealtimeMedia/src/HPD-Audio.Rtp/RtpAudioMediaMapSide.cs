#nullable enable

using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;

namespace HPD.Audio.Rtp;

/// <summary>
/// The audio formats one side of an offer/answer exchange lists, as <see cref="RtpAudioMediaMap.TryCreate"/> takes them: the
/// codecs in the order the side lists them (telephone events and comfort noise among them) and the packet times it states.
/// </summary>
/// <remarks>
/// The map is built from these typed values, so SIP, WebRTC and LiveKit share one path from a negotiation to the map.
/// <see cref="FromSdp"/> reads them from an SDP media section; a caller that holds the codecs another way builds the record
/// directly.
/// </remarks>
public sealed record RtpAudioMediaMapSide
{
    /// <summary>
    /// Gets the codecs of the side, in the order it lists them. Audio codecs the map runs are Opus, PCMU, PCMA, G722 and L16;
    /// <c>audio/telephone-event</c> (RFC 4733) and <c>audio/CN</c> (RFC 3389) are the auxiliary formats. The map ignores
    /// every other format, such as RED or a video codec.
    /// </summary>
    public required IReadOnlyList<RtpCodecParameters> Codecs { get; init; }

    /// <summary>Gets the packet time the side states (<c>a=ptime</c>, RFC 8866 section 6.4), or null when it states none.</summary>
    public TimeSpan? PacketTime { get; init; }

    /// <summary>Gets the longest packet time the side accepts (<c>a=maxptime</c>, RFC 8866 section 6.4), or null when it states none.</summary>
    public TimeSpan? MaxPacketTime { get; init; }

    /// <summary>
    /// Reads the formats of an SDP media section. A payload type resolves through its usable rtpmap lines, or through its
    /// RFC 3551 static assignment when the section has none; a line with no clock rate or a zero channel count is skipped.
    /// The packet times are the section's own <c>a=ptime</c> and <c>a=maxptime</c>, else the session-level ones.
    /// </summary>
    /// <param name="media">The media section.</param>
    /// <param name="sessionAttributes">The description's session-level attributes, or empty.</param>
    /// <returns>The side. A section whose formats are not audio yields codecs the map does not accept as audio.</returns>
    public static RtpAudioMediaMapSide FromSdp(in SdpMediaSection media, ReadOnlySpan<SdpAttribute> sessionAttributes = default)
    {
        string prefix = media.Kind switch
        {
            SdpMediaKind.Audio => "audio/",
            SdpMediaKind.Video => "video/",
            SdpMediaKind.Application => "application/",
            _ => "unknown/"
        };

        var codecs = new List<RtpCodecParameters>(media.PayloadTypes.Length);
        var seen = new HashSet<byte>();
        foreach (byte payloadType in media.PayloadTypes.Span)
        {
            if (payloadType > 127 || !seen.Add(payloadType))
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

            bool declared = false;
            foreach (SdpRtpMap rtpMap in media.RtpMaps.Span)
            {
                if (rtpMap.PayloadType != payloadType)
                {
                    continue;
                }

                declared = true;
                if (rtpMap.ClockRate > 0 && rtpMap.ChannelCount is null or > 0)
                {
                    codecs.Add(Describe(prefix, rtpMap, fmtp));
                }
            }

            if (!declared && AudioSdpFormatRules.Default.TryGetStaticPayloadType(payloadType, out SdpRtpMap staticMap))
            {
                codecs.Add(Describe(prefix, staticMap, fmtp));
            }
        }

        return new RtpAudioMediaMapSide
        {
            Codecs = codecs.ToArray(),
            PacketTime = SdpMediaAttributes.TryGetPacketTime(media, sessionAttributes, out TimeSpan packetTime) ? packetTime : null,
            MaxPacketTime = SdpMediaAttributes.TryGetMaxPacketTime(media, sessionAttributes, out TimeSpan maxPacketTime) ? maxPacketTime : null
        };
    }

    private static RtpCodecParameters Describe(string prefix, in SdpRtpMap rtpMap, string? fmtp) =>
        new()
        {
            PayloadType = rtpMap.PayloadType,
            MimeType = prefix + rtpMap.EncodingName,
            ClockRate = rtpMap.ClockRate,
            Channels = rtpMap.ChannelCount ?? 0,
            SdpFmtpLine = fmtp
        };
}
