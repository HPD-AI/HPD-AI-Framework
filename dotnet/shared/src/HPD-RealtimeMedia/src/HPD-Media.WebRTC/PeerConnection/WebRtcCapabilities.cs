#nullable enable

using HPD.Media.RtpTransport;
using HPD.Media.Sdp;

namespace HPD.Media.WebRTC;

/// <summary>
/// A codec a peer connection can offer or accept (W3C WebRTC <c>RTCRtpCodecCapability</c>): what it is, not how a session
/// numbers it.
/// </summary>
public sealed record RtpCodecCapability
{
    /// <summary>Gets the media kind. Only <see cref="RtpMediaKind.Audio"/> is supported in this release.</summary>
    public required RtpMediaKind Kind { get; init; }

    /// <summary>Gets the MIME type, such as <c>audio/opus</c>, <c>audio/PCMU</c> or <c>audio/telephone-event</c>.</summary>
    public required string MimeType { get; init; }

    /// <summary>Gets the RTP clock rate.</summary>
    public required int ClockRate { get; init; }

    /// <summary>Gets the channel count, or 0 when the rtpmap line carries none (mono).</summary>
    public int Channels { get; init; }

    /// <summary>Gets the codec parameters of the <c>a=fmtp</c> line (the text after the payload type), or null for none.</summary>
    public string? SdpFmtpLine { get; init; }

    /// <summary>
    /// Gets the RTCP feedback the codec offers and accepts (<c>a=rtcp-fb</c>). Generic NACK is the entry
    /// <see cref="RtpRtcpFeedback.Nack"/>: with it the peer can ask for lost packets of the sent stream, which are resent from
    /// the retransmission store.
    /// </summary>
    public IReadOnlyList<RtpRtcpFeedback> RtcpFeedback { get; init; } = [];

    /// <summary>
    /// Gets the payload type to offer the codec with, or null to let the connection pick: the codec's static assignment
    /// (RFC 3551 section 6) when it has one, else the lowest free dynamic number from 96. A browser's numbers (Opus on 111) keep the
    /// description close to what browsers write.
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

    /// <summary>Whether two capabilities describe the same codec: the MIME type without case, the clock rate, the channels, and the parameters.</summary>
    internal bool SameCodec(RtpCodecCapability other) =>
        Kind == other.Kind &&
        string.Equals(MimeType, other.MimeType, StringComparison.OrdinalIgnoreCase) &&
        ClockRate == other.ClockRate &&
        EffectiveChannels == other.EffectiveChannels &&
        string.Equals(SdpFmtpLine ?? string.Empty, other.SdpFmtpLine ?? string.Empty, StringComparison.Ordinal);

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

        if (Kind == RtpMediaKind.Video)
        {
            throw new ArgumentException(WebRtcPeerConnectionOptions.VideoNotSupported, name + ".Kind");
        }
    }
}

/// <summary>The codecs a connection offers and accepts, per media kind and in preference order.</summary>
public sealed record RtpCodecCapabilities
{
    /// <summary>Gets the audio codecs, in preference order.</summary>
    public required IReadOnlyList<RtpCodecCapability> Audio { get; init; }

    /// <summary>Gets the video codecs. They must be empty: video is not supported in this release.</summary>
    public IReadOnlyList<RtpCodecCapability> Video { get; init; } = [];

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Audio, "options.Codecs.Audio");
        ArgumentNullException.ThrowIfNull(Video, "options.Codecs.Video");
        if (Video.Count != 0)
        {
            throw new ArgumentException(WebRtcPeerConnectionOptions.VideoNotSupported, "options.Codecs.Video");
        }

        if (Audio.Count == 0)
        {
            throw new ArgumentException("At least one audio codec is required.", "options.Codecs.Audio");
        }

        bool primary = false;
        for (int i = 0; i < Audio.Count; i++)
        {
            RtpCodecCapability codec = Audio[i] ?? throw new ArgumentNullException("options.Codecs.Audio");
            codec.Validate($"options.Codecs.Audio[{i}]");
            if (codec.Kind != RtpMediaKind.Audio)
            {
                throw new ArgumentException("An audio list holds audio codecs.", $"options.Codecs.Audio[{i}]");
            }

            primary |= !codec.IsAuxiliary;
            for (int j = 0; j < i; j++)
            {
                if (Audio[j].SameCodec(codec))
                {
                    throw new ArgumentException($"The codec {codec.MimeType} is listed twice.", $"options.Codecs.Audio[{i}]");
                }
            }
        }

        if (!primary)
        {
            throw new ArgumentException("At least one audio codec that is not telephone-event, comfort noise, RED, FEC or RTX is required.", "options.Codecs.Audio");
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
    /// otherwise, for audio, both ways: the audio level of RFC 6464 (<see cref="RtpHeaderExtension.AudioLevelUri"/>), the media identifier of
    /// RFC 9143 section 15 (<see cref="RtpHeaderExtension.MidUri"/>) and the transport-wide sequence number of
    /// draft-holmer-rmcat-transport-wide-cc-extensions-01 (<see cref="RtpHeaderExtension.TransportSequenceNumberUri"/>), which transport-wide
    /// congestion control feedback is built from. It also answers, without ever offering them, <c>transport-wide-cc-02</c>
    /// (<see cref="RtpHeaderExtension.TransportSequenceNumberV2Uri"/>, when offered alone: draft-01 wins when a peer offers both) and the absolute
    /// send time (<see cref="RtpHeaderExtension.AbsoluteSendTimeUri"/>).
    /// </summary>
    public static IReadOnlyList<RtpHeaderExtensionCapability> Standard { get; } =
    [
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.AudioLevelUri },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.MidUri },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.TransportSequenceNumberUri },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.TransportSequenceNumberV2Uri, AnswerOnly = true },
        new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.AbsoluteSendTimeUri, AnswerOnly = true }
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

            if (kind == RtpMediaKind.Video)
            {
                throw new ArgumentException(WebRtcPeerConnectionOptions.VideoNotSupported, name + ".Kinds");
            }
        }
    }
}

/// <summary>
/// Gives every codec of the connection's capabilities one payload type for the life of the connection, so a transceiver that offers
/// a subset or another order (<see cref="WebRtcTransceiver.SetCodecPreferences"/>) uses the same numbers as every other: a number
/// may be used in more than one bundled section only with an identical codec configuration (RFC 9143 section 9.1.1). A codec takes
/// the number it asks for, else its static assignment (RFC 3551 section 6), else the lowest free dynamic one from 96.
/// </summary>
internal sealed class WebRtcCodecTable
{
    private const byte FirstDynamic = 96;
    private const byte LastDynamic = 127;

    private readonly RtpCodecCapability[] codecs;
    private readonly SdpMediaFormat[] formats;
    private readonly byte[] rtxPayloadTypes;

    public WebRtcCodecTable(IReadOnlyList<RtpCodecCapability> universe, WebRtcFeedbackMechanism mechanism)
    {
        codecs = [.. universe];
        var used = new HashSet<byte>();
        var assigned = new byte?[codecs.Length];
        for (int i = 0; i < codecs.Length; i++)
        {
            if ((codecs[i].PayloadType ?? StaticPayloadType(codecs[i])) is { } wanted && used.Add(wanted))
            {
                assigned[i] = wanted;
            }
        }

        byte next = FirstDynamic;
        formats = new SdpMediaFormat[codecs.Length];
        for (int i = 0; i < codecs.Length; i++)
        {
            byte payloadType;
            if (assigned[i] is { } known)
            {
                payloadType = known;
            }
            else
            {
                while (next <= LastDynamic && used.Contains(next))
                {
                    next++;
                }

                if (next > LastDynamic)
                {
                    throw new ArgumentException("The codecs need more payload types than the dynamic range holds.", "options.Codecs.Audio");
                }

                payloadType = next;
                used.Add(next);
            }

            formats[i] = ToFormat(codecs[i], payloadType, mechanism);
        }

        // The payload types an answer gives an offered RTX format of each codec: free numbers, from the top of the dynamic range down. They are never
        // offered, and the answer uses the offer's own numbers.
        var rtx = new List<byte>();
        for (byte candidate = LastDynamic; candidate >= FirstDynamic && rtx.Count < codecs.Length; candidate--)
        {
            if (!used.Contains(candidate))
            {
                rtx.Add(candidate);
            }
        }

        rtxPayloadTypes = [.. rtx];
    }

    /// <summary>Gets the capabilities the table was made from, in order.</summary>
    public IReadOnlyList<RtpCodecCapability> Codecs => codecs;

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

    /// <summary>Formats a selection of the table's codecs in the selection's order, with the connection's payload types.</summary>
    public SdpMediaFormat[] Formats(IReadOnlyList<RtpCodecCapability> selection)
    {
        var selected = new SdpMediaFormat[selection.Count];
        for (int i = 0; i < selected.Length; i++)
        {
            selected[i] = formats[IndexOf(selection[i])];
        }

        return selected;
    }

    /// <summary>
    /// Formats a selection of the table's codecs as an answer may accept them: the formats an offer lists (<see cref="Formats"/>), the other
    /// congestion feedback mechanism on a codec that has one (a peer that offers only that one is answered with it), and for each primary codec
    /// an <c>rtx</c> format (RFC 4588) that answers an offered RTX for it. Nothing here is offered.
    /// </summary>
    public SdpMediaFormat[] AnswerFormats(IReadOnlyList<RtpCodecCapability> selection)
    {
        SdpMediaFormat[] offered = Formats(selection);
        var answer = new List<SdpMediaFormat>(offered.Length * 2);
        int rtxNext = 0;
        for (int i = 0; i < offered.Length; i++)
        {
            RtpCodecCapability codec = selection[i];
            SdpMediaFormat format = offered[i];
            if (!codec.IsAuxiliary)
            {
                format = format with { RtcpFeedback = WithOtherMechanism(format) };
            }

            answer.Add(format);
            if (!codec.IsAuxiliary && rtxNext < rtxPayloadTypes.Length)
            {
                byte rtx = rtxPayloadTypes[rtxNext++];
                answer.Add(new SdpMediaFormat
                {
                    RtpMap = new SdpRtpMap { PayloadType = rtx, EncodingName = "rtx", ClockRate = format.RtpMap.ClockRate, ChannelCount = format.RtpMap.ChannelCount },
                    Fmtp = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"apt={format.PayloadType}")
                });
            }
        }

        return [.. answer];
    }

    /// <summary>Formats every codec of the table.</summary>
    public SdpMediaFormat[] All() => [.. formats];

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
