#nullable enable

using System.Globalization;

namespace HPD.Media.Sdp;

/// <summary>
/// How <see cref="SdpMediaNegotiator.TryAnswer"/> chooses and orders the formats of an answer. The defaults answer every
/// local format the offer shares, in the local order.
/// </summary>
public sealed record SdpAnswerPolicy
{
    /// <summary>Gets the policy with every flag off.</summary>
    public static SdpAnswerPolicy Default { get; } = new();

    /// <summary>
    /// Gets a value indicating whether an answer keeps only the first matching primary format, plus the auxiliary formats
    /// (telephone-event, comfort noise, RTX) that go with it (pjmedia <c>answer_with_multiple_codecs</c> off).
    /// </summary>
    public bool SingleCodec { get; init; }

    /// <summary>
    /// Gets a value indicating whether an answer orders matches by the offer's preference instead of the local one (pjmedia
    /// <c>prefer_remote_codec_order</c>). With <see cref="SingleCodec"/>, it also decides which format is kept. When false,
    /// the local order applies, which is how RFC 9429 section 5.3.1 orders formats when codec preferences are set.
    /// </summary>
    public bool PreferRemoteOrder { get; init; }

    /// <summary>
    /// Gets a value indicating whether a telephone-event format is answered only when its clock rate equals the clock rate of
    /// an answered primary. When false, an offer with no such format still gets the first matched telephone-event, so DTMF
    /// works with a peer that answers Opus with telephone-event/8000 (pjmedia <c>sdp_neg.c:1715-1780</c>).
    /// </summary>
    public bool RequireTelephoneEventClockMatch { get; init; }
}

/// <summary>Says why a description cannot be applied: the reasons of RFC 9429 sections 5.10 and 5.11.</summary>
public enum SdpNegotiationErrorKind
{
    /// <summary>A format refers to a primary format its section does not list, such as an RTX with an absent <c>apt</c> primary (RFC 9429 section 5.10).</summary>
    MissingPrimaryFormat = 1,

    /// <summary>An answer declares RTCP feedback the offer did not (RFC 9429 section 5.11).</summary>
    RtcpFeedbackNotOffered = 2
}

/// <summary>A negotiation error: what is wrong, and the text to report.</summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="PayloadType">The payload type concerned, or null when the error concerns the whole section or a wildcard.</param>
/// <param name="Message">A description that names the section's rule.</param>
public readonly record struct SdpNegotiationError(SdpNegotiationErrorKind Kind, byte? PayloadType, string Message);

/// <summary>
/// RFC 3264 offer/answer for one RTP m-line of any media kind, shared by every profile: the offered section, the format
/// intersection for an answer, the answer direction, and rejected sections. A profile writes the result into its own
/// description with its transport attributes. The rules of each format (telephone-event, RTX, a codec's fmtp) come from the
/// <see cref="SdpFormatRules"/> the caller supplies.
/// </summary>
public static class SdpMediaNegotiator
{
    /// <summary>The name of the attribute that offers or accepts mixed one-byte and two-byte header extensions (RFC 8285 section 6).</summary>
    public const string ExtmapAllowMixedAttribute = "extmap-allow-mixed";

    private const int FirstExtendedExtensionId = 4096;
    private const int LastExtendedExtensionId = 4351;
    private const int LastExtensionId = 255;
    private const int ReservedOneByteExtensionId = 15;

    /// <summary>Creates the section to offer, before profile attributes.</summary>
    /// <param name="local">The local side of the section.</param>
    /// <param name="protocol">The transport profile, such as <c>RTP/AVP</c> or <c>UDP/TLS/RTP/SAVPF</c>.</param>
    /// <exception cref="ArgumentException">The options are inconsistent: a kind that carries no RTP formats, a repeated payload type, feedback for another format, or restriction identifiers and a simulcast value that do not match.</exception>
    public static SdpMediaSection CreateOffer(SdpMediaOfferOptions local, string protocol)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentException.ThrowIfNullOrEmpty(protocol);
        Validate(local);

        ReadOnlySpan<SdpMediaFormat> formats = local.Formats.Span;
        var payloadTypes = new byte[formats.Length];
        var rtpMaps = new SdpRtpMap[formats.Length];
        var fmtps = new List<SdpFmtp>(formats.Length);
        var feedback = new List<SdpRtcpFeedback>();
        for (int i = 0; i < formats.Length; i++)
        {
            payloadTypes[i] = formats[i].PayloadType;
            rtpMaps[i] = formats[i].RtpMap;
            if (!string.IsNullOrEmpty(formats[i].Fmtp))
            {
                fmtps.Add(new SdpFmtp { PayloadType = formats[i].PayloadType, Parameters = formats[i].Fmtp! });
            }

            foreach (SdpRtcpFeedback item in formats[i].RtcpFeedback.Span)
            {
                feedback.Add(new SdpRtcpFeedback { PayloadType = formats[i].PayloadType, Type = item.Type, Parameters = item.Parameters });
            }
        }

        feedback.AddRange(local.WildcardRtcpFeedback.Span);

        return new SdpMediaSection
        {
            Kind = local.Kind,
            Mid = local.Mid,
            Protocol = protocol,
            Port = local.Port,
            Direction = local.Direction,
            PayloadTypes = payloadTypes,
            RtpMaps = rtpMaps,
            Fmtps = fmtps.ToArray(),
            RtcpFeedback = feedback.ToArray(),
            ExtMaps = local.ExtMaps,
            SsrcAttributes = local.SsrcAttributes,
            SsrcGroups = local.SsrcGroups,
            Attributes = OfferAttributes(local.Attributes.Span, local)
        };
    }

    /// <summary>
    /// Attempts to answer an offered section, before profile attributes (RFC 3264 section 6.1, RFC 9429 section 5.3.1).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>Formats match by the rules of their encoding (<see cref="ISdpFormatRules.TryMatch"/>) and appear in the local order, or in the offer's with <see cref="SdpAnswerPolicy.PreferRemoteOrder"/>; an unsupported format is left out. The answer uses the offer's payload types.</description></item>
    /// <item><description>The answer holds at least one offered primary format; an offer that matches only auxiliary formats gets no answer.</description></item>
    /// <item><description>An auxiliary format is answered only when it was offered and goes with an answered primary (<see cref="ISdpFormatRules.Pair"/>): RTX through <c>apt</c> (RFC 4588 section 8.1), telephone-event and comfort noise through the clock rate of a primary (pjmedia <c>sdp_neg.c:1643, 1715-1780</c>).</description></item>
    /// <item><description>RTCP feedback (RFC 4585 section 4.2) and header extensions are kept only when both the offer and the local side have them. An extension keeps the offer's identifier and is never renumbered in the valid range; an identifier of 4096-4351 is renumbered to a free one (RFC 8285 section 7), and an extension direction is answered against the offered one: sendonly with recvonly, recvonly with sendonly.</description></item>
    /// <item><description><c>extmap-allow-mixed</c> in <see cref="SdpMediaOfferOptions.Attributes"/> is answered only when the offered section carries it (RFC 8285 section 6). For a session-level offer use <see cref="AnswersExtmapAllowMixed"/>.</description></item>
    /// <item><description>The direction is the offered direction reversed, intersected with the local one (<see cref="AnswerDirection"/>).</description></item>
    /// </list>
    /// An offer that cannot be applied, such as an RTX whose <c>apt</c> primary the section does not list (RFC 9429 section 5.10),
    /// gets no answer; <see cref="TryValidateRemote"/> tells that error from an offer with no common format.
    /// </remarks>
    /// <param name="remote">The offered section.</param>
    /// <param name="local">The local side of the section.</param>
    /// <param name="protocol">The transport profile to answer with.</param>
    /// <param name="policy">How formats are chosen and ordered.</param>
    /// <param name="rules">The rules of the formats.</param>
    /// <param name="answer">The answered section on success.</param>
    /// <returns>False when the offer shares no primary format with the local side, or cannot be applied.</returns>
    public static bool TryAnswer(
        in SdpMediaSection remote,
        SdpMediaOfferOptions local,
        string protocol,
        SdpAnswerPolicy policy,
        SdpFormatRules rules,
        out SdpMediaSection answer)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentException.ThrowIfNullOrEmpty(protocol);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(rules);
        Validate(local);
        answer = default;
        if (remote.Kind != local.Kind)
        {
            return false;
        }

        SdpMediaFormat[] offered = ParseOffered(remote, rules);
        if (!ValidateOffered(offered, rules, out _))
        {
            return false;
        }

        List<Match> matches = MatchFormats(offered, local.Formats.Span, policy, rules);
        bool hasPrimary = false;
        foreach (Match match in matches)
        {
            hasPrimary |= !match.Auxiliary;
        }

        // pjmedia sdp_neg.c:1643 (PJMEDIA_SDPNEG_NOANSCODEC), RFC 9429 section 5.3.1: auxiliary formats alone are no answer.
        if (!hasPrimary)
        {
            return false;
        }

        SelectAuxiliaryFormats(matches, policy);

        var payloadTypes = new List<byte>(matches.Count);
        var rtpMaps = new List<SdpRtpMap>(matches.Count);
        var fmtps = new List<SdpFmtp>();
        var feedback = new List<SdpRtcpFeedback>();
        foreach (Match match in matches)
        {
            byte payloadType = match.Offered.PayloadType;
            payloadTypes.Add(payloadType);
            rtpMaps.Add(new SdpRtpMap
            {
                PayloadType = payloadType,
                EncodingName = match.Offered.RtpMap.EncodingName,
                ClockRate = match.Offered.RtpMap.ClockRate,
                ChannelCount = match.Offered.RtpMap.ChannelCount
            });

            if (match.Fmtp is not null)
            {
                fmtps.Add(new SdpFmtp { PayloadType = payloadType, Parameters = match.Fmtp });
            }

            foreach (SdpRtcpFeedback item in match.Local.RtcpFeedback.Span)
            {
                if (RemoteOffersFeedback(remote.RtcpFeedback.Span, payloadType, item))
                {
                    feedback.Add(new SdpRtcpFeedback { PayloadType = payloadType, Type = item.Type, Parameters = item.Parameters });
                }
            }
        }

        foreach (SdpRtcpFeedback item in local.WildcardRtcpFeedback.Span)
        {
            if (RemoteOffersFeedback(remote.RtcpFeedback.Span, null, item))
            {
                feedback.Add(item);
            }
        }

        answer = new SdpMediaSection
        {
            Kind = local.Kind,
            Mid = remote.Mid ?? local.Mid,
            Protocol = protocol,
            Port = local.Port,
            Direction = AnswerDirection(remote.Direction, local.Direction),
            PayloadTypes = payloadTypes.ToArray(),
            RtpMaps = rtpMaps.ToArray(),
            Fmtps = fmtps.ToArray(),
            RtcpFeedback = feedback.ToArray(),
            ExtMaps = AnswerExtMaps(local.ExtMaps.Span, remote.ExtMaps.Span),
            SsrcAttributes = local.SsrcAttributes,
            SsrcGroups = local.SsrcGroups,
            Attributes = AnswerAttributes(remote.Attributes.Span, local)
        };
        return true;
    }

    /// <summary>
    /// Checks an offered section the way applying a remote description does (RFC 9429 section 5.10): a format that refers to a
    /// primary the section does not list, such as an RTX whose <c>apt</c> primary is absent, is an error. A format the local
    /// side does not support, and an RTX whose primary is unsupported, are not errors: they are ignored.
    /// </summary>
    /// <param name="remote">The offered section.</param>
    /// <param name="rules">The rules of the formats. Only encodings with an entry are checked.</param>
    /// <param name="error">The error, when the section is not valid.</param>
    /// <returns>True when the section can be applied.</returns>
    public static bool TryValidateRemote(in SdpMediaSection remote, SdpFormatRules rules, out SdpNegotiationError error)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return ValidateOffered(ParseOffered(remote, rules), rules, out error);
    }

    /// <summary>
    /// Checks an answer against the offer it answers the way applying an answer does (RFC 9429 section 5.11): RTCP feedback
    /// the offer did not carry is an error. A format or header extension that is new in the answer is allowed (RFC 3264
    /// section 7, RFC 8285 section 7).
    /// </summary>
    /// <param name="offered">The section this side offered.</param>
    /// <param name="answer">The peer's answered section.</param>
    /// <param name="error">The error, when the answer is not valid.</param>
    /// <returns>True when the answer can be applied.</returns>
    public static bool TryValidateAnswer(in SdpMediaSection offered, in SdpMediaSection answer, out SdpNegotiationError error)
    {
        ReadOnlySpan<SdpRtcpFeedback> offeredFeedback = offered.RtcpFeedback.Span;
        foreach (SdpRtcpFeedback item in answer.RtcpFeedback.Span)
        {
            if (!RemoteOffersFeedback(offeredFeedback, item.PayloadType, item, wildcardNeedsWildcard: true))
            {
                string target = item.PayloadType is { } payloadType
                    ? string.Create(CultureInfo.InvariantCulture, $"payload type {payloadType}")
                    : "every payload type";
                error = new SdpNegotiationError(
                    SdpNegotiationErrorKind.RtcpFeedbackNotOffered,
                    item.PayloadType,
                    $"The answer declares RTCP feedback \"{item.Type}\" for {target}, which the offer did not (RFC 9429 section 5.11).");
                return false;
            }
        }

        error = default;
        return true;
    }

    /// <summary>
    /// Returns whether an answer to this offer carries a session-level <c>a=extmap-allow-mixed</c> (RFC 8285 section 6): the
    /// local side supports mixed one-byte and two-byte header extensions and the offer's session level carries the attribute.
    /// </summary>
    /// <param name="offer">The offered description.</param>
    /// <param name="localSupportsMixedExtensions">Whether this side accepts mixed extensions.</param>
    public static bool AnswersExtmapAllowMixed(in SdpSessionDescription offer, bool localSupportsMixedExtensions) =>
        localSupportsMixedExtensions && HasAttribute(offer.Attributes.Span, ExtmapAllowMixedAttribute);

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

    /// <summary>Resolves the answer's direction from the offered direction and the local preference (RFC 3264 section 6.1, RFC 9429 section 5.3.1).</summary>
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
    /// Finds the rtpmap for a payload type, falling back to the static assignments (RFC 3551 section 6) that
    /// <paramref name="rules"/> carries, which descriptions may list without an explicit rtpmap line.
    /// </summary>
    public static bool TryResolveRtpMap(ReadOnlySpan<SdpRtpMap> maps, byte payloadType, SdpFormatRules rules, out SdpRtpMap map)
    {
        ArgumentNullException.ThrowIfNull(rules);
        foreach (SdpRtpMap candidate in maps)
        {
            if (candidate.PayloadType == payloadType)
            {
                map = candidate;
                return true;
            }
        }

        return rules.TryGetStaticPayloadType(payloadType, out map);
    }

    private static void Validate(SdpMediaOfferOptions local)
    {
        if (local.Kind is not (SdpMediaKind.Audio or SdpMediaKind.Video))
        {
            throw new ArgumentException("An RTP section is audio or video.", "local.Kind");
        }

        ReadOnlySpan<SdpMediaFormat> formats = local.Formats.Span;
        for (int i = 0; i < formats.Length; i++)
        {
            if (formats[i].RtpMap.PayloadType > 127)
            {
                throw new ArgumentException($"The payload type {formats[i].PayloadType} is above 127.", "local.Formats");
            }

            for (int j = 0; j < i; j++)
            {
                if (formats[j].PayloadType == formats[i].PayloadType)
                {
                    throw new ArgumentException($"The payload type {formats[i].PayloadType} is listed twice.", "local.Formats");
                }
            }

            foreach (SdpRtcpFeedback item in formats[i].RtcpFeedback.Span)
            {
                if (item.PayloadType is { } payloadType && payloadType != formats[i].PayloadType)
                {
                    throw new ArgumentException($"The feedback \"{item.Type}\" of format {formats[i].PayloadType} names payload type {payloadType}.", "local.Formats");
                }
            }
        }

        foreach (SdpRtcpFeedback item in local.WildcardRtcpFeedback.Span)
        {
            if (item.PayloadType is not null)
            {
                throw new ArgumentException($"The wildcard feedback \"{item.Type}\" names a payload type.", "local.WildcardRtcpFeedback");
            }
        }

        ReadOnlySpan<SdpRid> rids = local.Rids.Span;
        for (int i = 0; i < rids.Length; i++)
        {
            if (!IsRidId(rids[i].Id, allowPaused: false))
            {
                throw new ArgumentException($"The restriction identifier \"{rids[i].Id}\" is not 1*(letter / digit / \"-\" / \"_\") (RFC 8851 section 10).", "local.Rids");
            }

            if (rids[i].Direction is not (SdpRidDirection.Send or SdpRidDirection.Receive))
            {
                throw new ArgumentException($"The direction of restriction identifier \"{rids[i].Id}\" is not defined.", "local.Rids");
            }

            if (rids[i].Restrictions is { } restrictions && (restrictions.Length == 0 || restrictions.AsSpan().ContainsAny('\r', '\n')))
            {
                throw new ArgumentException($"The restrictions of identifier \"{rids[i].Id}\" are empty or span lines.", "local.Rids");
            }

            for (int j = 0; j < i; j++)
            {
                if (string.Equals(rids[j].Id, rids[i].Id, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"The restriction identifier \"{rids[i].Id}\" is listed twice (RFC 8851 section 4).", "local.Rids");
                }
            }
        }

        if (local.Simulcast is { } simulcast)
        {
            if (string.IsNullOrEmpty(simulcast.Send) && string.IsNullOrEmpty(simulcast.Receive))
            {
                throw new ArgumentException("A simulcast value lists send streams, receive streams, or both (RFC 8853 section 5.1).", "local.Simulcast");
            }

            ValidateSimulcastList(simulcast.Send, rids, SdpRidDirection.Send);
            ValidateSimulcastList(simulcast.Receive, rids, SdpRidDirection.Receive);
        }
    }

    // sc-str-list = sc-alt-list *( ";" sc-alt-list ), sc-alt-list = sc-id *( "," sc-id ), sc-id = [ "~" ] rid-id (RFC 8853 section 5.1).
    private static void ValidateSimulcastList(string? list, ReadOnlySpan<SdpRid> rids, SdpRidDirection direction)
    {
        if (list is null)
        {
            return;
        }

        foreach (string alternative in list.Split(';'))
        {
            foreach (string id in alternative.Split(','))
            {
                if (!IsRidId(id, allowPaused: true))
                {
                    throw new ArgumentException($"The simulcast stream \"{id}\" is not a restriction identifier, optionally with a leading \"~\" (RFC 8853 section 5.1).", "local.Simulcast");
                }

                string name = id[0] == '~' ? id[1..] : id;
                bool found = false;
                foreach (SdpRid rid in rids)
                {
                    found |= rid.Direction == direction && string.Equals(rid.Id, name, StringComparison.Ordinal);
                }

                if (!found)
                {
                    throw new ArgumentException($"The simulcast stream \"{name}\" has no {(direction == SdpRidDirection.Send ? "send" : "recv")} restriction identifier.", "local.Simulcast");
                }
            }
        }
    }

    private static bool IsRidId(string id, bool allowPaused)
    {
        ReadOnlySpan<char> text = id;
        if (allowPaused && text.StartsWith("~", StringComparison.Ordinal))
        {
            text = text[1..];
        }

        if (text.IsEmpty)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static SdpAttribute[] OfferAttributes(ReadOnlySpan<SdpAttribute> attributes, SdpMediaOfferOptions local)
    {
        var list = new List<SdpAttribute>(attributes.Length + local.Rids.Length + 1);
        list.AddRange(attributes);
        AddRidAttributes(list, local);
        return list.ToArray();
    }

    private static SdpAttribute[] AnswerAttributes(ReadOnlySpan<SdpAttribute> remoteAttributes, SdpMediaOfferOptions local)
    {
        bool offeredMixed = HasAttribute(remoteAttributes, ExtmapAllowMixedAttribute);
        var list = new List<SdpAttribute>(local.Attributes.Length + local.Rids.Length + 1);
        foreach (SdpAttribute attribute in local.Attributes.Span)
        {
            // RFC 8285 section 6: the answer includes the attribute only when the offer did.
            if (!offeredMixed && attribute.Name.Equals(ExtmapAllowMixedAttribute, StringComparison.Ordinal))
            {
                continue;
            }

            list.Add(attribute);
        }

        AddRidAttributes(list, local);
        return list.ToArray();
    }

    private static void AddRidAttributes(List<SdpAttribute> list, SdpMediaOfferOptions local)
    {
        foreach (SdpRid rid in local.Rids.Span)
        {
            string direction = rid.Direction == SdpRidDirection.Send ? "send" : "recv";
            list.Add(new SdpAttribute
            {
                Name = "rid",
                Value = rid.Restrictions is null ? rid.Id + " " + direction : rid.Id + " " + direction + " " + rid.Restrictions
            });
        }

        if (local.Simulcast is { } simulcast)
        {
            string value = simulcast.Send is { Length: > 0 } send
                ? (simulcast.Receive is { Length: > 0 } receive ? "send " + send + " recv " + receive : "send " + send)
                : "recv " + simulcast.Receive;
            list.Add(new SdpAttribute { Name = "simulcast", Value = value });
        }
    }

    /// <summary>
    /// Gets the restriction identifiers an answer accepts to receive as simulcast (RFC 8853 section 5.3.3): those its <c>a=simulcast</c> line lists
    /// after <c>recv</c> that also have an <c>a=rid</c> line with the direction <c>recv</c>, in the line's order, a leading pause mark (<c>~</c>)
    /// ignored (RFC 7728 is not supported). Empty when the section has no such line, or more than one, which disables simulcast
    /// (RFC 8853 section 5.3.2): the offerer then must not send it.
    /// </summary>
    /// <param name="answer">The media-level attributes of the answer's section.</param>
    public static IReadOnlyList<string> SimulcastReceiveRids(ReadOnlySpan<SdpAttribute> answer)
    {
        string? line = null;
        var received = new HashSet<string>(StringComparer.Ordinal);
        foreach (SdpAttribute attribute in answer)
        {
            if (attribute.Name.Equals("simulcast", StringComparison.Ordinal))
            {
                if (line is not null)
                {
                    return [];
                }

                line = attribute.Value ?? string.Empty;
            }
            else if (attribute.Name.Equals("rid", StringComparison.Ordinal) && attribute.Value is { } value &&
                value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var id, "recv", ..])
            {
                _ = received.Add(id);
            }
        }

        var rids = new List<string>();
        string[] parts = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        for (int i = 0; i + 1 < parts.Length; i += 2)
        {
            if (parts[i] != "recv")
            {
                continue;
            }

            foreach (string listed in parts[i + 1].Split([';', ',']))
            {
                string id = listed.StartsWith('~') ? listed[1..] : listed;
                if (received.Contains(id) && !rids.Contains(id))
                {
                    rids.Add(id);
                }
            }
        }

        return rids;
    }

    private static bool HasAttribute(ReadOnlySpan<SdpAttribute> attributes, string name)
    {
        foreach (SdpAttribute attribute in attributes)
        {
            if (attribute.Name.Equals(name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // The offered formats as the answer sees them: in the offer's order, each with its rtpmap (the static table fills in a
    // missing one), fmtp and RTCP feedback. A payload type with no rtpmap and no static binding is skipped.
    private static SdpMediaFormat[] ParseOffered(in SdpMediaSection remote, SdpFormatRules rules)
    {
        ReadOnlySpan<byte> payloadTypes = remote.PayloadTypes.Span;
        var formats = new List<SdpMediaFormat>(payloadTypes.Length);
        foreach (byte payloadType in payloadTypes)
        {
            if (!TryResolveRtpMap(remote.RtpMaps.Span, payloadType, rules, out SdpRtpMap map))
            {
                continue;
            }

            var feedback = new List<SdpRtcpFeedback>();
            foreach (SdpRtcpFeedback item in remote.RtcpFeedback.Span)
            {
                if (item.PayloadType == payloadType)
                {
                    feedback.Add(item);
                }
            }

            formats.Add(new SdpMediaFormat { RtpMap = map, Fmtp = FindFmtp(remote.Fmtps.Span, payloadType), RtcpFeedback = feedback.ToArray() });
        }

        return formats.ToArray();
    }

    private static bool ValidateOffered(SdpMediaFormat[] offered, SdpFormatRules rules, out SdpNegotiationError error)
    {
        foreach (SdpMediaFormat format in offered)
        {
            if (rules.TryGet(format.RtpMap.EncodingName, out ISdpFormatRules formatRules) &&
                !formatRules.Validate(format, offered, out string? reason))
            {
                error = new SdpNegotiationError(SdpNegotiationErrorKind.MissingPrimaryFormat, format.PayloadType, reason ?? "The format is not valid.");
                return false;
            }
        }

        error = default;
        return true;
    }

    // Walks the preferred side (local, or the offer with PreferRemoteOrder) and pairs each format with the first matching
    // one on the other side (pjmedia sdp_neg.c:1400-1640 master/slave walk). Primary formats go first, so that an auxiliary
    // format (RTX, telephone-event, comfort noise) is paired with the primaries the answer holds; the result is put back in
    // the preferred order.
    private static List<Match> MatchFormats(SdpMediaFormat[] offered, ReadOnlySpan<SdpMediaFormat> local, SdpAnswerPolicy policy, SdpFormatRules rules)
    {
        bool offeredFirst = policy.PreferRemoteOrder;
        ReadOnlySpan<SdpMediaFormat> masters = offeredFirst ? offered : local;
        ReadOnlySpan<SdpMediaFormat> slaves = offeredFirst ? local : offered;
        var matches = new List<Match>();
        bool primaryFound = false;
        for (int pass = 0; pass < 2; pass++)
        {
            bool auxiliaryPass = pass == 1;
            for (int i = 0; i < masters.Length; i++)
            {
                SdpMediaFormat master = masters[i];
                ISdpFormatRules formatRules = rules.Find(master.RtpMap.EncodingName);
                bool auxiliary = formatRules.IsAuxiliary(master);
                if (auxiliary != auxiliaryPass || (!auxiliary && policy.SingleCodec && primaryFound))
                {
                    continue;
                }

                foreach (SdpMediaFormat slave in slaves)
                {
                    SdpMediaFormat offeredFormat = offeredFirst ? master : slave;
                    SdpMediaFormat localFormat = offeredFirst ? slave : master;
                    if (!offeredFormat.RtpMap.EncodingName.Equals(localFormat.RtpMap.EncodingName, StringComparison.OrdinalIgnoreCase) ||
                        !formatRules.TryMatch(offeredFormat, localFormat) ||
                        ContainsPayloadType(matches, offeredFormat.PayloadType, localFormat.PayloadType))
                    {
                        continue;
                    }

                    SdpPairing pairing = SdpPairing.Paired;
                    if (auxiliary)
                    {
                        pairing = formatRules.Pair(offeredFormat, localFormat, ToMatches(matches, primariesOnly: true));
                        if (pairing == SdpPairing.Unpaired)
                        {
                            continue;
                        }

                        // One auxiliary format per clock rate or primary (pjmedia sdp_neg.c:1580-1592 for telephone-event).
                        if (formatRules.IsDuplicate(offeredFormat, ToMatches(matches, primariesOnly: false)))
                        {
                            break;
                        }
                    }

                    if (!formatRules.AnswerFmtp(offeredFormat, localFormat, out string? fmtp))
                    {
                        break;
                    }

                    matches.Add(new Match(i, offeredFormat, localFormat, fmtp, auxiliary, pairing));
                    primaryFound |= !auxiliary;
                    break;
                }
            }
        }

        matches.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        return matches;
    }

    // pjmedia sdp_neg.c:1715-1780: a telephone-event format survives when its clock equals a chosen codec's clock; with no
    // such format, the first matched one is put back (unless the policy needs the clock to match). Formats with no pairing
    // are dropped from the answer already.
    private static void SelectAuxiliaryFormats(List<Match> matches, SdpAnswerPolicy policy)
    {
        var keptFallbacks = new List<string>();
        int kept = 0;
        for (int i = 0; i < matches.Count; i++)
        {
            Match match = matches[i];
            if (match.Pairing == SdpPairing.Fallback)
            {
                string name = match.Offered.RtpMap.EncodingName;
                if (policy.RequireTelephoneEventClockMatch ||
                    HasPairedOfEncoding(matches, name) ||
                    keptFallbacks.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                keptFallbacks.Add(name);
            }

            matches[kept++] = match;
        }

        matches.RemoveRange(kept, matches.Count - kept);
    }

    private static bool HasPairedOfEncoding(List<Match> matches, string encodingName)
    {
        foreach (Match match in matches)
        {
            if (match.Auxiliary && match.Pairing == SdpPairing.Paired &&
                match.Offered.RtpMap.EncodingName.Equals(encodingName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static SdpFormatMatch[] ToMatches(List<Match> matches, bool primariesOnly)
    {
        var list = new List<SdpFormatMatch>(matches.Count);
        foreach (Match match in matches)
        {
            if (!primariesOnly || !match.Auxiliary)
            {
                list.Add(new SdpFormatMatch(match.Offered, match.Local));
            }
        }

        return list.ToArray();
    }

    private static bool ContainsPayloadType(List<Match> matches, byte offeredPayloadType, byte localPayloadType)
    {
        foreach (Match match in matches)
        {
            if (match.Offered.PayloadType == offeredPayloadType || match.Local.PayloadType == localPayloadType)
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

    // The offer's feedback for the format (RFC 4585 section 4.2). A wildcard (*) offer covers every format; a null payload
    // type asks for the wildcard itself when wildcardNeedsWildcard is set (the answer check of RFC 9429 section 5.11), and for
    // any offer of the type otherwise (the local wildcard feedback of an answer).
    private static bool RemoteOffersFeedback(
        ReadOnlySpan<SdpRtcpFeedback> remoteFeedback,
        byte? payloadType,
        in SdpRtcpFeedback local,
        bool wildcardNeedsWildcard = false)
    {
        foreach (SdpRtcpFeedback remote in remoteFeedback)
        {
            bool payloadMatches = remote.PayloadType is null ||
                (payloadType is null && !wildcardNeedsWildcard) ||
                remote.PayloadType == payloadType;
            if (payloadMatches &&
                remote.Type.Equals(local.Type, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(remote.Parameters, local.Parameters, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // RFC 8285 section 7: identifiers in the valid range are kept; 4096-4351 are remapped to a free identifier; an extension the
    // local side does not have is removed, and so is one whose direction the local side cannot use.
    private static SdpExtMap[] AnswerExtMaps(ReadOnlySpan<SdpExtMap> localExtMaps, ReadOnlySpan<SdpExtMap> remoteExtMaps)
    {
        if (localExtMaps.IsEmpty || remoteExtMaps.IsEmpty)
        {
            return [];
        }

        var taken = new HashSet<int>();
        foreach (SdpExtMap remote in remoteExtMaps)
        {
            if (IsValidExtensionId(remote.Id))
            {
                taken.Add(remote.Id);
            }
        }

        var chosenExtended = new HashSet<int>();
        var answered = new List<SdpExtMap>();
        var answeredIds = new HashSet<int>();
        foreach (SdpExtMap local in localExtMaps)
        {
            foreach (SdpExtMap remote in remoteExtMaps)
            {
                if (!local.Uri.Equals(remote.Uri, StringComparison.Ordinal))
                {
                    continue;
                }

                bool extended = remote.Id is >= FirstExtendedExtensionId and <= LastExtendedExtensionId;
                if (!extended && (!IsValidExtensionId(remote.Id) || answeredIds.Contains(remote.Id)))
                {
                    continue;
                }

                // Mutually exclusive alternatives share one extended identifier; the answer picks at most one.
                if (extended && chosenExtended.Contains(remote.Id))
                {
                    continue;
                }

                if (!TryAnswerExtensionDirection(remote.Direction, local.Direction, out string? direction))
                {
                    break;
                }

                int id = remote.Id;
                if (extended)
                {
                    id = FreeExtensionId(taken);
                    if (id < 0)
                    {
                        break;
                    }

                    taken.Add(id);
                    chosenExtended.Add(remote.Id);
                }

                answeredIds.Add(id);
                answered.Add(new SdpExtMap { Id = id, Direction = direction, Uri = local.Uri, Attributes = local.Attributes });
                break;
            }
        }

        return answered.ToArray();
    }

    private static bool IsValidExtensionId(int id) => id is >= 1 and <= LastExtensionId;

    // The lowest unused identifier of the one-byte range, then of the two-byte range (15 is reserved in the one-byte form).
    private static int FreeExtensionId(HashSet<int> taken)
    {
        for (int id = 1; id <= LastExtensionId; id++)
        {
            if (id != ReservedOneByteExtensionId && !taken.Contains(id))
            {
                return id;
            }
        }

        return -1;
    }

    // RFC 8285 section 7: an extension marked sendonly is answered recvonly if wanted, a recvonly one sendonly; an extension
    // the answerer cannot use in the offered direction is removed. With no offered direction the local qualifier stays.
    private static bool TryAnswerExtensionDirection(string? offered, string? local, out string? answer)
    {
        answer = local;
        if (offered is null)
        {
            return true;
        }

        if (!TryParseDirection(offered, out SdpMediaDirection offeredDirection))
        {
            return false;
        }

        SdpMediaDirection localDirection = SdpMediaDirection.SendRecv;
        if (local is not null && !TryParseDirection(local, out localDirection))
        {
            return false;
        }

        SdpMediaDirection result = AnswerDirection(offeredDirection, localDirection);
        if (result == SdpMediaDirection.Inactive && offeredDirection != SdpMediaDirection.Inactive)
        {
            return false;
        }

        answer = result switch
        {
            SdpMediaDirection.SendRecv => local,
            SdpMediaDirection.SendOnly => "sendonly",
            SdpMediaDirection.RecvOnly => "recvonly",
            _ => "inactive"
        };
        return true;
    }

    private static bool TryParseDirection(string text, out SdpMediaDirection direction)
    {
        switch (text)
        {
            case "sendrecv":
                direction = SdpMediaDirection.SendRecv;
                return true;
            case "sendonly":
                direction = SdpMediaDirection.SendOnly;
                return true;
            case "recvonly":
                direction = SdpMediaDirection.RecvOnly;
                return true;
            case "inactive":
                direction = SdpMediaDirection.Inactive;
                return true;
            default:
                direction = default;
                return false;
        }
    }

    private readonly record struct Match(
        int Order,
        SdpMediaFormat Offered,
        SdpMediaFormat Local,
        string? Fmtp,
        bool Auxiliary,
        SdpPairing Pairing);
}
