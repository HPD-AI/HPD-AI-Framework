#nullable enable

using HPD.Media.RtpTransport;
using HPD.Media.Sdp;

namespace HPD.Media.WebRTC;

/// <summary>
/// The header-extension identifiers of one connection (RFC 9143 section 12: one identifier space covers the bundle, so a URI keeps
/// its identifier in every section). The audio level, the absolute send time, the draft-01 transport-wide sequence number, the media
/// identifier, the playout delay and the video orientation take 1, 2, 3, 4, 5 and 13, the numbers browsers use; the other extensions take
/// the lowest free one from 1 to 14 (RFC 8285 section 4.2). An identifier a peer used for an extension stays that extension's, across
/// renegotiations, and an identifier a peer used for any extension is not given to another one.
/// </summary>
internal sealed class WebRtcExtensionRegistry
{
    private const int FirstId = 1;
    private const int LastOneByteId = 14;
    private const int ReservedOneByteId = 15;
    private const int LastId = 255;
    private const int PlayoutDelayDefaultId = 5;
    private const int VideoOrientationDefaultId = 13;
    private const int AudioLevelDefaultId = 1;
    private const int AbsoluteSendTimeDefaultId = 2;
    private const int TransportSequenceNumberDefaultId = 3;
    private const int MidDefaultId = 4;
    private const int RidDefaultId = 10;
    private const int RepairedRidDefaultId = 11;

    private readonly IReadOnlyList<RtpHeaderExtensionCapability> capabilities;
    private readonly bool offerSequenceNumber;
    private readonly Dictionary<string, int> ids = new(StringComparer.Ordinal);
    private readonly object gate = new();

    // Every identifier a peer's description used, and the URIs it used them for.
    private readonly HashSet<int> peerIds = [];
    private readonly HashSet<string> peerUris = new(StringComparer.Ordinal);

    /// <param name="capabilities">The extensions the connection offers and accepts.</param>
    /// <param name="offerSequenceNumber">Whether the transport-wide sequence number is offered: transport-wide feedback needs it, RFC 8888 does not.</param>
    public WebRtcExtensionRegistry(IReadOnlyList<RtpHeaderExtensionCapability> capabilities, bool offerSequenceNumber)
    {
        this.capabilities = capabilities;
        this.offerSequenceNumber = offerSequenceNumber;

        // The extensions with well-known numbers claim them first, so the list's order does not move them.
        foreach (RtpHeaderExtensionCapability capability in capabilities)
        {
            if (DefaultId(capability.Uri) is { } wanted && !ids.ContainsValue(wanted))
            {
                ids[capability.Uri] = wanted;
            }
        }

        foreach (RtpHeaderExtensionCapability capability in capabilities)
        {
            if (!ids.ContainsKey(capability.Uri))
            {
                int free = LowestFreeLocked();
                if (free > LastOneByteId)
                {
                    throw new InvalidOperationException("The connection offers more header extensions than the one-byte identifier space holds (1 to 14).");
                }

                ids[capability.Uri] = free;
            }
        }

        // The stream identifiers (RFC 8852) are offered only by a section that sends simulcast, but have their numbers from the start.
        foreach (string uri in (string[])[RtpHeaderExtension.RidUri, RtpHeaderExtension.RepairedRidUri])
        {
            if (!ids.ContainsKey(uri))
            {
                ids[uri] = ids.ContainsValue(DefaultId(uri)!.Value) ? LowestFreeLocked() : DefaultId(uri)!.Value;
            }
        }
    }

    /// <summary>Gets the extensions to offer for a kind, in the capabilities' order, with the connection's identifiers.</summary>
    public SdpExtMap[] Offer(RtpMediaKind kind) => Extensions(kind, answering: false);

    /// <summary>
    /// Gets the extensions to offer for a section that sends simulcast: those of <see cref="Offer"/>, and the stream identifier and repaired stream
    /// identifier of RFC 8852, which name its encodings in the packets.
    /// </summary>
    public SdpExtMap[] OfferSimulcast(RtpMediaKind kind)
    {
        var offered = new List<SdpExtMap>(Offer(kind));
        lock (gate)
        {
            foreach (string uri in (string[])[RtpHeaderExtension.RidUri, RtpHeaderExtension.RepairedRidUri])
            {
                if (!offered.Exists(map => map.Uri.Equals(uri, StringComparison.Ordinal)))
                {
                    offered.Add(new SdpExtMap { Id = ids[uri], Uri = uri });
                }
            }
        }

        return [.. offered];
    }

    /// <summary>
    /// Gets the extensions an answer may keep for a kind: the ones <see cref="Offer"/> lists and the ones the connection only answers
    /// (<see cref="RtpHeaderExtensionCapability.AnswerOnly"/>).
    /// </summary>
    public SdpExtMap[] Answerable(RtpMediaKind kind) => Extensions(kind, answering: true);

    private SdpExtMap[] Extensions(RtpMediaKind kind, bool answering)
    {
        lock (gate)
        {
            var offered = new List<SdpExtMap>(capabilities.Count);
            foreach (RtpHeaderExtensionCapability capability in capabilities)
            {
                if (capability.OffersFor(kind) && (answering || (!capability.AnswerOnly && (offerSequenceNumber || !IsSequenceNumber(capability.Uri)) &&
                        (kind == RtpMediaKind.Video || !capability.Uri.Equals(RtpHeaderExtension.AbsoluteSendTimeUri, StringComparison.Ordinal)))))
                {
                    offered.Add(new SdpExtMap
                    {
                        Id = ids[capability.Uri],
                        Uri = capability.Uri,
                        Direction = capability.Direction switch
                        {
                            RtpHeaderExtensionDirection.SendOnly => "sendonly",
                            RtpHeaderExtensionDirection.ReceiveOnly => "recvonly",
                            _ => null
                        }
                    });
                }
            }

            return [.. offered];
        }
    }

    /// <summary>
    /// Records the identifiers a peer's description uses. The ones it uses for extensions this side supports are the connection's from now
    /// on; an extension of this side that had one of the others moves to a free identifier, above 14 when the one-byte ones ran out.
    /// </summary>
    public void Learn(ReadOnlySpan<SdpExtMap> extMaps)
    {
        lock (gate)
        {
            foreach (SdpExtMap map in extMaps)
            {
                if (map.Id is < FirstId or > LastId)
                {
                    continue;
                }

                peerIds.Add(map.Id);
                bool supported = ids.TryGetValue(map.Uri, out int current);
                if (supported)
                {
                    peerUris.Add(map.Uri);
                    if (current == map.Id)
                    {
                        continue;
                    }
                }

                string? displaced = null;
                foreach (KeyValuePair<string, int> other in ids)
                {
                    if (other.Value == map.Id && !other.Key.Equals(map.Uri, StringComparison.Ordinal))
                    {
                        displaced = other.Key;
                        break;
                    }
                }

                // A peer that gives one identifier two meanings breaks the bundle; an extension it agreed on is not moved for the second one.
                if (!supported && displaced is not null && peerUris.Contains(displaced))
                {
                    continue;
                }

                if (supported)
                {
                    ids[map.Uri] = map.Id;
                }

                if (displaced is not null)
                {
                    ids.Remove(displaced);
                    ids[displaced] = LowestFreeLocked();
                }
            }
        }
    }

    /// <summary>
    /// The extensions an answer agreed, from this side's point of view: only the ones this side supports (RFC 8834 section 4.1
    /// ignores the rest), with the direction reversed when the peer wrote the answer.
    /// </summary>
    public RtpHeaderExtension[] Negotiated(ReadOnlySpan<SdpExtMap> answered, bool localWroteAnswer, RtpMediaKind kind)
    {
        var agreed = new List<RtpHeaderExtension>(answered.Length);
        foreach (SdpExtMap map in answered)
        {
            if (map.Id is < FirstId or > 255 || !Supports(map.Uri, kind))
            {
                continue;
            }

            RtpHeaderExtensionDirection? direction = map.Direction switch
            {
                null or "sendrecv" => RtpHeaderExtensionDirection.SendReceive,
                "sendonly" => localWroteAnswer ? RtpHeaderExtensionDirection.SendOnly : RtpHeaderExtensionDirection.ReceiveOnly,
                "recvonly" => localWroteAnswer ? RtpHeaderExtensionDirection.ReceiveOnly : RtpHeaderExtensionDirection.SendOnly,
                _ => null
            };
            if (direction is { } resolved)
            {
                agreed.Add(new RtpHeaderExtension { Id = map.Id, Uri = map.Uri, Direction = resolved });
            }
        }

        return [.. agreed];
    }

    private bool Supports(string uri, RtpMediaKind kind)
    {
        if (kind == RtpMediaKind.Video && RtpHeaderExtension.KindOf(uri) is RtpHeaderExtensionKind.Rid or RtpHeaderExtensionKind.RepairedRid)
        {
            return true;
        }

        foreach (RtpHeaderExtensionCapability capability in capabilities)
        {
            if (capability.Uri.Equals(uri, StringComparison.Ordinal) && capability.OffersFor(kind))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSequenceNumber(string uri) => RtpHeaderExtension.KindOf(uri) is RtpHeaderExtensionKind.TransportSequenceNumber or RtpHeaderExtensionKind.TransportSequenceNumberV2;

    private static int? DefaultId(string uri) => RtpHeaderExtension.KindOf(uri) switch
    {
        RtpHeaderExtensionKind.AudioLevel => AudioLevelDefaultId,
        RtpHeaderExtensionKind.AbsoluteSendTime => AbsoluteSendTimeDefaultId,
        RtpHeaderExtensionKind.TransportSequenceNumber => TransportSequenceNumberDefaultId,
        RtpHeaderExtensionKind.Mid => MidDefaultId,
        RtpHeaderExtensionKind.Rid => RidDefaultId,
        RtpHeaderExtensionKind.RepairedRid => RepairedRidDefaultId,
        RtpHeaderExtensionKind.PlayoutDelay => PlayoutDelayDefaultId,
        RtpHeaderExtensionKind.VideoOrientation => VideoOrientationDefaultId,
        _ => null
    };

    private int LowestFreeLocked()
    {
        for (int candidate = FirstId; candidate <= LastId; candidate++)
        {
            if (candidate != ReservedOneByteId && !ids.ContainsValue(candidate) && !peerIds.Contains(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("The header extension identifiers are exhausted.");
    }
}

/// <summary>Reads the codecs a negotiation settled from the sections of an exchange.</summary>
internal static class WebRtcNegotiatedMedia
{
    /// <summary>
    /// The codec this side sends: the first format of the answer that carries media and that this side can encode
    /// (<see cref="WebRtcCodecTable.IsDecodeOnly"/>), with the answer's feedback for it. A video codec is taken without <c>goog-remb</c>:
    /// a section that receives agrees it for what this side receives, and what is sent is controlled by transport-wide feedback
    /// (V-S6 group video design section 5), so a peer's REMB does not bound it.
    /// </summary>
    public static RtpCodecParameters? SendCodec(in SdpMediaSection answer, SdpFormatRules rules, WebRtcCodecTable table, IReadOnlyList<RtpCodecCapability> selection)
    {
        foreach (byte payloadType in answer.PayloadTypes.Span)
        {
            if (TryDescribe(answer, payloadType, rules, out RtpCodecParameters? codec) && !IsAuxiliary(codec!.MimeType) &&
                !table.IsDecodeOnly(Format(answer, payloadType, rules), selection))
            {
                return answer.Kind != SdpMediaKind.Video
                    ? codec
                    : codec with { RtcpFeedback = [.. codec.RtcpFeedback.Where(static feedback => feedback != RtpRtcpFeedback.ReceiverEstimatedMaximumBitrate)] };
            }
        }

        return null;
    }

    /// <summary>The telephone-event and comfort-noise formats of the answer: the auxiliary payload types the sender may send beside its codec.</summary>
    public static RtpCodecParameters[] SendAuxiliaryCodecs(in SdpMediaSection answer, SdpFormatRules rules)
    {
        var codecs = new List<RtpCodecParameters>();
        foreach (byte payloadType in answer.PayloadTypes.Span)
        {
            if (TryDescribe(answer, payloadType, rules, out RtpCodecParameters? codec) &&
                (codec!.MimeType.EndsWith("/telephone-event", StringComparison.OrdinalIgnoreCase) ||
                 codec.MimeType.EndsWith("/CN", StringComparison.OrdinalIgnoreCase)))
            {
                codecs.Add(codec);
            }
        }

        return [.. codecs];
    }

    /// <summary>
    /// The RTX format the answer pairs with the send codec (RFC 4588 section 8.1: <c>apt</c> names the primary's payload type), with its
    /// <c>rtx-time</c>, or null when the answer has none for it.
    /// </summary>
    public static RtpRtxParameters? SendRtx(in SdpMediaSection answer, SdpFormatRules rules, RtpCodecParameters? primary)
    {
        if (primary is null)
        {
            return null;
        }

        foreach (byte payloadType in answer.PayloadTypes.Span)
        {
            if (TryDescribe(answer, payloadType, rules, out RtpCodecParameters? codec) &&
                codec!.TryGetRtxParameters(out byte apt, out TimeSpan? rtxTime) &&
                apt == primary.PayloadType)
            {
                return new RtpRtxParameters(payloadType, rtxTime);
            }
        }

        return null;
    }

    /// <summary>Every format of a section, as the payload types the receiver accepts: the local section lists what this side receives.</summary>
    public static RtpCodecParameters[] ReceiveCodecs(in SdpMediaSection local, SdpFormatRules rules)
    {
        var codecs = new List<RtpCodecParameters>(local.PayloadTypes.Length);
        foreach (byte payloadType in local.PayloadTypes.Span)
        {
            if (TryDescribe(local, payloadType, rules, out RtpCodecParameters? codec))
            {
                codecs.Add(codec!);
            }
        }

        return [.. codecs];
    }

    /// <summary>Whether a MIME type is a format that carries no media of its own: telephone events, comfort noise, RED, RTX, and FEC.</summary>
    public static bool IsAuxiliary(string mimeType) =>
        mimeType.EndsWith("/telephone-event", StringComparison.OrdinalIgnoreCase) ||
        mimeType.EndsWith("/CN", StringComparison.OrdinalIgnoreCase) ||
        mimeType.EndsWith("/red", StringComparison.OrdinalIgnoreCase) ||
        mimeType.EndsWith("/rtx", StringComparison.OrdinalIgnoreCase) ||
        mimeType.EndsWith("/ulpfec", StringComparison.OrdinalIgnoreCase) ||
        mimeType.Contains("/flexfec", StringComparison.OrdinalIgnoreCase);

    private static SdpMediaFormat Format(in SdpMediaSection section, byte payloadType, SdpFormatRules rules)
    {
        _ = SdpMediaNegotiator.TryResolveRtpMap(section.RtpMaps.Span, payloadType, rules, out SdpRtpMap map);
        string? fmtp = null;
        foreach (SdpFmtp candidate in section.Fmtps.Span)
        {
            if (candidate.PayloadType == payloadType)
            {
                fmtp = candidate.Parameters;
                break;
            }
        }

        return new SdpMediaFormat { RtpMap = map, Fmtp = fmtp };
    }

    private static bool TryDescribe(in SdpMediaSection section, byte payloadType, SdpFormatRules rules, out RtpCodecParameters? codec)
    {
        codec = null;
        if (!SdpMediaNegotiator.TryResolveRtpMap(section.RtpMaps.Span, payloadType, rules, out SdpRtpMap map))
        {
            return false;
        }

        string? fmtp = null;
        foreach (SdpFmtp candidate in section.Fmtps.Span)
        {
            if (candidate.PayloadType == payloadType)
            {
                fmtp = candidate.Parameters;
                break;
            }
        }

        var feedback = new List<RtpRtcpFeedback>();
        foreach (SdpRtcpFeedback item in section.RtcpFeedback.Span)
        {
            if (item.PayloadType is null || item.PayloadType == payloadType)
            {
                feedback.Add(new RtpRtcpFeedback(item.Type, string.IsNullOrEmpty(item.Parameters) ? null : item.Parameters));
            }
        }

        codec = new RtpCodecParameters
        {
            PayloadType = payloadType,
            MimeType = (section.Kind == SdpMediaKind.Video ? "video/" : "audio/") + map.EncodingName,
            ClockRate = map.ClockRate,
            Channels = map.ChannelCount ?? 0,
            SdpFmtpLine = fmtp,
            RtcpFeedback = feedback
        };
        return true;
    }
}

/// <summary>
/// The checks a remote description must pass before it is applied: the section rules of RFC 9429 sections 5.10 and 5.11
/// (<see cref="SdpMediaNegotiator.TryValidateRemote"/>, <see cref="SdpMediaNegotiator.TryValidateAnswer"/>) and the rules of
/// the bundle across sections, which belong to the connection that owns the group: one header-extension identifier names one
/// extension in every bundled section (RFC 9143 section 12), and a payload type is shared by sections only with an identical
/// codec configuration (RFC 9143 section 9.1.1).
/// </summary>
internal static class WebRtcDescriptionValidator
{
    /// <summary>Checks a remote offer; returns why it cannot be applied, or null.</summary>
    public static string? ValidateOffer(in WebRtcParsedSessionDescription offer, SdpFormatRules rules)
    {
        foreach (WebRtcMediaDescription media in offer.MediaDescriptions.Span)
        {
            if (!media.IsRejected && media.SdpMedia.Kind is SdpMediaKind.Audio or SdpMediaKind.Video &&
                !SdpMediaNegotiator.TryValidateRemote(media.SdpMedia, rules, out SdpNegotiationError error))
            {
                return error.Message;
            }
        }

        return ValidateBundle(offer);
    }

    /// <summary>Checks a remote answer against the local offer it answers; returns why it cannot be applied, or null.</summary>
    public static string? ValidateAnswer(in WebRtcParsedSessionDescription offer, in WebRtcParsedSessionDescription answer)
    {
        foreach (WebRtcMediaDescription offered in offer.MediaDescriptions.Span)
        {
            if (offered.IsRejected || offered.Mid is not { } mid)
            {
                continue;
            }

            foreach (WebRtcMediaDescription answered in answer.MediaDescriptions.Span)
            {
                if (!answered.IsRejected && string.Equals(answered.Mid, mid, StringComparison.Ordinal) &&
                    !SdpMediaNegotiator.TryValidateAnswer(offered.SdpMedia, answered.SdpMedia, out SdpNegotiationError error))
                {
                    return error.Message;
                }
            }
        }

        return ValidateBundle(answer);
    }

    private static string? ValidateBundle(in WebRtcParsedSessionDescription description)
    {
        ReadOnlySpan<string> bundled = description.Sdp.BundleMids.Span;
        var extensions = new Dictionary<int, string>();
        var payloads = new Dictionary<byte, SdpMediaSection>();
        foreach (WebRtcMediaDescription media in description.MediaDescriptions.Span)
        {
            if (media.IsRejected || media.Mid is not { } mid || !Contains(bundled, mid))
            {
                continue;
            }

            foreach (SdpExtMap map in media.SdpMedia.ExtMaps.Span)
            {
                if (extensions.TryGetValue(map.Id, out string? uri) && !uri.Equals(map.Uri, StringComparison.Ordinal))
                {
                    return $"Header extension identifier {map.Id} names {uri} and {map.Uri} in the bundled sections; one identifier names one extension in a bundle (RFC 9143 section 12).";
                }

                extensions[map.Id] = map.Uri;
            }

            foreach (byte payloadType in media.SdpMedia.PayloadTypes.Span)
            {
                if (payloads.TryGetValue(payloadType, out SdpMediaSection other))
                {
                    if (!SameConfiguration(other, media.SdpMedia, payloadType))
                    {
                        return $"Payload type {payloadType} has different codec configurations in the bundled sections; a number is shared only with an identical configuration (RFC 9143 section 9.1.1).";
                    }
                }
                else
                {
                    payloads[payloadType] = media.SdpMedia;
                }
            }
        }

        return null;
    }

    private static bool Contains(ReadOnlySpan<string> mids, string mid)
    {
        foreach (string candidate in mids)
        {
            if (candidate.Equals(mid, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The same media type, encoding name, clock rate, channels, and RTCP feedback for one payload type in two sections (RFC 9143
    /// section 9.1.1, RFC 8859), and for video the same <c>apt</c> and <c>packetization-mode</c>. Other format parameters are not
    /// compared: codecs differ in encoder-side parameters per section in practice (a server's answer carries <c>usedtx</c> on the
    /// published section only), and none of them changes how packets are parsed or demultiplexed.
    /// </summary>
    private static bool SameConfiguration(in SdpMediaSection left, in SdpMediaSection right, byte payloadType)
    {
        if (left.Kind != right.Kind)
        {
            return false;
        }

        bool leftMapped = TryFindRtpMap(left, payloadType, out SdpRtpMap leftMap);
        bool rightMapped = TryFindRtpMap(right, payloadType, out SdpRtpMap rightMap);
        if (leftMapped != rightMapped ||
            (leftMapped && (!leftMap.EncodingName.Equals(rightMap.EncodingName, StringComparison.OrdinalIgnoreCase) ||
                leftMap.ClockRate != rightMap.ClockRate ||
                (leftMap.ChannelCount ?? 1) != (rightMap.ChannelCount ?? 1))))
        {
            return false;
        }

        // RTX is parsed through its apt, and H.264 packets through their packetization mode (RFC 6184 section 6): video sections that share
        // a number must say the same.
        if (left.Kind == SdpMediaKind.Video && !SamePacketFormat(left, right, payloadType))
        {
            return false;
        }

        return SameFeedback(left, right, payloadType);
    }

    private static bool SamePacketFormat(in SdpMediaSection left, in SdpMediaSection right, byte payloadType)
    {
        static (string? Apt, string Mode) Read(in SdpMediaSection section, byte payloadType)
        {
            foreach (SdpFmtp fmtp in section.Fmtps.Span)
            {
                if (fmtp.PayloadType == payloadType)
                {
                    string? apt = SdpFormatText.TryGetParameter(fmtp.Parameters, "apt", out ReadOnlySpan<char> associated) ? associated.ToString() : null;
                    return (apt, SdpFormatText.TryGetParameter(fmtp.Parameters, "packetization-mode", out ReadOnlySpan<char> mode) ? mode.ToString() : "0");
                }
            }

            return (null, "0");
        }

        return Read(left, payloadType) == Read(right, payloadType);
    }

    private static bool TryFindRtpMap(in SdpMediaSection section, byte payloadType, out SdpRtpMap map)
    {
        foreach (SdpRtpMap candidate in section.RtpMaps.Span)
        {
            if (candidate.PayloadType == payloadType)
            {
                map = candidate;
                return true;
            }
        }

        map = default;
        return false;
    }

    private static bool SameFeedback(in SdpMediaSection left, in SdpMediaSection right, byte payloadType)
    {
        static List<string> Collect(in SdpMediaSection section, byte payloadType)
        {
            var items = new List<string>();
            foreach (SdpRtcpFeedback item in section.RtcpFeedback.Span)
            {
                if (item.PayloadType == payloadType)
                {
                    items.Add(item.Type + " " + item.Parameters);
                }
            }

            items.Sort(StringComparer.Ordinal);
            return items;
        }

        return Collect(left, payloadType).SequenceEqual(Collect(right, payloadType), StringComparer.Ordinal);
    }
}
