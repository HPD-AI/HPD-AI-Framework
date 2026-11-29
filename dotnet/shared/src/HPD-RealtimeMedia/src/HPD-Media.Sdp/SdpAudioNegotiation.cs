#nullable enable

namespace HPD.Media.Sdp;

/// <summary>
/// The local side of an audio m-line, whatever the profile: the codecs in preference order, the
/// direction, and RTP header extensions. Profiles such as WebRTC or SIP add their own attributes.
/// </summary>
public sealed record SdpAudioOfferOptions
{
    /// <summary>
    /// Gets the media identifier (<c>a=mid</c>, RFC 5888) to write, or null to write none. WebRTC needs one;
    /// SIP offers usually carry none. An answer echoes the offer's identifier when the offer has one.
    /// </summary>
    public string? Mid { get; init; } = "0";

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

    /// <summary>
    /// Gets a value indicating whether an answer keeps only the first matching codec, plus the
    /// telephone-event and comfort-noise formats that go with it (pjmedia
    /// <c>answer_with_multiple_codecs</c> off). Applies to answers only; an offer lists every codec.
    /// </summary>
    public bool SingleCodec { get; init; }

    /// <summary>
    /// Gets a value indicating whether an answer orders matches by the offer's preference instead of
    /// the local one (pjmedia <c>prefer_remote_codec_order</c>). With <see cref="SingleCodec"/>, it
    /// also decides which codec is kept. Applies to answers only.
    /// </summary>
    public bool PreferRemoteOrder { get; init; }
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
    /// Attempts to answer an offered audio section, before profile attributes. Formats match by
    /// encoding name, clock rate, and channel count, in local preference order (or the offer's with
    /// <see cref="SdpAudioOfferOptions.PreferRemoteOrder"/>); the answer uses the remote payload type
    /// for each match, keeps only RTCP feedback the remote offered for that format (RFC 4585 section
    /// 4.2), and keeps the local header extensions the remote offered with the remote's extension IDs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// telephone-event (RFC 4733) and comfort noise (RFC 3389) are auxiliary formats, not codecs, and
    /// follow pjmedia's answer rules (<c>pjmedia/src/pjmedia/sdp_neg.c:1643, 1715-1780</c>):
    /// </para>
    /// <list type="bullet">
    /// <item><description>an answer needs at least one real codec; an offer that matches only auxiliary formats gets no answer;</description></item>
    /// <item><description>a telephone-event format is kept only when its clock rate equals the clock rate of a chosen codec;
    /// when none does, the first matched telephone-event is kept so DTMF still works (older Asterisk
    /// answers Opus with telephone-event/8000);</description></item>
    /// <item><description>the answered telephone-event fmtp is the intersection of the local and offered event sets
    /// (an absent fmtp means events 0-15, RFC 4733 section 2.4.1); a format whose intersection is empty is dropped;</description></item>
    /// <item><description>a comfort-noise format is kept only when its clock rate equals the clock rate of a chosen codec;</description></item>
    /// <item><description>one format per clock rate is kept for each auxiliary kind;</description></item>
    /// <item><description>RED (RFC 2198) is never answered and never counts as the codec an answer needs.</description></item>
    /// </list>
    /// </remarks>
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

        List<Match> matches = MatchFormats(remote, local);
        int codecCount = 0;
        foreach (Match match in matches)
        {
            if (match.Kind == FormatKind.Codec)
            {
                codecCount++;
            }
        }

        // pjmedia sdp_neg.c:1643 (PJMEDIA_SDPNEG_NOANSCODEC): auxiliary formats alone are no answer.
        if (codecCount == 0)
        {
            return false;
        }

        SelectAuxiliaryFormats(matches);

        var payloadTypes = new List<byte>(matches.Count);
        var rtpMaps = new List<SdpRtpMap>(matches.Count);
        var fmtps = new List<SdpFmtp>();
        var feedback = new List<SdpRtcpFeedback>();
        foreach (Match match in matches)
        {
            payloadTypes.Add(match.RemotePayloadType);
            rtpMaps.Add(new SdpRtpMap
            {
                PayloadType = match.RemotePayloadType,
                EncodingName = match.RemoteMap.EncodingName,
                ClockRate = match.RemoteMap.ClockRate,
                ChannelCount = match.RemoteMap.ChannelCount
            });

            if (match.Kind == FormatKind.TelephoneEvent)
            {
                fmtps.Add(new SdpFmtp { PayloadType = match.RemotePayloadType, Parameters = match.EventSet.Format() });
            }
            else
            {
                foreach (SdpFmtp fmtp in local.Fmtps.Span)
                {
                    if (fmtp.PayloadType == match.LocalPayloadType)
                    {
                        fmtps.Add(new SdpFmtp { PayloadType = match.RemotePayloadType, Parameters = fmtp.Parameters });
                    }
                }
            }

            foreach (SdpRtcpFeedback item in local.RtcpFeedback.Span)
            {
                if (item.PayloadType == match.LocalPayloadType &&
                    RemoteOffersFeedback(remote.RtcpFeedback.Span, match.RemotePayloadType, item))
                {
                    feedback.Add(new SdpRtcpFeedback
                    {
                        PayloadType = match.RemotePayloadType,
                        Type = item.Type,
                        Parameters = item.Parameters
                    });
                }
            }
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

    /// <summary>
    /// Answers an m-line that is not accepted, of any kind: port 0 and inactive, echoing its media token,
    /// transport, formats, and media identifier (RFC 3264 section 6), for example <c>m=image 0 udptl t38</c>
    /// for an offered T.38 stream or <c>m=video 0 RTP/AVP 31</c>. Nothing else of the offered section is kept.
    /// </summary>
    /// <param name="remote">The offered section.</param>
    public static SdpMediaSection CreateRejected(in SdpMediaSection remote)
    {
        return new SdpMediaSection
        {
            Kind = remote.Kind,
            MediaToken = remote.MediaToken,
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

    // Walks the preferred side (local, or the offer with PreferRemoteOrder) and pairs each format with
    // the first matching one on the other side (pjmedia sdp_neg.c:1400-1640 master/slave walk).
    private static List<Match> MatchFormats(in SdpMediaSection remote, SdpAudioOfferOptions local)
    {
        ReadOnlySpan<SdpRtpMap> localMaps = local.RtpMaps.Span;
        ReadOnlySpan<SdpRtpMap> remoteMaps = remote.RtpMaps.Span;
        ReadOnlySpan<byte> localPayloadTypes = local.PayloadTypes.Span;
        ReadOnlySpan<byte> remotePayloadTypes = remote.PayloadTypes.Span;
        bool remoteFirst = local.PreferRemoteOrder;
        ReadOnlySpan<byte> masterPayloadTypes = remoteFirst ? remotePayloadTypes : localPayloadTypes;
        ReadOnlySpan<byte> slavePayloadTypes = remoteFirst ? localPayloadTypes : remotePayloadTypes;
        ReadOnlySpan<SdpRtpMap> masterMaps = remoteFirst ? remoteMaps : localMaps;
        ReadOnlySpan<SdpRtpMap> slaveMaps = remoteFirst ? localMaps : remoteMaps;

        var matches = new List<Match>();
        bool codecFound = false;
        foreach (byte masterPayloadType in masterPayloadTypes)
        {
            if (!TryResolveRtpMap(masterMaps, masterPayloadType, out SdpRtpMap masterMap))
            {
                continue;
            }

            FormatKind kind = Classify(masterMap.EncodingName);
            if (kind == FormatKind.Redundancy || (kind == FormatKind.Codec && local.SingleCodec && codecFound))
            {
                // RED (RFC 2198) is not answered: its fmtp names payload types of the offer, and the
                // media path does not decode redundancy.
                continue;
            }

            foreach (byte slavePayloadType in slavePayloadTypes)
            {
                if (!TryResolveRtpMap(slaveMaps, slavePayloadType, out SdpRtpMap slaveMap) ||
                    !CodecsMatch(masterMap, slaveMap))
                {
                    continue;
                }

                byte localPayloadType = remoteFirst ? slavePayloadType : masterPayloadType;
                byte remotePayloadType = remoteFirst ? masterPayloadType : slavePayloadType;
                SdpRtpMap remoteMap = remoteFirst ? masterMap : slaveMap;
                if (ContainsRemotePayloadType(matches, remotePayloadType) || ContainsLocalPayloadType(matches, localPayloadType))
                {
                    continue;
                }

                // One auxiliary format per clock rate (pjmedia sdp_neg.c:1580-1592 for telephone-event).
                if (kind != FormatKind.Codec && ContainsKindAtClock(matches, kind, remoteMap.ClockRate))
                {
                    break;
                }

                TelephoneEventSet events = default;
                if (kind == FormatKind.TelephoneEvent)
                {
                    TelephoneEventSet localEvents = TelephoneEventSet.Parse(FindFmtp(local.Fmtps.Span, localPayloadType));
                    TelephoneEventSet remoteEvents = TelephoneEventSet.Parse(FindFmtp(remote.Fmtps.Span, remotePayloadType));
                    events = localEvents.Intersect(remoteEvents);
                    if (events.IsEmpty)
                    {
                        break;
                    }
                }

                matches.Add(new Match(kind, localPayloadType, remotePayloadType, remoteMap, events));
                codecFound |= kind == FormatKind.Codec;
                break;
            }
        }

        return matches;
    }

    // pjmedia sdp_neg.c:1715-1780: telephone-event survives when its clock equals a chosen codec's clock;
    // with no such clock, the first matched telephone-event is put back. Comfort noise is kept only on a
    // codec clock (RFC 3389 section 5: CN uses the clock of the audio it replaces).
    private static void SelectAuxiliaryFormats(List<Match> matches)
    {
        var codecClocks = new List<int>(matches.Count);
        foreach (Match match in matches)
        {
            if (match.Kind == FormatKind.Codec && !codecClocks.Contains(match.RemoteMap.ClockRate))
            {
                codecClocks.Add(match.RemoteMap.ClockRate);
            }
        }

        int fallbackTelephoneEvent = -1;
        bool telephoneEventOnCodecClock = false;
        for (int i = 0; i < matches.Count; i++)
        {
            if (matches[i].Kind == FormatKind.TelephoneEvent)
            {
                fallbackTelephoneEvent = fallbackTelephoneEvent < 0 ? i : fallbackTelephoneEvent;
                telephoneEventOnCodecClock |= codecClocks.Contains(matches[i].RemoteMap.ClockRate);
            }
        }

        if (telephoneEventOnCodecClock)
        {
            fallbackTelephoneEvent = -1;
        }

        int kept = 0;
        for (int i = 0; i < matches.Count; i++)
        {
            Match match = matches[i];
            if (match.Kind == FormatKind.Codec || codecClocks.Contains(match.RemoteMap.ClockRate) || i == fallbackTelephoneEvent)
            {
                matches[kept++] = match;
            }
        }

        matches.RemoveRange(kept, matches.Count - kept);
    }

    private static bool ContainsKindAtClock(List<Match> matches, FormatKind kind, int clockRate)
    {
        foreach (Match match in matches)
        {
            if (match.Kind == kind && match.RemoteMap.ClockRate == clockRate)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsRemotePayloadType(List<Match> matches, byte payloadType)
    {
        foreach (Match match in matches)
        {
            if (match.RemotePayloadType == payloadType)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsLocalPayloadType(List<Match> matches, byte payloadType)
    {
        foreach (Match match in matches)
        {
            if (match.LocalPayloadType == payloadType)
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindFmtp(ReadOnlySpan<SdpFmtp> fmtps, byte payloadType)
    {
        foreach (SdpFmtp fmtp in fmtps)
        {
            if (fmtp.PayloadType == payloadType)
            {
                return fmtp.Parameters;
            }
        }

        return null;
    }

    private static FormatKind Classify(string encodingName)
    {
        if (encodingName.Equals("telephone-event", StringComparison.OrdinalIgnoreCase))
        {
            return FormatKind.TelephoneEvent;
        }

        if (encodingName.Equals("CN", StringComparison.OrdinalIgnoreCase))
        {
            return FormatKind.ComfortNoise;
        }

        return encodingName.Equals("red", StringComparison.OrdinalIgnoreCase) ? FormatKind.Redundancy : FormatKind.Codec;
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

    private enum FormatKind
    {
        Codec,
        TelephoneEvent,
        ComfortNoise,
        Redundancy
    }

    private readonly record struct Match(
        FormatKind Kind,
        byte LocalPayloadType,
        byte RemotePayloadType,
        SdpRtpMap RemoteMap,
        TelephoneEventSet EventSet);
}
