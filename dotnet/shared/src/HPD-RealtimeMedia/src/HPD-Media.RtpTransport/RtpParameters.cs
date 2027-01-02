#nullable enable

namespace HPD.Media.RtpTransport;

/// <summary>An RTCP feedback mechanism a codec negotiated (<c>a=rtcp-fb</c>, RFC 4585 section 4.2): a type and an optional parameter.</summary>
/// <param name="Type">The feedback type, such as <c>nack</c>, <c>ccm</c>, or <c>transport-cc</c>.</param>
/// <param name="Parameter">The type's parameter, such as <c>pli</c> for <c>nack</c>, or null.</param>
public readonly record struct RtpRtcpFeedback(string Type, string? Parameter = null)
{
    /// <summary>Gets the generic NACK feedback (<c>nack</c> with no parameter, RFC 4585 section 6.2.1).</summary>
    public static RtpRtcpFeedback Nack { get; } = new("nack");

    /// <summary>Gets the picture loss indication feedback (<c>nack pli</c>, RFC 4585 section 6.3.1).</summary>
    public static RtpRtcpFeedback PictureLossIndication { get; } = new("nack", "pli");

    /// <summary>Gets the full intra request feedback (<c>ccm fir</c>, RFC 5104 section 4.3.1).</summary>
    public static RtpRtcpFeedback FullIntraRequest { get; } = new("ccm", "fir");

    /// <summary>Gets the transport-wide congestion control feedback (<c>transport-cc</c>, draft-holmer-rmcat-transport-wide-cc-extensions-01).</summary>
    public static RtpRtcpFeedback TransportCc { get; } = new("transport-cc");

    /// <summary>Gets the receiver estimated maximum bitrate feedback (<c>goog-remb</c>, draft-alvestrand-rmcat-remb-03).</summary>
    public static RtpRtcpFeedback ReceiverEstimatedMaximumBitrate { get; } = new("goog-remb");

    /// <summary>Gets the RTP congestion control feedback (<c>ack ccfb</c>, RFC 8888 section 6).</summary>
    public static RtpRtcpFeedback CongestionControlFeedback { get; } = new("ack", "ccfb");
}

/// <summary>
/// What a codec is, without a number for it (W3C WebRTC <c>RTCRtpCodec</c>): a codec can be chosen before any session has given it a
/// payload type.
/// </summary>
public record RtpCodec
{
    /// <summary>Gets the MIME type, such as <c>audio/opus</c>, <c>audio/PCMU</c>, or <c>audio/telephone-event</c>.</summary>
    public required string MimeType { get; init; }

    /// <summary>Gets the RTP clock rate in hertz.</summary>
    public required int ClockRate { get; init; }

    /// <summary>Gets the number of channels, or 0 when the codec does not say.</summary>
    public int Channels { get; init; }

    /// <summary>Gets the <c>a=fmtp</c> parameters (the text after the payload type), or null.</summary>
    public string? SdpFmtpLine { get; init; }

    /// <summary>
    /// Whether two describe the same codec, as W3C WebRTC matches them (<c>setParameters</c>, <c>setCodecPreferences</c>): the MIME type
    /// without case, the clock rate, the channels (none written is one) and the fmtp text. Payload types are not compared.
    /// </summary>
    /// <param name="other">The other codec.</param>
    public bool Matches(RtpCodec other) =>
        other is not null &&
        string.Equals(MimeType, other.MimeType, StringComparison.OrdinalIgnoreCase) &&
        ClockRate == other.ClockRate &&
        Math.Max(Channels, 1) == Math.Max(other.Channels, 1) &&
        string.Equals(SdpFmtpLine ?? string.Empty, other.SdpFmtpLine ?? string.Empty, StringComparison.Ordinal);
}

/// <summary>The parameters of one negotiated codec, after W3C WebRTC <c>RTCRtpCodecParameters</c>: the codec and its payload type.</summary>
public sealed record RtpCodecParameters : RtpCodec
{
    /// <summary>Gets the RTP payload type (0-127).</summary>
    public required byte PayloadType { get; init; }

    /// <summary>
    /// Gets the negotiated RTCP feedback mechanisms. The transport derives every feedback loop from them in one place
    /// (<c>RtpTransport.Apply</c>): generic NACK on a sending codec turns on the retransmission store.
    /// </summary>
    public IReadOnlyList<RtpRtcpFeedback> RtcpFeedback { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether packets of this codec are jitter samples: comfort noise and RFC 4733 telephone
    /// events are not, because events repeat one timestamp for the whole event and comfort noise is sparse.
    /// </summary>
    internal bool CountsForJitter =>
        !MimeType.EndsWith("/telephone-event", StringComparison.OrdinalIgnoreCase) &&
        !MimeType.EndsWith("/CN", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets a value indicating whether this is the RTX format of RFC 4588 (<c>rtx</c>): its packets carry another format's packets again and are never media.</summary>
    public bool IsRtx => MimeType.EndsWith("/rtx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the <c>apt</c> (associated payload type) and <c>rtx-time</c> parameters of an RTX format from its fmtp line (RFC 4588 section 8.1:
    /// <c>apt=&lt;payload type&gt;;rtx-time=&lt;milliseconds&gt;</c>).
    /// </summary>
    /// <param name="apt">The associated payload type.</param>
    /// <param name="rtxTime">The <c>rtx-time</c>, or null when the line has none.</param>
    /// <returns>False when the format is not RTX or has no valid <c>apt</c>.</returns>
    public bool TryGetRtxParameters(out byte apt, out TimeSpan? rtxTime)
    {
        apt = 0;
        rtxTime = null;
        if (!IsRtx || SdpFmtpLine is null)
        {
            return false;
        }

        bool haveApt = false;
        foreach (Range part in SdpFmtpLine.AsSpan().Split(';'))
        {
            ReadOnlySpan<char> text = SdpFmtpLine.AsSpan()[part].Trim();
            int equals = text.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            ReadOnlySpan<char> key = text[..equals].Trim();
            ReadOnlySpan<char> value = text[(equals + 1)..].Trim();
            if (key.Equals("apt", StringComparison.OrdinalIgnoreCase))
            {
                haveApt = byte.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out apt) && apt <= 127;
            }
            else if (key.Equals("rtx-time", StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long milliseconds) &&
                     milliseconds <= int.MaxValue)
            {
                rtxTime = TimeSpan.FromMilliseconds(milliseconds);
            }
        }

        return haveApt;
    }

    internal void Validate(string name)
    {
        if (PayloadType > 127)
        {
            throw new ArgumentOutOfRangeException(name, PayloadType, "The payload type must be 0 to 127.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(MimeType, name + ".MimeType");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ClockRate, 0, name + ".ClockRate");
        ArgumentOutOfRangeException.ThrowIfNegative(Channels, name + ".Channels");
        ArgumentNullException.ThrowIfNull(RtcpFeedback, name + ".RtcpFeedback");
        if (IsRtx && !TryGetRtxParameters(out _, out _))
        {
            throw new ArgumentException("An RTX format needs an apt parameter that names a payload type, 0 to 127 (RFC 4588 section 8.1).", name + ".SdpFmtpLine");
        }
    }
}

/// <summary>
/// The parameters of one encoding of a sender. The members match W3C WebRTC section 5.2.5 (<c>RTCRtpEncodingParameters</c>)
/// and the scalability extension (W3C WebRTC-SVC section 4) by name and meaning.
/// </summary>
/// <remarks>
/// A video sender takes one to three encodings (simulcast), an audio sender one. <see cref="ScaleResolutionDownBy"/> and <see cref="MaxFramerate"/>
/// are video members that an audio sender drops (W3C WebRTC <c>addTransceiver</c> step "If kind is audio, remove the
/// scaleResolutionDownBy and maxFramerate members"). A <see cref="ScalabilityMode"/> that is not supported is refused with
/// <see cref="NotSupportedException"/>.
/// </remarks>
public sealed record RtpEncodingParameters
{
    /// <summary>Gets the RTP stream identifier (RFC 8851 section 10 grammar), or null. It names the encoding of a simulcast sender; a lone encoding has none.</summary>
    public string? Rid { get; init; }

    /// <summary>
    /// Gets a value indicating whether the encoding is sent. Setting it to false stops RTP on the encoding without a BYE and
    /// keeps RTCP going (W3C WebRTC section 5.2.5; RFC 9429 section 5.11). The default is true.
    /// </summary>
    public bool Active { get; init; } = true;

    /// <summary>Gets the maximum bitrate of the encoding in bits per second (TIAS, RFC 3890), or null.</summary>
    public int? MaxBitrate { get; init; }

    /// <summary>Gets the maximum frame rate, or null. Video only; an audio sender drops it.</summary>
    public double? MaxFramerate { get; init; }

    /// <summary>Gets the factor the video is scaled down by in each dimension, at least 1.0, or null. Video only; an audio sender drops it.</summary>
    public double? ScaleResolutionDownBy { get; init; }

    /// <summary>
    /// Gets the scalability mode (W3C WebRTC-SVC section 5), or null for the sender's choice. Video only: <c>L1T1</c>, <c>L1T2</c> and <c>L1T3</c>,
    /// one size in one, two or three temporal layers. An encoder that has fewer gives those it has, and the statistics say which.
    /// </summary>
    public string? ScalabilityMode { get; init; }

    /// <summary>Gets the codec the encoding is sent with, or null for the sender's negotiated codec.</summary>
    public RtpCodec? Codec { get; init; }

    /// <summary>
    /// Gets the SSRC of the encoding's media stream. Read-only: the sender assigns it (<see cref="RtpSenderInit.Ssrc"/> names the first
    /// encoding's) and <see cref="RtpSender.ReplaceSsrc"/> changes it. It cannot be given to <see cref="RtpTransport.AddSender"/> or changed by
    /// <see cref="RtpSender.SetParameters"/>.
    /// </summary>
    public uint? Ssrc { get; init; }

    /// <summary>
    /// Gets the SSRC of the encoding's RTX stream (RFC 4588 section 4, SSRC multiplexing), or null when the encoding has none. Read-only: the
    /// sender assigns it when RTX is negotiated for it (<see cref="RtpSenderParameters.Rtx"/>), and it appears here, in
    /// <see cref="RtpSender.GetParameters"/>, for <c>a=ssrc-group:FID</c> (RFC 5576 section 4.2). It cannot be given to
    /// <see cref="RtpTransport.AddSender"/> or changed by <see cref="RtpSender.SetParameters"/>.
    /// </summary>
    public uint? RtxSsrc { get; init; }

    /// <summary>
    /// Gets the encoding's share priority (W3C <c>priority</c>, <c>RTCPriorityType</c>): the bitrate allocator shares what is left after every
    /// sender's minimum by the weights 0.5, 1, 2 and 4. <see cref="RtpPriority.Low"/> by default.
    /// </summary>
    public RtpPriority Priority { get; init; } = RtpPriority.Low;
}

/// <summary>The RTCP parameters of a sender (W3C WebRTC <c>RTCRtcpParameters</c>).</summary>
/// <param name="CanonicalName">The CNAME the transport sends (one per transport, RFC 8834 section 4.9).</param>
/// <param name="ReducedSize">Whether reduced-size RTCP was negotiated.</param>
public readonly record struct RtpRtcpParameters(string CanonicalName, bool ReducedSize);

/// <summary>The direction of a negotiated header extension, from this side's point of view.</summary>
public enum RtpHeaderExtensionDirection
{
    /// <summary>The side sends and receives the extension.</summary>
    SendReceive = 0,

    /// <summary>The side only sends the extension.</summary>
    SendOnly = 1,

    /// <summary>The side only receives the extension.</summary>
    ReceiveOnly = 2
}

/// <summary>
/// A header extension the transport writes and reads. The enumeration grows additively.
/// </summary>
public enum RtpHeaderExtensionKind
{
    /// <summary>The audio level of the packet's audio (RFC 6464, <see cref="RtpHeaderExtension.AudioLevelUri"/>).</summary>
    AudioLevel = 0,

    /// <summary>The media identifier of the packet's section (RFC 9143 section 15.2, <see cref="RtpHeaderExtension.MidUri"/>).</summary>
    Mid = 1,

    /// <summary>The transport-wide sequence number of draft-holmer-rmcat-transport-wide-cc-extensions-01 (<see cref="RtpHeaderExtension.TransportSequenceNumberUri"/>).</summary>
    TransportSequenceNumber = 2,

    /// <summary>The transport-wide sequence number of the <c>transport-wide-cc-02</c> experiment, with its optional feedback request (<see cref="RtpHeaderExtension.TransportSequenceNumberV2Uri"/>).</summary>
    TransportSequenceNumberV2 = 3,

    /// <summary>The absolute send time (<see cref="RtpHeaderExtension.AbsoluteSendTimeUri"/>).</summary>
    AbsoluteSendTime = 4,

    /// <summary>The RTP stream identifier (RFC 8852 section 3.3, <see cref="RtpHeaderExtension.RidUri"/>).</summary>
    Rid = 5,

    /// <summary>The repaired RTP stream identifier of a retransmission (RFC 8852 section 3.3, <see cref="RtpHeaderExtension.RepairedRidUri"/>).</summary>
    RepairedRid = 6,

    /// <summary>The rotation of a video picture (<see cref="RtpHeaderExtension.VideoOrientationUri"/>).</summary>
    VideoOrientation = 7,

    /// <summary>The playout delay a video sender asks for (<see cref="RtpHeaderExtension.PlayoutDelayUri"/>).</summary>
    PlayoutDelay = 8,

    /// <summary>
    /// Which frame a video packet is of, and which others the frame refers to (<see cref="RtpHeaderExtension.DependencyDescriptorUri"/>). The
    /// transport carries its bytes and does not read them.
    /// </summary>
    DependencyDescriptor = 9
}

/// <summary>A negotiated RTP header extension: an identifier and a URI in the transport's one identifier space (RFC 9143 section 12).</summary>
public sealed record RtpHeaderExtension
{
    /// <summary>The URI of the video orientation extension (3GPP TS 26.114 section 7.4.5).</summary>
    public const string VideoOrientationUri = "urn:3gpp:video-orientation";

    /// <summary>The URI of the dependency descriptor (RTP Payload Format For AV1, appendix A.9), which is for any video codec.</summary>
    public const string DependencyDescriptorUri = "https://aomediacodec.github.io/av1-rtp-spec/#dependency-descriptor-rtp-header-extension";

    /// <summary>The URI of the playout delay extension.</summary>
    public const string PlayoutDelayUri = "http://www.webrtc.org/experiments/rtp-hdrext/playout-delay";

    /// <summary>The URI of the audio level extension (RFC 6464).</summary>
    public const string AudioLevelUri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";

    /// <summary>The URI of the media identifier extension (RFC 9143 section 15.2).</summary>
    public const string MidUri = "urn:ietf:params:rtp-hdrext:sdes:mid";

    /// <summary>The URI of the transport-wide sequence number extension of draft-holmer-rmcat-transport-wide-cc-extensions-01.</summary>
    public const string TransportSequenceNumberUri = "http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01";

    /// <summary>The URI of the <c>transport-wide-cc-02</c> extension.</summary>
    public const string TransportSequenceNumberV2Uri = "http://www.webrtc.org/experiments/rtp-hdrext/transport-wide-cc-02";

    /// <summary>The URI of the absolute send time extension.</summary>
    public const string AbsoluteSendTimeUri = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time";

    /// <summary>The URI of the RTP stream identifier extension (RFC 8852 sections 3.3 and 4.3).</summary>
    public const string RidUri = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id";

    /// <summary>The URI of the repaired RTP stream identifier extension (RFC 8852 sections 3.3 and 4.4).</summary>
    public const string RepairedRidUri = "urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id";

    /// <summary>Gets the identifier, 1-255 (1-14 in the one-byte form, RFC 8285 sections 4.2 and 4.3).</summary>
    public required int Id { get; init; }

    /// <summary>Gets the extension's URI.</summary>
    public required string Uri { get; init; }

    /// <summary>Gets the direction. The default is <see cref="RtpHeaderExtensionDirection.SendReceive"/>.</summary>
    public RtpHeaderExtensionDirection Direction { get; init; }

    /// <summary>
    /// Gets the kind <see cref="Uri"/> names, or null for a URI the transport does not know. An unknown extension is held and
    /// listed with the negotiated ones, but never written or read (RFC 8834 section 4.1: unknown extensions are ignored).
    /// </summary>
    public RtpHeaderExtensionKind? Kind => RtpHeaderExtensionRegistry.TryGetKind(Uri, out RtpHeaderExtensionKind kind) ? kind : null;

    /// <summary>
    /// Gets the kind a URI names, or null for a URI the transport does not know. Negotiators use it to give each known extension
    /// its identifier without comparing URIs themselves.
    /// </summary>
    /// <param name="uri">The extension URI.</param>
    /// <returns>The kind, or null.</returns>
    public static RtpHeaderExtensionKind? KindOf(string uri) =>
        uri is not null && RtpHeaderExtensionRegistry.TryGetKind(uri, out RtpHeaderExtensionKind kind) ? kind : null;

    internal bool CanSend => Direction != RtpHeaderExtensionDirection.ReceiveOnly;

    internal bool CanReceive => Direction != RtpHeaderExtensionDirection.SendOnly;
}

/// <summary>What <see cref="RtpSender.GetParameters"/> returns and <see cref="RtpSender.SetParameters"/> takes (W3C WebRTC <c>RTCRtpSendParameters</c>).</summary>
public sealed record RtpSendParameters
{
    /// <summary>Gets the transaction identifier. <see cref="RtpSender.SetParameters"/> accepts only the one the latest <see cref="RtpSender.GetParameters"/> returned.</summary>
    public required string TransactionId { get; init; }

    /// <summary>Gets the encodings, in the order they were added.</summary>
    public required IReadOnlyList<RtpEncodingParameters> Encodings { get; init; }

    /// <summary>Gets the negotiated send codec, or null before one is negotiated. It cannot be changed here.</summary>
    public RtpCodecParameters? Codec { get; init; }

    /// <summary>Gets the negotiated header extensions. Read-only: they come from negotiation.</summary>
    public IReadOnlyList<RtpHeaderExtension> HeaderExtensions { get; init; } = [];

    /// <summary>Gets the RTCP parameters. Read-only.</summary>
    public RtpRtcpParameters Rtcp { get; init; }
}

/// <summary>Creates an <see cref="RtpSender"/> (<see cref="RtpTransport.AddSender"/>).</summary>
public sealed record RtpSenderInit
{
    /// <summary>Gets the media kind.</summary>
    public required RtpMediaKind Kind { get; init; }

    /// <summary>Gets the SSRC of the first encoding, or null for a random one; further encodings have random ones. It must be unique among the transport's senders.</summary>
    public uint? Ssrc { get; init; }

    /// <summary>
    /// Gets the encodings (W3C WebRTC <c>addTransceiver</c> <c>sendEncodings</c>), or null or empty for one default encoding.
    /// They are validated as W3C WebRTC and RFC 8851 section 10 say; see <see cref="RtpTransport.AddSender"/>.
    /// </summary>
    public IReadOnlyList<RtpEncodingParameters>? Encodings { get; init; }

    /// <summary>Gets the clock that maps wall-clock time to RTP timestamps for sender reports, or null to extrapolate from the last packet sent.</summary>
    public IRtpSenderClock? Clock { get; init; }

    /// <summary>
    /// Gets what the sender asks of the bitrate allocator, or null for the defaults of its kind (<see cref="RtpAllocationParameters.Default"/>). The
    /// encoding's <see cref="RtpEncodingParameters.MaxBitrate"/> and <see cref="RtpEncodingParameters.Priority"/> complete it.
    /// </summary>
    public RtpAllocationParameters? Allocation { get; init; }
}

/// <summary>Creates an <see cref="RtpReceiver"/> (<see cref="RtpTransport.AddReceiver"/>).</summary>
public sealed record RtpReceiverInit
{
    /// <summary>Gets the media kind.</summary>
    public required RtpMediaKind Kind { get; init; }
}

/// <summary>The negotiated state of one sender, applied with <see cref="RtpTransportParameters"/>.</summary>
public sealed record RtpSenderParameters
{
    /// <summary>Gets the sender.</summary>
    public required RtpSender Sender { get; init; }

    /// <summary>Gets a value indicating whether the negotiated direction sends.</summary>
    public bool CanSend { get; init; } = true;

    /// <summary>Gets the codec the sender sends with, including its RTCP feedback (NACK turns on the retransmission store), or null when nothing is negotiated.</summary>
    public RtpCodecParameters? Codec { get; init; }

    /// <summary>
    /// Gets the other payload types the sender may send on its SSRC and sequence space (RFC 4733 telephone events, RFC 3389
    /// comfort noise, RED). Each is named by <see cref="RtpOutgoingPayload.PayloadType"/>.
    /// </summary>
    public IReadOnlyList<RtpCodecParameters> AuxiliaryCodecs { get; init; } = [];

    /// <summary>Gets the media identifier of the sender's section under BUNDLE (RFC 9143 section 15), or null.</summary>
    public string? Mid { get; init; }

    /// <summary>
    /// Gets the RTX format negotiated for <see cref="Codec"/> (RFC 4588 section 8.1), or null for none. With it, and with <c>nack</c> negotiated on
    /// the codec, the sender answers a NACK with an RTX packet on its own RTX SSRC; without it, with a resend on the media SSRC. RTX never
    /// travels in <see cref="AuxiliaryCodecs"/>: that list stays the payload types a caller may send on the media SSRC.
    /// </summary>
    public RtpRtxParameters? Rtx { get; init; }

    /// <summary>
    /// Gets what the negotiation took of a sender with several encodings (RFC 8853 section 5.3): the rids it sends, each written with its rid; or
    /// an empty list when no simulcast was agreed, so that only the largest size is sent, without a rid; or null when nothing was negotiated about
    /// it (a transport used without a description), so that every encoding is sent with its rid. A sender with one encoding ignores it.
    /// </summary>
    public IReadOnlyList<string>? SendRids { get; init; }
}

/// <summary>
/// The RTX format a sender negotiated (RFC 4588 section 8.1): the payload type bound to <c>rtx</c> whose <c>apt</c> is the sender's codec, and its
/// optional <c>rtx-time</c>.
/// </summary>
/// <param name="PayloadType">The RTX payload type (0-127). It differs from the codec's and every auxiliary payload type.</param>
/// <param name="RtxTime">How long the sender keeps a packet for retransmission, measured from its first transmission (<c>rtx-time</c>), or null when none was negotiated. The retransmission store keeps packets at least this long.</param>
public readonly record struct RtpRtxParameters(byte PayloadType, TimeSpan? RtxTime = null);

/// <summary>
/// A remote media source of a receiver's section: its SSRC, the SSRC of its RTX stream when the description pairs them
/// (<c>a=ssrc-group:FID</c>, RFC 5576 section 4.2), and its RTP stream identifier when it has one (RFC 8851).
/// </summary>
/// <param name="Ssrc">The media SSRC.</param>
/// <param name="RtxSsrc">The SSRC of the source's RTX stream, or null when none is signaled.</param>
/// <param name="Rid">The source's rid, or null.</param>
public readonly record struct RtpRemoteSource(uint Ssrc, uint? RtxSsrc = null, string? Rid = null);

/// <summary>The negotiated state of one receiver, applied with <see cref="RtpTransportParameters"/>.</summary>
public sealed record RtpReceiverParameters
{
    /// <summary>Gets the receiver.</summary>
    public required RtpReceiver Receiver { get; init; }

    /// <summary>Gets a value indicating whether the negotiated direction receives.</summary>
    public bool CanReceive { get; init; } = true;

    /// <summary>
    /// Gets the payload types the receiver takes, with their codecs. It may include RTX formats (<c>audio/rtx</c> with an <c>apt</c> parameter in
    /// <see cref="RtpCodecParameters.SdpFmtpLine"/>, RFC 4588 section 8.1) whose <c>apt</c> names another payload type in the list: the
    /// transport unwraps RTX packets (RFC 4588 section 4) and never delivers one as media.
    /// </summary>
    public IReadOnlyList<RtpCodecParameters> Codecs { get; init; } = [];

    /// <summary>Gets the media identifier of the receiver's section under BUNDLE (RFC 9143 section 9.2), or null.</summary>
    public string? Mid { get; init; }

    /// <summary>
    /// Gets the sources the remote description names for the section (<c>a=ssrc</c> and <c>a=ssrc-group:FID</c>, RFC 5576), or the signaling that
    /// names them. They replace the previous description's. An RTX SSRC belongs to the source it is paired with, never to the list of media SSRCs.
    /// </summary>
    public IReadOnlyList<RtpRemoteSource> RemoteSources { get; init; } = [];
}

/// <summary>
/// The negotiated state of a transport: what an SDP negotiation produced, as typed values (the transport references no SDP).
/// <see cref="RtpTransport.Apply"/> takes the whole state each time, so a renegotiation replaces the previous one.
/// </summary>
public sealed record RtpTransportParameters
{
    /// <summary>Gets the negotiated header extensions: one identifier space for the whole bundle (RFC 9143 section 12).</summary>
    public IReadOnlyList<RtpHeaderExtension> HeaderExtensions { get; init; } = [];

    /// <summary>Gets a value indicating whether <c>a=extmap-allow-mixed</c> was negotiated, which lets one packet carry two-byte elements (RFC 8285 section 6).</summary>
    public bool AllowMixedHeaderExtensions { get; init; }

    /// <summary>Gets a value indicating whether RTCP is multiplexed with RTP on one path (RFC 5761). False needs <see cref="RtpTransportOptions.RtcpPath"/>.</summary>
    public bool RtcpMux { get; init; } = true;

    /// <summary>Gets a value indicating whether reduced-size RTCP was negotiated (<c>a=rtcp-rsize</c>, RFC 9429 section 5.11).</summary>
    public bool ReducedSizeRtcp { get; init; }

    /// <summary>Gets the negotiated state of the senders. A sender not listed keeps its previous state.</summary>
    public IReadOnlyList<RtpSenderParameters> Senders { get; init; } = [];

    /// <summary>Gets the negotiated state of the receivers. A receiver not listed keeps its previous state.</summary>
    public IReadOnlyList<RtpReceiverParameters> Receivers { get; init; } = [];
}

/// <summary>
/// Maps the machine's monotonic clock to the RTP timestamp of a sender, so an RTCP sender report's NTP and RTP timestamps
/// correspond to the same instant (RFC 3550 section 6.4.1). The audio pipeline supplies it from its send schedule, the video
/// pipeline from its fixed line.
/// </summary>
/// <remarks>
/// <para>
/// The instant is a <see cref="TimeProvider.GetTimestamp"/> value of the transport's clock (<see cref="RtpSender.TimeProvider"/>),
/// never a wall-clock time: only the transport's RTCP scheduler turns it into NTP, from one anchor it took when it was made, so
/// a step of the host's clock does not move one sender's reports against another's.
/// </para>
/// <para>
/// The transport asks from its RTCP timer, outside every lock of the sender, so an implementation may take the lock it holds
/// while it sends through the sender.
/// </para>
/// </remarks>
public interface IRtpSenderClock
{
    /// <summary>Gets the RTP timestamp that corresponds to the instant <paramref name="timestamp"/>.</summary>
    /// <param name="timestamp">The instant the report is written, a timestamp of <see cref="RtpSender.TimeProvider"/>.</param>
    /// <param name="rtpTimestamp">The RTP timestamp, in the clock of the sender's codec.</param>
    /// <returns>False when the sender has no timeline yet; the transport then extrapolates from the last packet sent.</returns>
    bool TryGetRtpTimestamp(long timestamp, out uint rtpTimestamp);
}

/// <summary>
/// Hears that a sender is about to stop sending, so its owner can finish what is in flight while the sender still accepts
/// packets, such as the end packets of a telephone event (RFC 4733 section 2.5.1.4).
/// </summary>
/// <remarks>
/// <see cref="RtpTransport.Apply"/> calls it synchronously, before the new state is applied and outside every lock of the
/// sender, so an implementation may send through the sender from inside the call.
/// </remarks>
public interface IRtpSenderObserver
{
    /// <summary>Called when the sender is sending and the next <see cref="RtpTransport.Apply"/> stops it (no send direction, or no codec).</summary>
    void SendingStopping();

    /// <summary>
    /// Called when the transport lets RTP leave again after holding it (<see cref="RtpTransport.SetMediaHeld"/>), before the
    /// sender can send: the peer lacks what came before, so a video sender's owner makes its next frame a keyframe. The default
    /// does nothing.
    /// </summary>
    void SendingReleased()
    {
    }

    /// <summary>
    /// Called when the peer asked the sender for a key frame (RTCP PLI, RFC 4585 section 6.3.1, or FIR, RFC 5104 section 4.3.1) and the request is
    /// to be served: the sender's owner makes its encoder produce one. Each encoding is asked for by itself. A PLI that arrives while a key frame of
    /// the encoding is queued, or within 500 ms or a round trip after it left, is dropped; a FIR with a new sequence number, which RFC 5104 section
    /// 4.3.1.2 makes a decoder refresh point the encoder MUST send, is then served once at the end of that time. It is called on a pool
    /// thread, outside every lock of the transport; audio senders never raise it. The default does nothing.
    /// </summary>
    /// <param name="request">What was asked.</param>
    void KeyFrameRequested(RtpKeyFrameRequest request)
    {
    }

    /// <summary>
    /// Called when the bitrate allocator gave the sender another share (design section 4.7): the sender's owner follows it, an audio pipeline by
    /// setting its encoder's bitrate, a video encoder by changing its target or pausing. It is called on a pool thread, outside every lock of
    /// the transport, never after the sender was removed or the transport disposed; several allocations made before it runs are delivered as the
    /// latest, and a change of less than 5% is not delivered. The current allocation is delivered when the observer is set. The default does nothing.
    /// </summary>
    /// <param name="allocation">What the sender was given.</param>
    void BitrateAllocated(in RtpSenderAllocation allocation)
    {
    }
}

/// <summary>The kind of key frame request a peer sent.</summary>
public enum RtpKeyFrameRequestKind
{
    /// <summary>A picture loss indication (RFC 4585 section 6.3.1): the peer lost pictures and wants a point to decode from.</summary>
    PictureLossIndication = 0,

    /// <summary>A full intra request (RFC 5104 section 4.3.1): the peer needs a decoder refresh point (a new decoder, a switched stream, a joining receiver).</summary>
    FullIntraRequest = 1
}

/// <summary>A key frame request a sender's observer hears (<see cref="IRtpSenderObserver.KeyFrameRequested"/>).</summary>
/// <param name="Kind">The kind of request. A coalesced burst of requests reports the strongest: a full intra request over a picture loss indication.</param>
/// <param name="Ssrc">The media SSRC the request named.</param>
/// <param name="Encoding">The index of the encoding with that SSRC: the one that needs the key frame.</param>
public readonly record struct RtpKeyFrameRequest(RtpKeyFrameRequestKind Kind, uint Ssrc, int Encoding);

/// <summary>Why an encoding is not sent although it is active (<see cref="RtpSender.SetSuspended"/>). Each reason has one owner.</summary>
public enum RtpSuspendReason
{
    /// <summary>The peer asked for this size not to be sent.</summary>
    PeerRequest = 0,

    /// <summary>Nobody watches this size (a server said so).</summary>
    NotWatched = 1,

    /// <summary>The processor cannot encode this size in time.</summary>
    Processor = 2,

    /// <summary>The source is too small for this size.</summary>
    SourceTooSmall = 3
}

/// <summary>What the peer asked of the video it is sent (<see cref="RtpSender.PeerRequest"/>).</summary>
/// <param name="ScaleResolutionDownBy">A further factor to scale the picture down by, at least 1.0, or null for none.</param>
/// <param name="MaxFramerate">The most frames a second the peer wants, or null for no limit.</param>
public readonly record struct RtpPeerVideoRequest(double? ScaleResolutionDownBy = null, double? MaxFramerate = null);

/// <summary>Why a receiver needs a key frame (<see cref="RtpReceiver.KeyFrameNeeded"/>, <see cref="RtpReceiver.RequestKeyFrame"/>). Every reason is a loss, which a picture loss indication answers (RFC 5104 section 4.3.1.2).</summary>
public enum RtpKeyFrameReason
{
    /// <summary>The NACK list overflowed (more than 1000 packets missing): repair gave up and the receiver lost its place in the stream.</summary>
    RepairOverflow = 0,

    /// <summary>Packets were lost and not repaired within the repair horizon (<see cref="RtpReceiver.RepairHorizon"/>).</summary>
    UnrecoveredLoss = 1,

    /// <summary>The consumer could not decode the stream.</summary>
    DecodeFailure = 2
}
