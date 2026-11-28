#nullable enable

namespace HPD.Media.Sdp;

/// <summary>
/// The local side of an audio m-line, whatever the profile: the codecs in preference order, the
/// direction, and RTP header extensions. Profiles such as WebRTC or SIP add their own attributes.
/// </summary>
public sealed record SdpAudioOfferOptions
{
    /// <summary>Gets the media identifier to use when offering.</summary>
    public string Mid { get; init; } = "0";

    /// <summary>Gets the media port written in the m-line.</summary>
    public int Port { get; init; } = 9;

    /// <summary>Gets the preferred media direction.</summary>
    public SdpMediaDirection Direction { get; init; } = SdpMediaDirection.SendRecv;

    /// <summary>Gets the local payload types in preference order.</summary>
    public required ReadOnlyMemory<byte> PayloadTypes { get; init; }

    /// <summary>Gets the rtpmap for each local payload type.</summary>
    public required ReadOnlyMemory<SdpRtpMap> RtpMaps { get; init; }

    /// <summary>Gets fmtp declarations for local payload types.</summary>
    public ReadOnlyMemory<SdpFmtp> Fmtps { get; init; }

    /// <summary>Gets RTCP feedback declarations for local payload types.</summary>
    public ReadOnlyMemory<SdpRtcpFeedback> RtcpFeedback { get; init; }

    /// <summary>Gets RTP header extension mappings.</summary>
    public ReadOnlyMemory<SdpExtMap> ExtMaps { get; init; }

    /// <summary>Gets local SSRC attributes.</summary>
    public ReadOnlyMemory<SdpSsrcAttribute> SsrcAttributes { get; init; }

    /// <summary>Gets additional media-level attributes.</summary>
    public ReadOnlyMemory<SdpAttribute> Attributes { get; init; }
}

/// <summary>
/// RFC 3264 offer/answer for one audio m-line, shared by every profile: the offered section, the
/// codec intersection for an answer, the answer direction, and rejected sections. A profile writes
/// the result into its own description with its transport attributes.
/// </summary>
public static class SdpAudioNegotiation
{
    /// <summary>Creates the audio section to offer, before profile attributes.</summary>
    /// <param name="local">The local audio.</param>
    /// <param name="protocol">The transport profile, such as <c>RTP/AVP</c> or <c>UDP/TLS/RTP/SAVPF</c>.</param>
    public static SdpMediaSection CreateOffer(SdpAudioOfferOptions local, string protocol)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentException.ThrowIfNullOrEmpty(protocol);
        return new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            Mid = local.Mid,
            Protocol = protocol,
            Port = local.Port,
            Direction = local.Direction,
            PayloadTypes = local.PayloadTypes,
            RtpMaps = local.RtpMaps,
            Fmtps = local.Fmtps,
            RtcpFeedback = local.RtcpFeedback,
            ExtMaps = local.ExtMaps,
            SsrcAttributes = local.SsrcAttributes,
            Attributes = local.Attributes
        };
    }

    /// <summary>
    /// Attempts to answer an offered audio section, before profile attributes. Codecs match by
    /// encoding name, clock rate, and channel count in local preference order; the answer uses the
    /// remote payload type for each match, keeps only RTCP feedback the remote offered for that codec
    /// (RFC 4585 section 4.2), and keeps the local header extensions the remote offered with the
    /// remote's extension IDs.
    /// </summary>
    /// <param name="remote">The offered audio section.</param>
    /// <param name="local">The local audio.</param>
    /// <param name="protocol">The transport profile to answer with.</param>
    /// <param name="answer">The answered section on success.</param>
    /// <returns>False when the offer shares no codec with the local audio.</returns>
    public static bool TryAnswer(in SdpMediaSection remote, SdpAudioOfferOptions local, string protocol, out SdpMediaSection answer)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentException.ThrowIfNullOrEmpty(protocol);
        answer = default;
        if (remote.Kind != SdpMediaKind.Audio)
        {
            return false;
        }

        var payloadTypes = new List<byte>();
        var rtpMaps = new List<SdpRtpMap>();
        var fmtps = new List<SdpFmtp>();
        var feedback = new List<SdpRtcpFeedback>();
        ReadOnlySpan<SdpRtpMap> localMaps = local.RtpMaps.Span;
        ReadOnlySpan<SdpRtpMap> remoteMaps = remote.RtpMaps.Span;

        foreach (byte localPayloadType in local.PayloadTypes.Span)
        {
            if (!TryResolveRtpMap(localMaps, localPayloadType, out SdpRtpMap localMap))
            {
                continue;
            }

            foreach (byte remotePayloadType in remote.PayloadTypes.Span)
            {
                if (payloadTypes.Contains(remotePayloadType) ||
                    !TryResolveRtpMap(remoteMaps, remotePayloadType, out SdpRtpMap remoteMap) ||
                    !CodecsMatch(localMap, remoteMap))
                {
                    continue;
                }

                payloadTypes.Add(remotePayloadType);
                rtpMaps.Add(new SdpRtpMap
                {
                    PayloadType = remotePayloadType,
                    EncodingName = remoteMap.EncodingName,
                    ClockRate = remoteMap.ClockRate,
                    ChannelCount = remoteMap.ChannelCount
                });

                foreach (SdpFmtp fmtp in local.Fmtps.Span)
                {
                    if (fmtp.PayloadType == localPayloadType)
                    {
                        fmtps.Add(new SdpFmtp { PayloadType = remotePayloadType, Parameters = fmtp.Parameters });
                    }
                }

                foreach (SdpRtcpFeedback item in local.RtcpFeedback.Span)
                {
                    if (item.PayloadType == localPayloadType &&
                        RemoteOffersFeedback(remote.RtcpFeedback.Span, remotePayloadType, item))
                    {
                        feedback.Add(new SdpRtcpFeedback
                        {
                            PayloadType = remotePayloadType,
                            Type = item.Type,
                            Parameters = item.Parameters
                        });
                    }
                }

                break;
            }
        }

        if (payloadTypes.Count == 0)
        {
            return false;
        }

        foreach (SdpRtcpFeedback item in local.RtcpFeedback.Span)
        {
            if (item.PayloadType is null && RemoteOffersFeedback(remote.RtcpFeedback.Span, null, item))
            {
                feedback.Add(item);
            }
        }

        answer = new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            Mid = remote.Mid ?? local.Mid,
            Protocol = protocol,
            Port = local.Port,
            Direction = AnswerDirection(remote.Direction, local.Direction),
            PayloadTypes = payloadTypes.ToArray(),
            RtpMaps = rtpMaps.ToArray(),
            Fmtps = fmtps.ToArray(),
            RtcpFeedback = feedback.ToArray(),
            ExtMaps = RemapExtMaps(local.ExtMaps.Span, remote.ExtMaps.Span),
            SsrcAttributes = local.SsrcAttributes,
            Attributes = local.Attributes
        };
        return true;
    }

    /// <summary>Answers an m-line that is not accepted: port 0 and inactive, echoing its kind and formats (RFC 3264 section 6).</summary>
    public static SdpMediaSection CreateRejected(in SdpMediaSection remote)
    {
        return new SdpMediaSection
        {
            Kind = remote.Kind,
            Mid = remote.Mid,
            Protocol = remote.Protocol,
            Port = 0,
            Direction = SdpMediaDirection.Inactive,
            PayloadTypes = remote.PayloadTypes,
            Formats = remote.Formats
        };
    }

    /// <summary>Resolves the answer's direction from the offered direction and the local preference (RFC 3264 section 6.1).</summary>
    public static SdpMediaDirection AnswerDirection(SdpMediaDirection remote, SdpMediaDirection preferredLocal)
    {
        return remote switch
        {
            SdpMediaDirection.SendRecv => preferredLocal,
            SdpMediaDirection.SendOnly => preferredLocal is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly ? SdpMediaDirection.RecvOnly : SdpMediaDirection.Inactive,
            SdpMediaDirection.RecvOnly => preferredLocal is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly ? SdpMediaDirection.SendOnly : SdpMediaDirection.Inactive,
            _ => SdpMediaDirection.Inactive
        };
    }

    /// <summary>
    /// Finds the rtpmap for a payload type, falling back to the RFC 3551 static assignments that
    /// descriptions may list without an explicit rtpmap line.
    /// </summary>
    public static bool TryResolveRtpMap(ReadOnlySpan<SdpRtpMap> maps, byte payloadType, out SdpRtpMap map)
    {
        foreach (SdpRtpMap candidate in maps)
        {
            if (candidate.PayloadType == payloadType)
            {
                map = candidate;
                return true;
            }
        }

        (string? name, int clockRate, int? channelCount) = payloadType switch
        {
            0 => ("PCMU", 8000, (int?)null),
            8 => ("PCMA", 8000, null),
            9 => ("G722", 8000, null),
            10 => ("L16", 44100, 2),
            11 => ("L16", 44100, null),
            13 => ("CN", 8000, null),
            18 => ("G729", 8000, null),
            _ => ((string?)null, 0, null)
        };

        if (name is null)
        {
            map = default;
            return false;
        }

        map = new SdpRtpMap { PayloadType = payloadType, EncodingName = name, ClockRate = clockRate, ChannelCount = channelCount };
        return true;
    }

    private static bool CodecsMatch(in SdpRtpMap local, in SdpRtpMap remote)
    {
        return local.EncodingName.Equals(remote.EncodingName, StringComparison.OrdinalIgnoreCase) &&
            local.ClockRate == remote.ClockRate &&
            (local.ChannelCount ?? 1) == (remote.ChannelCount ?? 1);
    }

    private static bool RemoteOffersFeedback(
        ReadOnlySpan<SdpRtcpFeedback> remoteFeedback,
        byte? remotePayloadType,
        in SdpRtcpFeedback local)
    {
        foreach (SdpRtcpFeedback remote in remoteFeedback)
        {
            bool payloadMatches = remote.PayloadType is null ||
                remotePayloadType is null ||
                remote.PayloadType == remotePayloadType;
            if (payloadMatches &&
                remote.Type.Equals(local.Type, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(remote.Parameters, local.Parameters, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static SdpExtMap[] RemapExtMaps(ReadOnlySpan<SdpExtMap> localExtMaps, ReadOnlySpan<SdpExtMap> remoteExtMaps)
    {
        if (localExtMaps.IsEmpty || remoteExtMaps.IsEmpty)
        {
            return [];
        }

        var remapped = new List<SdpExtMap>();
        foreach (SdpExtMap local in localExtMaps)
        {
            foreach (SdpExtMap remote in remoteExtMaps)
            {
                if (local.Uri.Equals(remote.Uri, StringComparison.Ordinal))
                {
                    remapped.Add(new SdpExtMap
                    {
                        Id = remote.Id,
                        Direction = local.Direction,
                        Uri = local.Uri,
                        Attributes = local.Attributes
                    });
                    break;
                }
            }
        }

        return remapped.ToArray();
    }
}
