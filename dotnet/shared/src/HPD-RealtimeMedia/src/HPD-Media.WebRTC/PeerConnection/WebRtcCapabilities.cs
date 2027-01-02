#nullable enable

using HPD.Media.RtpTransport;
using HPD.Media.Sdp;

namespace HPD.Media.WebRTC;

/// <summary>
/// A codec a peer connection can offer or accept (W3C WebRTC <c>RTCRtpCodecCapability</c>): what it is, not how a session
/// numbers it.
/// </summary>
public sealed record RtpCodecCapability : RtpCodec
{
    /// <summary>Gets the media kind.</summary>
    public required RtpMediaKind Kind { get; init; }

    /// <summary>
    /// Gets a value indicating whether this side can send the codec. A section lists what matches its direction (design V-S5 section 3.2): a
    /// section that only sends lists what is encoded, one that sends and receives what is both encoded and decoded, an inactive one either.
    /// True by default.
    /// </summary>
    public bool CanEncode { get; init; } = true;

    /// <summary>Gets a value indicating whether this side can receive the codec. True by default. See <see cref="CanEncode"/>.</summary>
    public bool CanDecode { get; init; } = true;

    /// <summary>
    /// Gets the RTCP feedback the codec offers and accepts (<c>a=rtcp-fb</c>). Generic NACK is the entry
    /// <see cref="RtpRtcpFeedback.Nack"/>: with it the peer can ask for lost packets of the sent stream, which are resent from
    /// the retransmission store. A video codec with it is offered with an RTX format (RFC 4588).
    /// </summary>
    public IReadOnlyList<RtpRtcpFeedback> RtcpFeedback { get; init; } = [];

    /// <summary>
    /// Gets the payload type to offer the codec with, or null to let the connection pick: the codec's static assignment
    /// (RFC 3551 section 6) when it has one, else a free dynamic number from 96, then from 35 (RFC 5761 section 4). A browser's numbers
    /// (Opus on 111) keep the description close to what browsers write. Once a peer agreed on a number it keeps it for the connection, and a
    /// number the peer gave another meaning is given up (RFC 3264 section 8.3.2).
    /// </summary>
    public byte? PayloadType { get; init; }

    /// <summary>Gets the encoding name of the SDP rtpmap line: the MIME type after the slash, such as <c>opus</c>.</summary>
    public string EncodingName => MimeType.Contains('/', StringComparison.Ordinal) ? MimeType[(MimeType.IndexOf('/', StringComparison.Ordinal) + 1)..] : MimeType;

    internal bool IsAuxiliary =>
        EncodingName.Equals("rtx", StringComparison.OrdinalIgnoreCase) ||
        EncodingName.Equals("red", StringComparison.OrdinalIgnoreCase) ||
        EncodingName.Equals("ulpfec", StringComparison.OrdinalIgnoreCase) ||
        EncodingName.StartsWith("flexfec", StringComparison.OrdinalIgnoreCase) ||
        EncodingName.Equals("CN", StringComparison.OrdinalIgnoreCase) ||
        EncodingName.Equals("telephone-event", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether two capabilities describe the same codec: the kind and the codec (<see cref="RtpCodec"/>).</summary>
    internal bool SameCodec(RtpCodecCapability other) => Kind == other.Kind && Matches(other);

    internal int EffectiveChannels => Channels <= 1 ? 1 : Channels;

    internal void Validate(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(MimeType, name + ".MimeType");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ClockRate, 0, name + ".ClockRate");
        ArgumentOutOfRangeException.ThrowIfNegative(Channels, name + ".Channels");
        ArgumentNullException.ThrowIfNull(RtcpFeedback, name + ".RtcpFeedback");
        if (PayloadType is > 127)
        {
            throw new ArgumentOutOfRangeException(name + ".PayloadType", PayloadType, "The payload type must be 0 to 127.");
        }

        if (!Enum.IsDefined(Kind))
        {
            throw new ArgumentOutOfRangeException(name + ".Kind", Kind, "The media kind is not defined.");
        }

        if (!CanEncode && !CanDecode)
        {
            throw new ArgumentException($"The codec {MimeType} can neither be encoded nor decoded.", name);
        }
    }
}

/// <summary>The codecs a connection offers and accepts, per media kind and in preference order.</summary>
public sealed record RtpCodecCapabilities
{
    /// <summary>Gets the audio codecs, in preference order.</summary>
    public required IReadOnlyList<RtpCodecCapability> Audio { get; init; }

    /// <summary>
    /// Gets the video codecs, in preference order. With none, offered video sections are rejected and no video transceiver can be added.
    /// The connection adds the RTX formats itself.
    /// </summary>
    public IReadOnlyList<RtpCodecCapability> Video { get; init; } = [];

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Audio, "options.Codecs.Audio");
        ArgumentNullException.ThrowIfNull(Video, "options.Codecs.Video");
        if (Audio.Count == 0)
        {
            throw new ArgumentException("At least one audio codec is required.", "options.Codecs.Audio");
        }

        ValidateList(Audio, RtpMediaKind.Audio, "options.Codecs.Audio", "An audio list holds audio codecs.");
        if (Video.Count != 0)
        {
            ValidateList(Video, RtpMediaKind.Video, "options.Codecs.Video", "A video list holds video codecs.");
        }
    }

    private static void ValidateList(IReadOnlyList<RtpCodecCapability> list, RtpMediaKind kind, string name, string wrongKind)
    {
        bool primary = false;
        for (int i = 0; i < list.Count; i++)
        {
            RtpCodecCapability codec = list[i] ?? throw new ArgumentNullException(name);
            codec.Validate($"{name}[{i}]");
            if (codec.Kind != kind)
            {
                throw new ArgumentException(wrongKind, $"{name}[{i}]");
            }

            if (kind == RtpMediaKind.Video && codec.EncodingName.Equals("rtx", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The connection adds the RTX format of each video codec; it is not listed.", $"{name}[{i}]");
            }

            primary |= !codec.IsAuxiliary;
            for (int j = 0; j < i; j++)
            {
                if (list[j].SameCodec(codec))
                {
                    throw new ArgumentException($"The codec {codec.MimeType} is listed twice.", $"{name}[{i}]");
                }
            }
        }

        if (!primary)
        {
            throw new ArgumentException($"At least one {(kind == RtpMediaKind.Audio ? "audio" : "video")} codec that is not telephone-event, comfort noise, RED, FEC or RTX is required.", name);
        }
    }

    /// <summary>Gets the capabilities of a kind.</summary>
    internal IReadOnlyList<RtpCodecCapability> For(RtpMediaKind kind) => kind == RtpMediaKind.Audio ? Audio : Video;
}

/// <summary>
/// A header extension a connection offers and accepts (W3C WebRTC <c>RTCRtpHeaderExtensionCapability</c>). The identifier is
/// not part of it: identifiers belong to the connection's registry (RFC 9143 section 12).
/// </summary>
public sealed record RtpHeaderExtensionCapability
{
    // Declared before Standard: static initialisers run in the order they are written.
    private static readonly RtpMediaKind[] BothKinds = [RtpMediaKind.Audio, RtpMediaKind.Video];

    /// <summary>Gets the extension's URI.</summary>
    public required string Uri { get; init; }

    /// <summary>Gets the media kinds the extension is offered for. Audio by default.</summary>
    public IReadOnlyList<RtpMediaKind> Kinds { get; init; } = [RtpMediaKind.Audio];

    /// <summary>Gets the direction the extension is offered with from this side. Both ways by default.</summary>
    public RtpHeaderExtensionDirection Direction { get; init; } = RtpHeaderExtensionDirection.SendReceive;

    /// <summary>
    /// Gets a value indicating whether the extension is only accepted: an answer carries it when the offer does, and an offer never does. A peer
    /// that offers it is answered; this side does not ask for it.
    /// </summary>
    public bool AnswerOnly { get; init; }

    /// <summary>
    /// Gets the extensions every connection offers unless <see cref="WebRtcPeerConnectionOptions.HeaderExtensions"/> says
    /// otherwise, both ways: the audio level of RFC 6464 (<see cref="RtpHeaderExtension.AudioLevelUri"/>, audio), the media identifier of
    /// RFC 9143 section 15 (<see cref="RtpHeaderExtension.MidUri"/>) and the transport-wide sequence number of
    /// draft-holmer-rmcat-transport-wide-cc-extensions-01 (<see cref="RtpHeaderExtension.TransportSequenceNumberUri"/>), which transport-wide
    /// congestion control feedback is built from, both for audio and video, and for video the playout delay
    /// (<see cref="RtpHeaderExtension.PlayoutDelayUri"/>), the video orientation (<see cref="RtpHeaderExtension.VideoOrientationUri"/>,
    /// which RFC 7742 section 4 requires) and the dependency descriptor (<see cref="RtpHeaderExtension.DependencyDescriptorUri"/>). It also answers, without ever offering it, <c>transport-wide-cc-02</c>
    /// (<see cref="RtpHeaderExtension.TransportSequenceNumberV2Uri"/>, when offered alone: draft-01 wins when a peer offers both).
    /// The absolute send time (<see cref="RtpHeaderExtension.AbsoluteSendTimeUri"/>) is answered for audio and video, and offered only by a
    /// video section that receives: the receive-side estimate behind REMB reads it.
    /// </summary>
    public static IReadOnlyList<RtpHeaderExtensionCapability> Standard { get; } =
    [
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.AudioLevelUri },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.MidUri, Kinds = BothKinds },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.TransportSequenceNumberUri, Kinds = BothKinds },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.PlayoutDelayUri, Kinds = [RtpMediaKind.Video] },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.VideoOrientationUri, Kinds = [RtpMediaKind.Video] },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.DependencyDescriptorUri, Kinds = [RtpMediaKind.Video] },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.TransportSequenceNumberV2Uri, Kinds = BothKinds, AnswerOnly = true },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.AbsoluteSendTimeUri, Kinds = BothKinds }
    ];

    internal bool OffersFor(RtpMediaKind kind)
    {
        foreach (RtpMediaKind candidate in Kinds)
        {
            if (candidate == kind)
            {
                return true;
            }
        }

        return false;
    }

    internal void Validate(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Uri, name + ".Uri");
        ArgumentNullException.ThrowIfNull(Kinds, name + ".Kinds");
        if (!Enum.IsDefined(Direction))
        {
            throw new ArgumentOutOfRangeException(name + ".Direction", Direction, "The direction is not defined.");
        }

        foreach (RtpMediaKind kind in Kinds)
        {
            if (!Enum.IsDefined(kind))
            {
                throw new ArgumentOutOfRangeException(name + ".Kinds", kind, "The media kind is not defined.");
            }
        }
    }
}

/// <summary>
/// The payload types of one connection. Every codec of the capabilities has one number at a time, so a transceiver that offers a subset
/// or another order (<see cref="WebRtcTransceiver.SetCodecPreferences"/>) uses the same numbers as every other: a number may be used in
/// more than one bundled section only with an identical codec configuration (RFC 9143 section 9.1.1). A codec takes the number it asks
/// for, else its static assignment (RFC 3551 section 6), else a free dynamic one from 96, then from 35 (RFC 5761 section 4); a video codec
/// with NACK takes the next one for its RTX format (RFC 4588).
/// <para>
/// A number never changes its meaning in a session (RFC 3264 section 8.3.2): the numbers the applied descriptions agreed or the peer
/// used stay what they were (<see cref="Learn"/>), and a codec whose number the peer used for something else moves to a free one.
/// </para>
/// Members that read or change the numbers are called under the connection's state lock.
/// </summary>
internal sealed class WebRtcCodecTable
{
    private const byte FirstDynamic = 96;
    private const byte LastDynamic = 127;
    private const byte FirstLowerDynamic = 35;
    private const byte LastLowerDynamic = 63;
    private const int Foreign = -1;

    private readonly RtpCodecCapability[] codecs;
    private readonly WebRtcFeedbackMechanism mechanism;
    private readonly SdpFormatRules rules;

    // A slot is a codec's own number (2i) or its RTX format's (2i + 1). The preferred numbers are fixed when the table is built.
    private readonly byte?[] preferred;

    // The numbers the session settled, the meaning of every number it has used (a slot, or Foreign), and the slots only this side's own
    // offer has named, which a peer's use of the number overrides.
    private readonly byte?[] pinned;
    private readonly Dictionary<byte, int> meanings = [];
    private readonly HashSet<int> tentative = [];

    public WebRtcCodecTable(IReadOnlyList<RtpCodecCapability> universe, WebRtcFeedbackMechanism mechanism, SdpFormatRules rules)
    {
        codecs = [.. universe];
        this.mechanism = mechanism;
        this.rules = rules;
        preferred = new byte?[codecs.Length * 2];
        pinned = new byte?[codecs.Length * 2];
        var used = new HashSet<byte>();
        for (int i = 0; i < codecs.Length; i++)
        {
            if ((codecs[i].PayloadType ?? StaticPayloadType(codecs[i])) is { } wanted && used.Add(wanted))
            {
                preferred[Slot(i)] = wanted;
            }
        }

        for (int i = 0; i < codecs.Length; i++)
        {
            if (preferred[Slot(i)] is null && codecs[i].Kind == RtpMediaKind.Audio)
            {
                preferred[Slot(i)] = TakeFirstFree(used) ?? throw TooMany();
            }
        }

        for (int i = 0; i < codecs.Length; i++)
        {
            if (codecs[i].Kind != RtpMediaKind.Video)
            {
                continue;
            }

            byte number = preferred[Slot(i)] ?? TakePair(used) ?? TakeFirstFree(used) ?? throw TooMany();
            preferred[Slot(i)] = number;
            used.Add(number);
            if (HasRtx(i))
            {
                byte next = (byte)(number + 1);
                preferred[RtxSlot(i)] = IsDynamic(next) && used.Add(next) ? next : TakeFirstFree(used);
            }
        }

        // The payload types an answer's local RTX format of an audio codec has: free numbers, from the top of the dynamic range down. They are
        // never offered, and the answer uses the offer's own numbers.
        for (int i = 0; i < codecs.Length; i++)
        {
            if (codecs[i].Kind == RtpMediaKind.Audio && !codecs[i].IsAuxiliary)
            {
                preferred[RtxSlot(i)] = TakeLastFree(used);
            }
        }
    }

    /// <summary>
    /// The formats a description offers for a selection of the table's codecs, in the selection's order, with the connection's payload types;
    /// each video codec with NACK is followed by its RTX format. A codec the peer left no number for is left out.
    /// </summary>
    public SdpMediaFormat[] OfferFormats(IReadOnlyList<RtpCodecCapability> selection)
    {
        byte?[] numbers = Numbers();
        var formats = new List<SdpMediaFormat>(selection.Count * 2);
        foreach (RtpCodecCapability codec in selection)
        {
            int i = IndexOf(codec);
            if (numbers[Slot(i)] is not { } number)
            {
                continue;
            }

            SdpMediaFormat format = ToFormat(codecs[i], number, mechanism);
            formats.Add(format);
            if (codecs[i].Kind == RtpMediaKind.Video && HasRtx(i) && numbers[RtxSlot(i)] is { } rtx)
            {
                formats.Add(Rtx(format, rtx));
            }
        }

        return [.. formats];
    }

    /// <summary>
    /// Formats a selection of the table's codecs as an answer may accept them: the formats an offer lists, the other congestion feedback
    /// mechanism on a codec that has one (a peer that offers only that one is answered with it), and for each primary codec an <c>rtx</c>
    /// format (RFC 4588) that answers an offered RTX for it.
    /// </summary>
    public SdpMediaFormat[] AnswerFormats(IReadOnlyList<RtpCodecCapability> selection)
    {
        byte?[] numbers = Numbers();
        var answer = new List<SdpMediaFormat>(selection.Count * 2);
        foreach (RtpCodecCapability codec in selection)
        {
            int i = IndexOf(codec);
            if (numbers[Slot(i)] is not { } number)
            {
                continue;
            }

            SdpMediaFormat format = ToFormat(codecs[i], number, mechanism);
            if (!codecs[i].IsAuxiliary)
            {
                format = format with { RtcpFeedback = WithOtherMechanism(format) };
            }

            answer.Add(format);
            if (!codecs[i].IsAuxiliary && (codecs[i].Kind == RtpMediaKind.Audio || HasRtx(i)) && numbers[RtxSlot(i)] is { } rtx)
            {
                answer.Add(Rtx(format, rtx));
            }
        }

        return [.. answer];
    }

    /// <summary>Formats every codec of a kind, for the rejected section of a stopped transceiver.</summary>
    public SdpMediaFormat[] All(RtpMediaKind kind) => OfferFormats([.. codecs.Where(codec => codec.Kind == kind)]);

    /// <summary>
    /// Whether a format of a description names a codec of <paramref name="selection"/> that this side only decodes, so it is never what is
    /// sent (design V-S5 section 3.2).
    /// </summary>
    public bool IsDecodeOnly(in SdpMediaFormat format, IReadOnlyList<RtpCodecCapability> selection)
    {
        bool matched = false;
        foreach (RtpCodecCapability codec in selection)
        {
            if (Denotes(format, codec))
            {
                if (codec.CanEncode)
                {
                    return false;
                }

                matched = true;
            }
        }

        return matched;
    }

    /// <summary>
    /// Records the numbers of one section of an applied exchange. Call it for the answer first (what was agreed), then for the other
    /// description; <paramref name="own"/> marks this side's own offer, whose numbers for codecs the peer did not take only hold until the peer
    /// uses them otherwise.
    /// </summary>
    public void Learn(in SdpMediaSection section, bool own)
    {
        RtpMediaKind kind = section.Kind == SdpMediaKind.Video ? RtpMediaKind.Video : RtpMediaKind.Audio;
        byte?[] numbers = Numbers();
        var primaries = new Dictionary<byte, int>();
        foreach (byte payloadType in section.PayloadTypes.Span)
        {
            if (TryRead(section, payloadType, out SdpMediaFormat format) && !IsRtx(format))
            {
                int codec = FindCodec(format, kind, numbers);
                if (codec >= 0)
                {
                    primaries[payloadType] = codec;
                }

                Claim(codec >= 0 ? Slot(codec) : Foreign, payloadType, own);
            }
        }

        foreach (byte payloadType in section.PayloadTypes.Span)
        {
            if (TryRead(section, payloadType, out SdpMediaFormat format) && IsRtx(format))
            {
                int slot = SdpFormatText.TryGetApt(format.Fmtp, out byte apt) && primaries.TryGetValue(apt, out int codec) ? RtxSlot(codec) : Foreign;
                Claim(slot, payloadType, own);
            }
        }
    }

    private void Claim(int slot, byte payloadType, bool own)
    {
        if (meanings.TryGetValue(payloadType, out int current))
        {
            if (current == slot)
            {
                if (!own)
                {
                    tentative.Remove(slot);
                }

                return;
            }

            // Only this side's own offer named it so far: the peer's use of the number wins.
            if (own || !tentative.Remove(current))
            {
                return;
            }

            pinned[current] = null;
            meanings.Remove(payloadType);
        }

        if (slot != Foreign && pinned[slot] is { } held)
        {
            if (own || !tentative.Remove(slot))
            {
                meanings[payloadType] = Foreign;
                return;
            }

            meanings.Remove(held);
            pinned[slot] = null;
        }

        meanings[payloadType] = slot;
        if (slot != Foreign)
        {
            pinned[slot] = payloadType;
            if (own)
            {
                tentative.Add(slot);
            }
        }
    }

    // Each slot's number now: what the session settled, else the preferred one while the session has not used it, else a free one.
    private byte?[] Numbers()
    {
        var numbers = (byte?[])pinned.Clone();
        var used = new HashSet<byte>(meanings.Keys);
        for (int slot = 0; slot < numbers.Length; slot++)
        {
            if (numbers[slot] is null && preferred[slot] is { } wanted && used.Add(wanted))
            {
                numbers[slot] = wanted;
            }
        }

        for (int slot = 0; slot < numbers.Length; slot++)
        {
            if (numbers[slot] is null && preferred[slot] is not null)
            {
                numbers[slot] = TakeFirstFree(used);
            }
        }

        return numbers;
    }

    private bool TryRead(in SdpMediaSection section, byte payloadType, out SdpMediaFormat format)
    {
        format = default;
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

        format = new SdpMediaFormat { RtpMap = map, Fmtp = fmtp };
        return true;
    }

    // The codec a format of a description denotes. Several can (two levels of one H.264 profile): the one that has the number now, else the
    // first the session has not numbered yet, else the first.
    private int FindCodec(in SdpMediaFormat format, RtpMediaKind kind, byte?[] numbers)
    {
        for (int i = 0; i < codecs.Length; i++)
        {
            if (codecs[i].Kind == kind && numbers[Slot(i)] == format.PayloadType && Denotes(format, codecs[i]))
            {
                return i;
            }
        }

        int first = -1;
        for (int i = 0; i < codecs.Length; i++)
        {
            if (codecs[i].Kind != kind || !Denotes(format, codecs[i]))
            {
                continue;
            }

            if (pinned[Slot(i)] is not { } number || number == format.PayloadType || tentative.Contains(Slot(i)))
            {
                return i;
            }

            first = first < 0 ? i : first;
        }

        return first;
    }

    private bool Denotes(in SdpMediaFormat format, RtpCodecCapability codec) =>
        format.RtpMap.EncodingName.Equals(codec.EncodingName, StringComparison.OrdinalIgnoreCase) &&
        rules.Find(codec.EncodingName).TryMatch(format, ToFormat(codec, format.PayloadType, mechanism));

    private bool HasRtx(int codec) => !codecs[codec].IsAuxiliary && codecs[codec].RtcpFeedback.Contains(RtpRtcpFeedback.Nack);

    private static bool IsRtx(in SdpMediaFormat format) => format.RtpMap.EncodingName.Equals("rtx", StringComparison.OrdinalIgnoreCase);

    private static SdpMediaFormat Rtx(in SdpMediaFormat primary, byte payloadType) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = payloadType, EncodingName = "rtx", ClockRate = primary.RtpMap.ClockRate, ChannelCount = primary.RtpMap.ChannelCount },
        Fmtp = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"apt={primary.PayloadType}")
    };

    private static int Slot(int codec) => codec * 2;

    private static int RtxSlot(int codec) => (codec * 2) + 1;

    private static bool IsDynamic(byte number) => number is (>= FirstDynamic and <= LastDynamic) or (>= FirstLowerDynamic and <= LastLowerDynamic);

    private static IEnumerable<byte> Dynamic()
    {
        for (byte number = FirstDynamic; number <= LastDynamic; number++)
        {
            yield return number;
        }

        for (byte number = FirstLowerDynamic; number <= LastLowerDynamic; number++)
        {
            yield return number;
        }
    }

    private static byte? TakeFirstFree(HashSet<byte> used)
    {
        foreach (byte number in Dynamic())
        {
            if (used.Add(number))
            {
                return number;
            }
        }

        return null;
    }

    private static byte? TakeLastFree(HashSet<byte> used)
    {
        foreach (byte number in Dynamic().Reverse())
        {
            if (used.Add(number))
            {
                return number;
            }
        }

        return null;
    }

    // The first free number whose successor is free too; it takes the first only, the caller takes the second for RTX.
    private static byte? TakePair(HashSet<byte> used)
    {
        foreach (byte number in Dynamic())
        {
            if (!used.Contains(number) && IsDynamic((byte)(number + 1)) && !used.Contains((byte)(number + 1)))
            {
                used.Add(number);
                return number;
            }
        }

        return null;
    }

    private static ArgumentException TooMany() => new("The codecs need more payload types than the dynamic ranges hold.", "options.Codecs");

    /// <summary>Finds the capability of the table that describes <paramref name="codec"/>, or null.</summary>
    public RtpCodecCapability? Find(RtpCodecCapability codec)
    {
        foreach (RtpCodecCapability candidate in codecs)
        {
            if (candidate.SameCodec(codec))
            {
                return candidate;
            }
        }

        return null;
    }

    private static SdpRtcpFeedback[] WithOtherMechanism(in SdpMediaFormat format)
    {
        bool transportCc = false;
        bool ccfb = false;
        foreach (SdpRtcpFeedback item in format.RtcpFeedback.Span)
        {
            transportCc |= item.Type.Equals(SdpCongestionControl.TransportCcFeedbackType, StringComparison.OrdinalIgnoreCase);
            ccfb |= item.Type.Equals(SdpCongestionControl.AckFeedbackType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Parameters, SdpCongestionControl.CongestionControlFeedbackParameter, StringComparison.OrdinalIgnoreCase);
        }

        var feedback = new List<SdpRtcpFeedback>(format.RtcpFeedback.Span.Length + 1);
        feedback.AddRange(format.RtcpFeedback.Span);
        if (transportCc && !ccfb)
        {
            feedback.Add(new SdpRtcpFeedback { PayloadType = format.PayloadType, Type = SdpCongestionControl.AckFeedbackType, Parameters = SdpCongestionControl.CongestionControlFeedbackParameter });
        }
        else if (ccfb && !transportCc)
        {
            feedback.Add(new SdpRtcpFeedback { PayloadType = format.PayloadType, Type = SdpCongestionControl.TransportCcFeedbackType });
        }

        return [.. feedback];
    }

    private int IndexOf(RtpCodecCapability codec)
    {
        for (int i = 0; i < codecs.Length; i++)
        {
            if (codecs[i].SameCodec(codec))
            {
                return i;
            }
        }

        throw new ArgumentException($"The codec {codec.MimeType} is not one of the connection's capabilities.", nameof(codec));
    }

    private static byte? StaticPayloadType(RtpCodecCapability codec)
    {
        string name = codec.EncodingName;
        int channels = codec.EffectiveChannels;
        if (codec.ClockRate != 8000 || channels != 1)
        {
            return null;
        }

        if (name.Equals("PCMU", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (name.Equals("PCMA", StringComparison.OrdinalIgnoreCase))
        {
            return 8;
        }

        if (name.Equals("G722", StringComparison.OrdinalIgnoreCase))
        {
            return 9;
        }

        return name.Equals("CN", StringComparison.OrdinalIgnoreCase) ? (byte)13 : null;
    }

    private static SdpMediaFormat ToFormat(RtpCodecCapability codec, byte payloadType, WebRtcFeedbackMechanism mechanism)
    {
        var feedback = new List<SdpRtcpFeedback>(codec.RtcpFeedback.Count + 1);
        foreach (RtpRtcpFeedback item in codec.RtcpFeedback)
        {
            // RFC 8888 replaces transport-wide feedback (WebRtcFeedbackMechanism): the connection offers one mechanism.
            if (mechanism == WebRtcFeedbackMechanism.CongestionControlFeedback && item == RtpRtcpFeedback.TransportCc)
            {
                continue;
            }

            feedback.Add(new SdpRtcpFeedback { PayloadType = payloadType, Type = item.Type, Parameters = item.Parameter });
        }

        if (mechanism == WebRtcFeedbackMechanism.CongestionControlFeedback && !codec.IsAuxiliary)
        {
            // RFC 8888 section 6: ack ccfb on each codec, in place of the wildcard, which the table writes per payload type.
            feedback.Add(new SdpRtcpFeedback { PayloadType = payloadType, Type = SdpCongestionControl.AckFeedbackType, Parameters = SdpCongestionControl.CongestionControlFeedbackParameter });
        }

        return new SdpMediaFormat
        {
            RtpMap = new SdpRtpMap
            {
                PayloadType = payloadType,
                EncodingName = codec.EncodingName,
                ClockRate = codec.ClockRate,
                ChannelCount = codec.Channels > 1 ? codec.Channels : null
            },
            Fmtp = string.IsNullOrEmpty(codec.SdpFmtpLine) ? null : codec.SdpFmtpLine,
            RtcpFeedback = feedback.ToArray()
        };
    }
}
