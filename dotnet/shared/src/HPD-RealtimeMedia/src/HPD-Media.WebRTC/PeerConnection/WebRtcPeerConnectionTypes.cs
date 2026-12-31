#nullable enable

using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.RtpTransport;
using HPD.Media.Sctp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC;

// The type and its namespace share a name; inside HPD.Media the namespace would win.
using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

/// <summary>
/// Configures a <see cref="WebRtcPeerConnection"/>. A record, so ready-made settings can be adjusted with
/// <c>with { ... }</c>; every value is checked when the connection is created.
/// </summary>
public sealed record WebRtcPeerConnectionOptions
{
    /// <summary>
    /// Gets the DTLS-SRTP handshake for the connection's DTLS role, which the first offer/answer exchange decides (RFC 5763
    /// section 5). The provider is injected so this package carries no TLS implementation.
    /// </summary>
    public required Func<DtlsRole, ISecureHandshake> Dtls { get; init; }

    /// <summary>
    /// Gets a wrapper applied to each selected path as it is installed. Tests only (for example a seeded loss on the path):
    /// it is in the options so it is in place before the first path is selected,
    /// and a replacement connection made from the same options has it too.
    /// </summary>
    internal Func<IDatagramPath, IDatagramPath>? SelectedPathWrapperForTesting { get; init; }

    /// <summary>Gets the SRTP implementation: it turns the keys the handshake exports into packet protectors.</summary>
    public required IWebRtcPacketProtectorFactoryProvider Srtp { get; init; }

    /// <summary>
    /// Gets the codecs every transceiver offers and accepts, per media kind and in preference order (W3C WebRTC
    /// <c>RTCRtpCodecCapability</c>): payload types come from the capabilities (<see cref="RtpCodecCapability.PayloadType"/>), the
    /// media identifier, direction, header extensions and SSRCs from each transceiver. Generic NACK is offered for a codec
    /// that lists <see cref="RtpRtcpFeedback.Nack"/>. A transceiver narrows the list with
    /// <see cref="WebRtcTransceiver.SetCodecPreferences"/>. A section lists the codecs of its direction
    /// (<see cref="RtpCodecCapability.CanEncode"/>). Without video codecs, video sections are rejected.
    /// </summary>
    public required RtpCodecCapabilities Codecs { get; init; }

    /// <summary>
    /// Gets the header extensions the connection offers and accepts. The identifiers are allocated per connection (RFC 9143
    /// section 12) and cannot be chosen: the audio level, the media identifier, the playout delay and the video orientation keep the
    /// identifiers browsers use, 1, 4, 5 and 13, the other extensions take free ones, and identifiers a peer used stay stable. A URI listed
    /// twice is refused. <see cref="RtpHeaderExtensionCapability.Standard"/> by default.
    /// </summary>
    public IReadOnlyList<RtpHeaderExtensionCapability> HeaderExtensions { get; init; } = RtpHeaderExtensionCapability.Standard;

    /// <summary>Gets how the RTP transport sends and receives: the packet size, the pacer, RTCP, the unknown-SSRC hold, and the receive queues.</summary>
    public WebRtcTransportOptions Transport { get; init; } = new();

    /// <summary>
    /// Gets the rules of the offered and accepted formats: how a remote offer's formats match the local ones, and how
    /// telephone-event, comfort noise and the like are answered (<see cref="SdpMediaNegotiator.TryAnswer"/>). The audio rules
    /// are <c>AudioSdpFormatRules.WithRtx</c> of <c>HPD-Media.Rtp.Audio.Sdp</c>: the audio rules with RTX, which an answer carries when the
    /// offer has it and its primary is chosen. This package carries no codec rules.
    /// </summary>
    public required SdpFormatRules FormatRules { get; init; }

    /// <summary>Gets the DTLS certificate, or null for a fresh self-signed ECDSA P-256 certificate the connection owns.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Gets the SRTP profiles the handshake offers, in preference order.</summary>
    public IReadOnlyList<SrtpProtectionProfile> SrtpProfiles { get; init; } =
        [SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80];

    /// <summary>Gets the local address the ICE socket binds; any by default.</summary>
    public IPAddress BindAddress { get; init; } = IPAddress.Any;

    /// <summary>Gets the UDP ports the ICE socket may use, or null for any.</summary>
    public UdpPortRange? Ports { get; init; }

    /// <summary>Gets the public address host candidates advertise, or null for the bound one.</summary>
    public IPAddress? AdvertisedAddress { get; init; }

    /// <summary>Gets STUN and TURN servers, in the URL forms <see cref="IceServerUri"/> parses (TURN over UDP, TCP and TLS).</summary>
    public ReadOnlyMemory<IceServerOptions> IceServers { get; init; }

    /// <summary>
    /// Gets which local candidates are gathered and paired: <see cref="IceGatheringPolicy.RelayOnly"/> is the W3C
    /// <c>iceTransportPolicy: "relay"</c> (LiveKit <c>force_relay</c>).
    /// </summary>
    public IceGatheringPolicy IcePolicy { get; init; } = IceGatheringPolicy.All;

    /// <summary>
    /// Gets whether ICE also runs over TCP (RFC 6544, active side): a <c>tcp active</c> host candidate is offered, remote
    /// <c>tcp passive</c> candidates are paired with it, and a selected TCP pair carries STUN, DTLS and media over one
    /// connection with RFC 4571 framing. UDP pairs rank above TCP pairs, and TCP pairs above relays, so TCP is the path only
    /// where UDP does not work (outgoing UDP blocked, towards a server listening for ICE over TCP). Outbound packets that the
    /// connection cannot take are dropped, not queued (<see cref="WebRtcPeerConnection.IceTcpDroppedPackets"/>).
    /// <see cref="IceGatheringPolicy.RelayOnly"/> excludes it. <see cref="IceTcpPolicy.Disabled"/> by default: a browser
    /// offers no passive candidate to pair with.
    /// </summary>
    public IceTcpPolicy IceTcp { get; init; } = IceTcpPolicy.Disabled;

    /// <summary>
    /// Gets how long candidate gathering may take before it completes with what was found (every STUN and TURN server is
    /// queried at once). Connectivity checks never wait for it: they start with the candidates known, and a candidate found
    /// later (also after ICE connected) is trickled and paired as it arrives. Five seconds by default.
    /// </summary>
    public TimeSpan GatheringTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets how long a connected path may go without consent before the connection fails, or null for the 16 seconds that
    /// connecting and an ICE restart have, which this leaves as they are. More than the 8 seconds after which the connection says
    /// it is disconnected, and at most 30 seconds (RFC 7675 section 5.1).
    /// </summary>
    public TimeSpan? ReconnectTimeout { get; init; }

    /// <summary>
    /// Gets a value indicating whether no RTP is sent while the path in use is silent: from when its consent is late, whatever
    /// the connection's state, also while an ICE restart runs, until that path answers again or a restart selects another. Nothing
    /// RTP leaves meanwhile: no media, resend, probe or padding; senders count what they are given as suppressed
    /// (<see cref="RtpSender.CanSend"/>). RTCP and consent checks go on. The circuit breaker's clocks stand still and start over
    /// when sending does, without the reports from before; the bandwidth estimate goes back to its value from before the silence
    /// on a path between the same addresses, and starts as on a new connection on any other. False by default.
    /// </summary>
    public bool HoldMediaWhilePathSilent { get; init; }

    /// <summary>
    /// Gets what <see cref="HoldMediaWhilePathSilent"/> tells the owner of the media, or null: it is called with true before RTP
    /// is held, so that what keeps unsent media can stop writing and keep it, and with false once RTP may leave again. Calls
    /// come one at a time, in order, and are awaited for up to a second. It runs on the connection's own loops: it must not
    /// negotiate or close the connection.
    /// </summary>
    public Func<bool, ValueTask>? MediaHeldChanged { get; init; }

    /// <summary>
    /// Gets a value indicating whether a newer ICE restart replaces one that is still running, instead of waiting for it to
    /// settle: the older one stops checking, raises no further event, and the path in use stays until a restart selects
    /// another. False by default.
    /// </summary>
    public bool ReplaceRunningRestart { get; init; }

    /// <summary>
    /// Gets a value indicating whether this side yields when a remote offer collides with its own (glare): a polite
    /// connection rolls its offer back, answers, and asks for negotiation again; an impolite one ignores the remote offer.
    /// True by default.
    /// </summary>
    public bool Polite { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether the connection carries data channels: local offers have an
    /// <c>m=application … UDP/DTLS/SCTP webrtc-datachannel</c> section with <c>a=sctp-port</c> and <c>a=max-message-size</c>,
    /// a remote offer's data channel section is accepted, and once the section is negotiated and DTLS is up an SCTP
    /// association (<see cref="WebRtcPeerConnection.Sctp"/>) runs over DTLS application data. False by default. The DTLS
    /// provider must support <see cref="SecureHandshakeOptions.ApplicationData"/>.
    /// </summary>
    public bool EnableDataChannelSection { get; init; }

    /// <summary>
    /// Gets a value indicating whether the data channel section of <see cref="EnableDataChannelSection"/> comes only with video:
    /// a local offer adds it once it has a video section, and a remote offer's is accepted only when that offer has a video
    /// section. A section once negotiated stays. False by default.
    /// </summary>
    public bool DataChannelSectionRequiresVideo { get; init; }

    /// <summary>
    /// Gets the SCTP settings of the data channel association (retransmission timeouts, receive buffer, and the like). The
    /// connection sets the ports, <see cref="MaxMessageSize"/>, the peer's <c>a=max-message-size</c>, the clock, the logger
    /// and the meter factory from its own options. Used with <see cref="EnableDataChannelSection"/>.
    /// </summary>
    public SctpAssociationOptions Sctp { get; init; } = new();

    /// <summary>Gets the SCTP port the data channel section offers (RFC 8841). 5000 by default.</summary>
    public int SctpPort { get; init; } = 5000;

    /// <summary>Gets the largest data channel message this side accepts (RFC 8841 <c>a=max-message-size</c>). 256 KiB by default.</summary>
    public long MaxMessageSize { get; init; } = 262144;

    /// <summary>
    /// Gets the CNAME written in <c>a=ssrc</c> lines and carried in the RTCP SDES of the connection's RTP transport, or null for
    /// a random one per connection (RFC 7022). 1-255 visible ASCII characters.
    /// </summary>
    public string? CanonicalName { get; init; }

    /// <summary>Gets the clock behind the RTP transport's held-packet expiry, retransmission limits, RTCP timing, and pacer. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the logger factory (category <c>HPD.Media.WebRTC.WebRtcPeerConnection</c>, events 5710-5737 and 5750-5765; candidate
    /// gathering, TURN over TCP and TLS (5700-5709) and ICE-TCP (5738-5749) log under
    /// <c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>; the RTP transport logs under <c>HPD.Media.RtpTransport.*</c>,
    /// events 5800-5899), or null for none.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the meter factory for <c>hpd.webrtc.ice_tcp.pairs</c> and the RTP transport's <c>hpd.rtp.*</c> instruments, <c>hpd.rtp.unknown_ssrc.dropped</c> among them, or null for the process-wide meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Dtls, "options.Dtls");
        ArgumentNullException.ThrowIfNull(Srtp, "options.Srtp");
        ArgumentNullException.ThrowIfNull(Codecs, "options.Codecs");
        ArgumentNullException.ThrowIfNull(HeaderExtensions, "options.HeaderExtensions");
        ArgumentNullException.ThrowIfNull(Transport, "options.Transport");
        ArgumentNullException.ThrowIfNull(FormatRules, "options.FormatRules");
        ArgumentNullException.ThrowIfNull(SrtpProfiles, "options.SrtpProfiles");
        ArgumentNullException.ThrowIfNull(BindAddress, "options.BindAddress");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        if (!Enum.IsDefined(IceTcp))
        {
            throw new ArgumentOutOfRangeException("options.IceTcp", IceTcp, "The ICE-TCP policy must be Enabled or Disabled.");
        }

        if (SrtpProfiles.Count == 0)
        {
            throw new ArgumentException("At least one SRTP profile is required.", "options.SrtpProfiles");
        }

        Codecs.Validate();
        Transport.Validate();
        var uris = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < HeaderExtensions.Count; i++)
        {
            RtpHeaderExtensionCapability extension = HeaderExtensions[i] ?? throw new ArgumentNullException($"options.HeaderExtensions[{i}]");
            extension.Validate($"options.HeaderExtensions[{i}]");
            if (!uris.Add(extension.Uri))
            {
                throw new ArgumentException($"The header extension {extension.Uri} is listed twice.", $"options.HeaderExtensions[{i}]");
            }
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(GatheringTimeout, TimeSpan.Zero, "options.GatheringTimeout");
        if (ReconnectTimeout is { } reconnect)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(reconnect, IceDatagramPathOptionsValidator.DefaultDegradedTimeout, "options.ReconnectTimeout");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(reconnect, IceDatagramPathOptionsValidator.MaxConsentTimeout, "options.ReconnectTimeout");
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(SctpPort, 1, "options.SctpPort");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SctpPort, 65535, "options.SctpPort");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxMessageSize, 1, "options.MaxMessageSize");
        ArgumentNullException.ThrowIfNull(Sctp, "options.Sctp");
        if (CanonicalName is { } cname && (cname.Length is 0 or > 255 || cname.Any(c => c <= ' ' || c > '~')))
        {
            throw new ArgumentException("The CNAME must be 1-255 visible ASCII characters.", "options.CanonicalName");
        }

    }

    /// <summary>The association's options: <see cref="Sctp"/> with the connection's ports, sizes, clock, logger and meters.</summary>
    internal SctpAssociationOptions SctpOptionsFor(long? remoteMaxMessageSize) => Sctp with
    {
        LocalPort = (ushort)SctpPort,
        MaxMessageSize = MaxMessageSize,
        RemoteMaxMessageSize = remoteMaxMessageSize ?? Sctp.RemoteMaxMessageSize,
        TimeProvider = TimeProvider,
        LoggerFactory = LoggerFactory,
        MeterFactory = MeterFactory
    };
}

/// <summary>The congestion control feedback a connection offers (design section 7). A connection uses one mechanism for its whole BUNDLE group.</summary>
public enum WebRtcFeedbackMechanism
{
    /// <summary>
    /// Transport-wide congestion control feedback (draft-holmer-rmcat-transport-wide-cc-extensions-01): <c>a=rtcp-fb:&lt;pt&gt; transport-cc</c> on the
    /// codecs that list it, and the transport-wide sequence number extension. What browsers and LiveKit use.
    /// </summary>
    TransportCc = 0,

    /// <summary>
    /// RTP congestion control feedback (RFC 8888): <c>a=rtcp-fb:&lt;pt&gt; ack ccfb</c> on each codec, offered in place of transport-wide feedback, and no
    /// transport-wide sequence number extension.
    /// </summary>
    CongestionControlFeedback = 1
}

/// <summary>How the connection's <see cref="RtpTransport"/> sends and receives: the subset of <see cref="RtpTransportOptions"/> a peer connection does not own.</summary>
public sealed record WebRtcTransportOptions
{
    /// <summary>Gets the largest RTP packet sent, SRTP protection included. 1200 by default, which leaves room for IPv6, UDP, and TURN headers.</summary>
    public int MaxPacketSize { get; init; } = RtpTransportOptions.DefaultMaxPacketSize;

    /// <summary>Gets the pacer: its queue sizes, burst and queue time. The pacer's rate follows the bandwidth estimate (<see cref="Congestion"/>).</summary>
    public RtpPacerOptions Pacer { get; init; } = new();

    /// <summary>
    /// Gets the congestion control of the transport: the start and bounds of the target rate, and the circuit breaker. The breaker arms from the first
    /// media packet sent on a peer connection (RFC 8834 section 7.1 requires WebRTC endpoints to implement RFC 8083).
    /// </summary>
    public RtpCongestionOptions Congestion { get; init; } = new();

    /// <summary>
    /// Gets the congestion feedback the connection offers: <see cref="WebRtcFeedbackMechanism.TransportCc"/> by default, or
    /// <see cref="WebRtcFeedbackMechanism.CongestionControlFeedback"/> to offer RFC 8888 in its place. The answer to an offer keeps the mechanism the
    /// peer offered, transport-wide feedback first when it offers both and the connection did not negotiate one before.
    /// </summary>
    public WebRtcFeedbackMechanism FeedbackMechanism { get; init; } = WebRtcFeedbackMechanism.TransportCc;

    /// <summary>Gets RTCP: the report interval and the session bandwidth.</summary>
    public RtpRtcpOptions Rtcp { get; init; } = new();

    /// <summary>Gets how RTP of SSRCs nothing names yet is held and dropped.</summary>
    public RtpUnknownSsrcOptions UnknownSsrc { get; init; } = new();

    /// <summary>Gets how many received packets each audio receiver buffers for its reader before dropping the oldest. 256 by default.</summary>
    public int AudioReceiveCapacity { get; init; } = 256;

    /// <summary>Gets how many received packets each video receiver buffers for its reader before dropping the oldest. 2048 by default.</summary>
    public int VideoReceiveCapacity { get; init; } = 2048;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Pacer, "options.Transport.Pacer");
        ArgumentNullException.ThrowIfNull(Rtcp, "options.Transport.Rtcp");
        ArgumentNullException.ThrowIfNull(UnknownSsrc, "options.Transport.UnknownSsrc");
        ArgumentNullException.ThrowIfNull(Congestion, "options.Transport.Congestion");
        if (!Enum.IsDefined(FeedbackMechanism))
        {
            throw new ArgumentOutOfRangeException("options.Transport.FeedbackMechanism", FeedbackMechanism, "The feedback mechanism is not defined.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPacketSize, 256, "options.Transport.MaxPacketSize");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPacketSize, 9000, "options.Transport.MaxPacketSize");
        ArgumentOutOfRangeException.ThrowIfLessThan(AudioReceiveCapacity, 1, "options.Transport.AudioReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(AudioReceiveCapacity, 65536, "options.Transport.AudioReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfLessThan(VideoReceiveCapacity, 1, "options.Transport.VideoReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(VideoReceiveCapacity, 65536, "options.Transport.VideoReceiveCapacity");
    }
}

/// <summary>Describes a transceiver to add with <see cref="WebRtcPeerConnection.AddTransceiver"/> (W3C WebRTC <c>RTCRtpTransceiverInit</c>, with the kind).</summary>
public sealed record WebRtcTransceiverInit
{
    /// <summary>Gets the media kind. Video needs video codecs (<see cref="WebRtcPeerConnectionOptions.Codecs"/>).</summary>
    public required RtpMediaKind Kind { get; init; }

    /// <summary>Gets the direction this side wants. <see cref="SdpMediaDirection.SendRecv"/> by default.</summary>
    public SdpMediaDirection Direction { get; init; } = SdpMediaDirection.SendRecv;

    /// <summary>
    /// Gets the media stream ids of <c>a=msid</c> (RFC 8830): one line per id, or none for <c>-</c> (no stream). Written only
    /// with a <see cref="TrackId"/>.
    /// </summary>
    public IReadOnlyList<string> StreamIds { get; init; } = [];

    /// <summary>
    /// Gets the track id of <c>a=msid</c>, or null for none; LiveKit matches a published track by it (the track's cid). The
    /// id names the track the sender sends, which this library has no object for.
    /// </summary>
    public string? TrackId { get; init; }

    /// <summary>
    /// Gets the sender's encodings (W3C <c>sendEncodings</c>): one by default; a video sender takes up to three, each with a rid, which is
    /// simulcast (RFC 8853). Give the smallest size first: it leaves the pacer first. The offer names them with <c>a=rid</c> and
    /// <c>a=simulcast:send</c>; an answer that takes no simulcast gets the largest size alone, and this side's own answers agree to none.
    /// The checks are those of <see cref="RtpTransport.AddSender"/>.
    /// </summary>
    public IReadOnlyList<RtpEncodingParameters>? SendEncodings { get; init; }

    /// <summary>Gets the SSRC to send with, or null for a random one unique in the connection.</summary>
    public uint? LocalSsrc { get; init; }
}

/// <summary>
/// The result of the latest completed offer/answer exchange for one transceiver: the local and remote m-lines, the
/// direction this side ended up with, and the header extensions, codec and feedback both sides agreed on.
/// </summary>
public sealed class WebRtcTransceiverNegotiation
{
    // What the exchange took of a sender with several encodings (RtpSenderParameters.SendRids).
    internal IReadOnlyList<string>? SendRids { get; init; }

    internal WebRtcTransceiverNegotiation(
        ulong generation,
        WebRtcNegotiationRole localRole,
        SdpMediaSection localSection,
        SdpMediaSection remoteSection,
        SdpMediaDirection direction,
        IReadOnlyList<RtpHeaderExtension> extensions,
        RtpCodecParameters? codec,
        RtpCodecParameters[] sendAuxiliaryCodecs,
        RtpCodecParameters[] receiveCodecs,
        RtpRemoteSource[] remoteSources,
        RtpRtxParameters? sendRtx)
    {
        SendRtx = sendRtx;
        Generation = generation;
        LocalRole = localRole;
        LocalSection = localSection;
        RemoteSection = remoteSection;
        Direction = direction;
        Extensions = extensions;
        Codec = codec;
        SendAuxiliaryCodecs = sendAuxiliaryCodecs;
        ReceiveCodecs = receiveCodecs;
        RemoteSources = remoteSources;
    }

    /// <summary>Gets the media generation of the exchange (<see cref="WebRtcMediaGeneration.Generation"/>).</summary>
    public ulong Generation { get; }

    /// <summary>Gets whether this side offered or answered.</summary>
    public WebRtcNegotiationRole LocalRole { get; }

    /// <summary>Gets this side's m-line: in the offer when it offered, in the answer when it answered. It lists the payload types this side receives.</summary>
    public SdpMediaSection LocalSection { get; }

    /// <summary>Gets the peer's m-line. Its payload types and fmtp (such as Opus <c>usedtx</c> and <c>stereo</c>) govern what this side sends.</summary>
    public SdpMediaSection RemoteSection { get; }

    /// <summary>Gets the direction from this side's point of view.</summary>
    public SdpMediaDirection Direction { get; }

    /// <summary>
    /// Gets the header extensions both sides agreed on (the answer's), each with the direction from this side's point of view.
    /// The identifiers are the connection's: one identifier space covers the bundle (RFC 9143 section 12).
    /// </summary>
    public IReadOnlyList<RtpHeaderExtension> Extensions { get; }

    /// <summary>
    /// Gets the codec this side sends: the first format of the answer that is not telephone-event, comfort noise, RED, FEC, or
    /// RTX, with the RTCP feedback the answer carries for it (generic NACK among it), or null when the answer has none.
    /// </summary>
    public RtpCodecParameters? Codec { get; }

    /// <summary>
    /// Gets the media sources the peer's m-line names (<c>a=ssrc</c>), each with the SSRC of its RTX stream when an <c>a=ssrc-group:FID</c> pairs
    /// them (RFC 5576 section 4.2). An RTX SSRC is no media source of its own: it appears only as <see cref="RtpRemoteSource.RtxSsrc"/>.
    /// </summary>
    public ReadOnlyMemory<RtpRemoteSource> RemoteSources { get; }

    /// <summary>Gets the telephone-event and comfort-noise formats of the answer: the payload types the sender may send beside <see cref="Codec"/>.</summary>
    internal RtpCodecParameters[] SendAuxiliaryCodecs { get; }

    /// <summary>Gets the RTX format the answer pairs with <see cref="Codec"/> (RFC 4588 section 8.1, <c>apt</c>), or null when it has none.</summary>
    internal RtpRtxParameters? SendRtx { get; }

    /// <summary>Gets every format of this side's section: the payload types the receiver accepts.</summary>
    internal RtpCodecParameters[] ReceiveCodecs { get; }

    /// <summary>Gets a value indicating whether this side receives.</summary>
    public bool CanReceive => Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly;

    /// <summary>Gets a value indicating whether this side sends.</summary>
    public bool CanSend => Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;
}

/// <summary>Why a transceiver's m-line was rejected.</summary>
public enum WebRtcRejectionReason
{
    /// <summary>The transceiver is not rejected for a reason of its own: it is live, or it was stopped by this side or by the peer's rejection.</summary>
    None = 0,

    /// <summary>The peer's section offers no codec this connection supports, such as a video section of a connection without video codecs (RFC 9429 section 5.3.1).</summary>
    NoCommonCodec = 1
}

/// <summary>What became of the data channel section (<c>m=application … webrtc-datachannel</c>) in the latest exchange.</summary>
/// <param name="Mid">The section's media identifier.</param>
/// <param name="Accepted">Whether the peer accepted the section (a non-zero port).</param>
/// <param name="RemoteSctpPort">The peer's <c>a=sctp-port</c>, or null.</param>
/// <param name="RemoteMaxMessageSize">The peer's <c>a=max-message-size</c>, or null (RFC 8841 then means 64 KiB).</param>
public sealed record WebRtcDataChannelSection(string Mid, bool Accepted, int? RemoteSctpPort, long? RemoteMaxMessageSize);

/// <summary>A local offer from <see cref="WebRtcPeerConnection.CreateOfferAsync"/>.</summary>
/// <param name="OfferId">The offer's id, increasing by one per offer; signaling echoes it (LiveKit <c>SessionDescription.id</c>) so a late answer to an older offer is ignored.</param>
/// <param name="Description">The offer.</param>
/// <param name="IceRestart">Whether the offer restarts ICE.</param>
public readonly record struct WebRtcLocalOffer(long OfferId, WebRtcSessionDescription Description, bool IceRestart);

/// <summary>What <see cref="WebRtcPeerConnection.SetRemoteOfferAsync"/> did.</summary>
/// <param name="Status">
/// <see cref="WebRtcSessionStatus.Success"/>, or why the offer was not applied: <see cref="WebRtcSessionStatus.Glare"/>
/// (an impolite connection kept its own offer), <see cref="WebRtcSessionStatus.InvalidDescription"/>,
/// <see cref="WebRtcSessionStatus.InvalidState"/>, or <see cref="WebRtcSessionStatus.Closed"/>.
/// </param>
/// <param name="IceRestart">Whether the offer restarts ICE.</param>
/// <param name="Added">
/// The transceivers the offer's new audio and video m-lines created, in m-line order, the ones the connection has no codecs for
/// among them. Each is answered <see cref="SdpMediaDirection.Inactive"/>
/// unless its <see cref="WebRtcTransceiver.Direction"/> is set before <see cref="WebRtcPeerConnection.CreateAnswerAsync"/>.
/// </param>
public readonly record struct WebRtcRemoteOfferResult(WebRtcSessionStatus Status, bool IceRestart, IReadOnlyList<WebRtcTransceiver> Added);

/// <summary>The state of a <see cref="WebRtcPeerConnection"/>, as the W3C <c>connectionState</c> names it.</summary>
public enum WebRtcPeerConnectionState
{
    /// <summary>No exchange has completed yet.</summary>
    New = 0,

    /// <summary>ICE or DTLS is connecting.</summary>
    Connecting = 1,

    /// <summary>ICE selected a pair and DTLS-SRTP keyed every stream.</summary>
    Connected = 2,

    /// <summary>ICE consent checks are failing; the connection may recover.</summary>
    Disconnected = 3,

    /// <summary>The connection failed (<see cref="WebRtcPeerConnection.Failure"/>).</summary>
    Failed = 4,

    /// <summary>The connection is closed.</summary>
    Closed = 5
}

/// <summary>Why a <see cref="WebRtcPeerConnection"/> failed.</summary>
public enum WebRtcPeerConnectionFailure
{
    /// <summary>Not failed.</summary>
    None = 0,

    /// <summary>ICE found no working candidate pair.</summary>
    IceFailed = 1,

    /// <summary>The DTLS handshake failed, the peer's certificate did not match its fingerprint, or no SRTP keys could be derived.</summary>
    DtlsFailed = 2,

    /// <summary>ICE consent expired on the selected pair (RFC 7675).</summary>
    ConsentExpired = 3
}

/// <summary>The failure of a <see cref="WebRtcPeerConnection"/>.</summary>
public sealed class WebRtcPeerConnectionException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="WebRtcPeerConnectionException"/> class.</summary>
    public WebRtcPeerConnectionException(WebRtcPeerConnectionFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    /// <summary>Gets why the connection failed.</summary>
    public WebRtcPeerConnectionFailure Failure { get; }
}

/// <summary>What happened in a <see cref="WebRtcPeerConnection"/>.</summary>
public enum WebRtcPeerConnectionEventKind
{
    /// <summary>A local candidate to trickle: <see cref="WebRtcPeerConnectionEvent.Candidate"/>, with its mid and username fragment.</summary>
    LocalCandidate = 0,

    /// <summary>Gathering completed: no more local candidates come (trickle end-of-candidates). Raised once.</summary>
    LocalCandidatesComplete = 1,

    /// <summary>A local candidate is gone (its TURN relay's connection was lost or the relay expired).</summary>
    LocalCandidateRemoved = 2,

    /// <summary>A change needs a new offer: create one with <see cref="WebRtcPeerConnection.CreateOfferAsync"/>. Requests made meanwhile are coalesced.</summary>
    NegotiationNeeded = 3,

    /// <summary>ICE selected a candidate pair; DTLS starts. The endpoints are set.</summary>
    IceConnected = 4,

    /// <summary>DTLS-SRTP keyed every stream; media flows. <see cref="WebRtcPeerConnectionEvent.DtlsRole"/> is set.</summary>
    Connected = 5,

    /// <summary>ICE consent checks are failing.</summary>
    Disconnected = 6,

    /// <summary>ICE consent recovered.</summary>
    Reconnected = 7,

    /// <summary>The connection failed; <see cref="WebRtcPeerConnectionEvent.Failure"/> says why.</summary>
    Failed = 8,

    /// <summary>An ICE restart began; media stays on the old pair.</summary>
    IceRestartStarted = 9,

    /// <summary>The ICE restart selected a new pair and media moved to it.</summary>
    IceRestartCompleted = 10,

    /// <summary>The ICE restart found no pair; media stays on the old one while its consent holds.</summary>
    IceRestartFailed = 11,

    /// <summary>The connection closed. The last event.</summary>
    Closed = 12,

    /// <summary>
    /// The peer ended the DTLS association: it sent <c>close_notify</c> or a fatal alert (W3C WebRTC section 5.5, DTLS transport
    /// state <c>closed</c>). It is not a failure and does not change <see cref="WebRtcPeerConnection.State"/>;
    /// <see cref="WebRtcPeerConnectionEvent.DtlsClose"/> and <see cref="WebRtcPeerConnectionEvent.Message"/> say how. Raised at most once,
    /// never for this side's own disposal.
    /// </summary>
    RemoteClosed = 13,

    /// <summary>
    /// The RFC 8083 circuit breaker stopped the connection's <see cref="WebRtcPeerConnection.Transport"/> (design section 4.5): the peer's RTCP stopped,
    /// the peer received nothing, or the reported loss says the rate is far beyond what a TCP flow would get. Stopping is final for the transport:
    /// no RTP is sent or accepted for sending any more, though ICE consent may still hold the connection <see cref="WebRtcPeerConnectionState.Connected"/>.
    /// <see cref="WebRtcPeerConnectionEvent.CircuitBreakerTrip"/> says which breaker tripped. A restart on the same 5-tuple waits at least the trip's
    /// triggering interval, so a user of the connection replaces it with a new one rather than resuming it. Raised at most once.
    /// </summary>
    CircuitBreakerStopped = 14
}

/// <summary>The state of the DTLS transport of a <see cref="WebRtcPeerConnection"/> (W3C WebRTC <c>RTCDtlsTransportState</c>, section 5.5).</summary>
public enum WebRtcDtlsTransportState
{
    /// <summary>DTLS has not started.</summary>
    New = 0,

    /// <summary>The DTLS handshake is running.</summary>
    Connecting = 1,

    /// <summary>The handshake completed and the peer's certificate matched its fingerprint.</summary>
    Connected = 2,

    /// <summary>The peer sent <c>close_notify</c> or a fatal alert after the handshake, or this side closed the connection.</summary>
    Closed = 3,

    /// <summary>The handshake failed, or the peer's certificate did not match its fingerprint.</summary>
    Failed = 4
}

/// <summary>One event of a <see cref="WebRtcPeerConnection"/>, read with <see cref="WebRtcPeerConnection.ReadEventAsync"/>.</summary>
public readonly struct WebRtcPeerConnectionEvent
{
    /// <summary>Gets what happened.</summary>
    public required WebRtcPeerConnectionEventKind Kind { get; init; }

    /// <summary>Gets the candidate of <see cref="WebRtcPeerConnectionEventKind.LocalCandidate"/> and <see cref="WebRtcPeerConnectionEventKind.LocalCandidateRemoved"/>.</summary>
    public WebRtcIceCandidate Candidate { get; init; }

    /// <summary>Gets the local endpoint of the selected pair, when the event concerns one.</summary>
    public IPEndPoint? LocalEndPoint { get; init; }

    /// <summary>Gets the remote endpoint of the selected pair, when the event concerns one.</summary>
    public IPEndPoint? RemoteEndPoint { get; init; }

    /// <summary>Gets the DTLS role of <see cref="WebRtcPeerConnectionEventKind.Connected"/>.</summary>
    public DtlsRole? DtlsRole { get; init; }

    /// <summary>Gets the failure of <see cref="WebRtcPeerConnectionEventKind.Failed"/>.</summary>
    public WebRtcPeerConnectionFailure Failure { get; init; }

    /// <summary>
    /// Gets how the DTLS association ended for <see cref="WebRtcPeerConnectionEventKind.RemoteClosed"/>:
    /// <see cref="SecureApplicationDataCloseKind.CloseNotify"/> (an orderly close) or <see cref="SecureApplicationDataCloseKind.Alert"/> (a fatal alert).
    /// </summary>
    public SecureApplicationDataCloseKind DtlsClose { get; init; }

    /// <summary>Gets what the circuit breaker did for <see cref="WebRtcPeerConnectionEventKind.CircuitBreakerStopped"/>: its reason, the triggering interval, and the stop action.</summary>
    public RtpCircuitBreakerTrip? CircuitBreakerTrip { get; init; }

    /// <summary>Gets a description of the event, or null.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// One m-line of a <see cref="WebRtcPeerConnection"/> (W3C WebRTC <c>RTCRtpTransceiver</c>): its media identifier, the direction
/// this side wants and the one negotiated, and the <see cref="RtpSender"/> and <see cref="RtpReceiver"/> of the connection's
/// <see cref="WebRtcPeerConnection.Transport"/> that carry its packets.
/// </summary>
public sealed class WebRtcTransceiver
{
    private readonly WebRtcPeerConnection owner;
    private readonly RtpSender? sender;
    private readonly RtpReceiver? receiver;
    private SdpMediaDirection direction;
    private IReadOnlyList<RtpCodecCapability> preferences = [];
    private KeyValuePair<string, string>[] formatParameters = [];
    private WebRtcTransceiverNegotiation? negotiation;

    internal WebRtcTransceiver(
        WebRtcPeerConnection owner,
        string mid,
        RtpMediaKind kind,
        SdpMediaDirection direction,
        SdpMsid[] msids,
        bool remoteOffered,
        RtpSender? sender,
        RtpReceiver? receiver)
    {
        this.owner = owner;
        Mid = mid;
        Kind = kind;
        this.direction = direction;
        Msids = msids;
        IsRemoteOffered = remoteOffered;
        this.sender = sender;
        this.receiver = receiver;
    }

    /// <summary>
    /// Gets the media identifier (<c>a=mid</c>). Mids this side allocates are never reused within a connection. A transceiver the
    /// application added takes the media identifier of the remote section that is associated with it (RFC 9429 section 5.10).
    /// </summary>
    public string Mid { get; internal set; }

    /// <summary>Gets the media kind.</summary>
    public RtpMediaKind Kind { get; }

    /// <summary>
    /// Gets or sets the direction this side wants. Setting it on a negotiated transceiver asks for a new negotiation
    /// (<see cref="WebRtcPeerConnectionEventKind.NegotiationNeeded"/>); on a transceiver a pending remote offer added, it
    /// decides how <see cref="WebRtcPeerConnection.CreateAnswerAsync"/> answers it. Stopping is <see cref="Stop"/>: a
    /// direction that is not one of the four SDP directions, or a stopping or stopped transceiver, is refused.
    /// </summary>
    /// <exception cref="ArgumentException">The direction is not defined.</exception>
    /// <exception cref="InvalidOperationException">The transceiver is stopping or stopped.</exception>
    public SdpMediaDirection Direction
    {
        get => direction;
        set => owner.SetDirection(this, value);
    }

    /// <summary>Gets the negotiated direction from this side's point of view, or null before an exchange covered the transceiver.</summary>
    public SdpMediaDirection? CurrentDirection => Negotiation?.Direction;

    /// <summary>
    /// Gets the sender: it owns the SSRC and the sequence numbers of what this side sends on the m-line, and its codec,
    /// header extensions, and encodings are those the negotiation applied.
    /// </summary>
    /// <exception cref="InvalidOperationException">The transceiver was rejected because the connection has no codecs of its kind (see <see cref="RejectionReason"/>); it has no sender.</exception>
    public RtpSender Sender => sender ?? throw Unsupported();

    /// <summary>Gets the receiver of what the peer sends on the m-line.</summary>
    /// <exception cref="InvalidOperationException">The transceiver was rejected because the connection has no codecs of its kind (see <see cref="RejectionReason"/>); it has no receiver.</exception>
    public RtpReceiver Receiver => receiver ?? throw Unsupported();

    /// <summary>Gets the <c>a=msid</c> declarations (one per stream id, each with the track id), or empty.</summary>
    internal SdpMsid[] Msids { get; set; }

    /// <summary>Gets the first <c>a=msid</c> stream and track, or null.</summary>
    public SdpMsid? Msid => Msids.Length == 0 ? null : Msids[0];

    /// <summary>Gets a value indicating whether a remote offer created the transceiver.</summary>
    public bool IsRemoteOffered { get; }

    /// <summary>Gets a value indicating whether a description named the transceiver's m-section: one this side offered, or the peer's section it is bound to (RFC 9429 section 5.2.2).</summary>
    internal bool Associated { get; set; }

    /// <summary>
    /// Gets a value indicating whether the pending remote offer's m-line for this transceiver can be accepted: its DTLS
    /// setup is usable and it shares a codec with the connection's codecs.
    /// </summary>
    public bool CanAccept { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="Stop"/> was called or the peer rejected the m-line, and the transceiver
    /// sends and receives nothing more. The m-line is rejected (port 0) in the next description; the transceiver is stopped
    /// once the exchange that carries the rejection is applied (<see cref="IsStopped"/>), or at once when it was never in a
    /// description.
    /// </summary>
    public bool IsStopping { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the transceiver is stopped: its m-line was rejected in an applied exchange, by this side
    /// (<see cref="Stop"/>) or by the peer, or it was stopped before any description named it (RFC 9429 section 5.2.2).
    /// </summary>
    public bool IsStopped { get; internal set; }

    /// <summary>Gets why the m-line was rejected, when the reason is the transceiver's own, such as a section of a kind that is not supported.</summary>
    public WebRtcRejectionReason RejectionReason { get; internal set; }

    /// <summary>Gets the latest negotiation, or null before an exchange covered the transceiver or after it was rejected.</summary>
    public WebRtcTransceiverNegotiation? Negotiation
    {
        get => negotiation;
        internal set
        {
            negotiation = value;
            HasBeenNegotiatedToSend |= value?.Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;
        }
    }

    /// <summary>
    /// Gets a value indicating whether an exchange let this side send on the m-line. From then on every description names its track and sources, also one in
    /// which it does not send (RFC 9429 section 5.2.2, as libwebrtc): a browser whose source goes and comes back with the same SSRC may show
    /// no more pictures.
    /// </summary>
    internal bool HasBeenNegotiatedToSend { get; private set; }

    /// <summary>Gets the codecs the transceiver offers and accepts, in preference order: the preferences set with <see cref="SetCodecPreferences"/>, else the connection's.</summary>
    internal IReadOnlyList<RtpCodecCapability> CodecPreferences => preferences;

    /// <summary>
    /// Narrows and orders the codecs this transceiver offers and accepts from the next description on (W3C
    /// <c>setCodecPreferences</c>, RFC 9429 section 4.2.6). Duplicates are removed. An empty list resets the default.
    /// </summary>
    /// <param name="codecs">The codecs, a subset of <see cref="WebRtcPeerConnectionOptions.Codecs"/>.</param>
    /// <exception cref="ArgumentException">A codec is not one the connection's capabilities list, or the list holds only telephone-event, comfort noise, RED, FEC, or RTX.</exception>
    /// <exception cref="InvalidOperationException">The transceiver is stopping or stopped.</exception>
    public void SetCodecPreferences(IReadOnlyList<RtpCodecCapability> codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        preferences = owner.ValidateCodecPreferences(this, codecs);
        owner.OnCodecPreferencesChanged(this);
    }

    /// <summary>
    /// Gets the format parameters this transceiver's m-line states beyond those of the codecs, by MIME type
    /// (<see cref="SetFormatParameters"/>).
    /// </summary>
    internal KeyValuePair<string, string>[] FormatParameters
    {
        get => formatParameters;
        set => formatParameters = value;
    }

    /// <summary>
    /// Sets format parameters (<c>a=fmtp</c>) that this transceiver's m-line states for one codec, and no other m-line does,
    /// even where they share the payload type: such as <c>stereo=1</c> for Opus (RFC 7587 section 6.1) on one audio section
    /// and not on another. A parameter the codec already states (<see cref="RtpCodecCapability.SdpFmtpLine"/>) is replaced;
    /// the others are kept. They are written from the next description on, both offered and answered; on a transceiver a
    /// pending remote offer added they go into the answer, else they ask for a new negotiation.
    /// </summary>
    /// <param name="mimeType">The codec, such as <c>audio/opus</c>.</param>
    /// <param name="parameters">The parameters, as <c>name=value</c> pairs separated by <c>;</c>, or null to state none.</param>
    /// <exception cref="ArgumentException">The MIME type is not of the transceiver's kind, or a parameter is not <c>name=value</c>.</exception>
    /// <exception cref="InvalidOperationException">The transceiver is stopping or stopped.</exception>
    public void SetFormatParameters(string mimeType, string? parameters)
    {
        ArgumentException.ThrowIfNullOrEmpty(mimeType);
        owner.SetFormatParameters(this, mimeType, parameters);
    }

    /// <summary>
    /// Sets the streams of what this side sends (W3C <c>setStreams</c>): the <c>a=msid</c> lines of the next description. Tracks that share a
    /// stream are kept in step by a browser. A transceiver that has no track identifier gets a random one, since <c>a=msid</c> names a track
    /// (RFC 8830). On a transceiver a pending remote offer added it applies to the answer; else it asks for a new negotiation.
    /// </summary>
    /// <param name="streamIds">The stream identifiers; empty for a track in no stream.</param>
    /// <exception cref="InvalidOperationException">The transceiver is stopping or stopped.</exception>
    public void SetStreams(IReadOnlyList<string> streamIds)
    {
        ArgumentNullException.ThrowIfNull(streamIds);
        owner.SetStreams(this, streamIds);
    }

    /// <summary>
    /// Stops the transceiver (W3C <c>stop()</c>): the sender sends an RTCP BYE and nothing more, RTP and RTCP stop, and its
    /// m-line is rejected (port 0) from the next description on. It is stopped once the rejection is applied, or at once when
    /// no description ever named it.
    /// </summary>
    public void Stop() => owner.StopTransceiver(this);

    internal void SetDirectionCore(SdpMediaDirection value) => direction = value;

    internal RtpSender? SenderOrNull => sender;

    internal RtpReceiver? ReceiverOrNull => receiver;

    private InvalidOperationException Unsupported() =>
        new($"The {Kind} transceiver was rejected: the connection has no codecs of its kind; it has no sender or receiver.");
}
