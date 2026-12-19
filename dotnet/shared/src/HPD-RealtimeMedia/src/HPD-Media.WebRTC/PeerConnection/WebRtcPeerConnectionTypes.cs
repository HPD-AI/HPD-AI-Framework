#nullable enable

using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Sctp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC;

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

    /// <summary>Gets the SRTP implementation: it turns the keys the handshake exports into packet protectors.</summary>
    public required IWebRtcPacketProtectorFactoryProvider Srtp { get; init; }

    /// <summary>
    /// Gets the local audio formats every audio transceiver offers and accepts: payload types, rtpmaps, fmtps, and RTCP
    /// feedback, in preference order. Its <see cref="SdpMediaOfferOptions.Kind"/> is <see cref="SdpMediaKind.Audio"/>. The
    /// media identifier, direction, header extensions and SSRCs come from each transceiver; those members of this value are
    /// ignored. <see cref="WebRtcTransceiverInit.Audio"/> overrides it per transceiver.
    /// </summary>
    public required SdpMediaOfferOptions Audio { get; init; }

    /// <summary>
    /// Gets the rules of the offered and accepted formats: how a remote offer's formats match the local ones, and how
    /// telephone-event, comfort noise and the like are answered (<see cref="SdpMediaNegotiator.TryAnswer"/>). The audio rules
    /// are <c>AudioSdpFormatRules.Default</c> of <c>HPD-Media.Rtp.Audio.Sdp</c>; this package carries no codec rules.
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
    /// Gets a value indicating whether this side yields when a remote offer collides with its own (glare): a polite
    /// connection rolls its offer back, answers, and asks for negotiation again; an impolite one ignores the remote offer.
    /// True by default.
    /// </summary>
    public bool Polite { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether generic NACK (<c>a=rtcp-fb:&lt;pt&gt; nack</c>) is offered and accepted for every
    /// codec, so the peer can ask for lost packets of the sent audio, which are resent from the last 512. True by default.
    /// </summary>
    public bool EnableNack { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether the connection carries data channels: local offers have an
    /// <c>m=application … UDP/DTLS/SCTP webrtc-datachannel</c> section with <c>a=sctp-port</c> and <c>a=max-message-size</c>,
    /// a remote offer's data channel section is accepted, and once the section is negotiated and DTLS is up an SCTP
    /// association (<see cref="WebRtcPeerConnection.Sctp"/>) runs over DTLS application data. False by default. The DTLS
    /// provider must support <see cref="SecureHandshakeOptions.ApplicationData"/>.
    /// </summary>
    public bool EnableDataChannelSection { get; init; }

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

    /// <summary>Gets how RTP of SSRCs nothing names yet is held and dropped.</summary>
    public WebRtcUnknownSsrcOptions UnknownSsrc { get; init; } = new();

    /// <summary>Gets how many received packets each stream buffers for its reader before dropping the oldest. 256 by default.</summary>
    public int StreamReceiveCapacity { get; init; } = 256;

    /// <summary>
    /// Gets the CNAME written in <c>a=ssrc</c> lines and carried in the RTCP SDES of every stream's RTP session, or null for
    /// a random one per connection (RFC 7022). 1-255 visible ASCII characters.
    /// </summary>
    public string? CanonicalName { get; init; }

    /// <summary>Gets the clock behind held-packet expiry and retransmission limits. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the logger factory (category <c>HPD.Media.WebRTC.WebRtcPeerConnection</c>, events 5710-5737; candidate
    /// gathering, TURN over TCP and TLS (5700-5709) and ICE-TCP (5738-5749) log under
    /// <c>HPD.Media.WebRTC.FullIceDatagramPathFactory</c>), or null for none.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the meter factory for <c>hpd.webrtc.unknown_ssrc.dropped</c> and <c>hpd.webrtc.ice_tcp.pairs</c>, or null for the process-wide meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Dtls, "options.Dtls");
        ArgumentNullException.ThrowIfNull(Srtp, "options.Srtp");
        ArgumentNullException.ThrowIfNull(Audio, "options.Audio");
        ArgumentNullException.ThrowIfNull(FormatRules, "options.FormatRules");
        ArgumentNullException.ThrowIfNull(SrtpProfiles, "options.SrtpProfiles");
        ArgumentNullException.ThrowIfNull(BindAddress, "options.BindAddress");
        ArgumentNullException.ThrowIfNull(UnknownSsrc, "options.UnknownSsrc");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        if (!Enum.IsDefined(IceTcp))
        {
            throw new ArgumentOutOfRangeException("options.IceTcp", IceTcp, "The ICE-TCP policy must be Enabled or Disabled.");
        }

        if (SrtpProfiles.Count == 0)
        {
            throw new ArgumentException("At least one SRTP profile is required.", "options.SrtpProfiles");
        }

        if (Audio.Kind != SdpMediaKind.Audio)
        {
            throw new ArgumentException("The audio formats must be of kind Audio.", "options.Audio");
        }

        if (Audio.Formats.IsEmpty)
        {
            throw new ArgumentException("At least one audio payload type is required.", "options.Audio");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(GatheringTimeout, TimeSpan.Zero, "options.GatheringTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThan(SctpPort, 1, "options.SctpPort");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SctpPort, 65535, "options.SctpPort");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxMessageSize, 1, "options.MaxMessageSize");
        ArgumentNullException.ThrowIfNull(Sctp, "options.Sctp");
        ArgumentOutOfRangeException.ThrowIfLessThan(StreamReceiveCapacity, 1, "options.StreamReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(StreamReceiveCapacity, 65536, "options.StreamReceiveCapacity");
        if (CanonicalName is { } cname && (cname.Length is 0 or > 255 || cname.Any(c => c <= ' ' || c > '~')))
        {
            throw new ArgumentException("The CNAME must be 1-255 visible ASCII characters.", "options.CanonicalName");
        }

        UnknownSsrc.Validate();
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

/// <summary>The media a <see cref="WebRtcTransceiver"/> carries.</summary>
public enum WebRtcMediaKind
{
    /// <summary>Audio.</summary>
    Audio = 0
}

/// <summary>Describes a transceiver to add with <see cref="WebRtcPeerConnection.AddTransceiver"/>.</summary>
public sealed record WebRtcTransceiverInit
{
    /// <summary>Gets the direction this side wants. <see cref="SdpMediaDirection.SendRecv"/> by default.</summary>
    public SdpMediaDirection Direction { get; init; } = SdpMediaDirection.SendRecv;

    /// <summary>
    /// Gets the media stream id of <c>a=msid</c> (RFC 8830), or null for <c>-</c> (no stream). Written only with a track id.
    /// </summary>
    public string? StreamId { get; init; }

    /// <summary>
    /// Gets the track id of <c>a=msid</c>, or null for none; LiveKit matches a published track by it (the track's cid).
    /// </summary>
    public string? TrackId { get; init; }

    /// <summary>Gets the SSRC to send with, or null for a random one unique in the connection.</summary>
    public uint? LocalSsrc { get; init; }

    /// <summary>Gets the audio formats of this transceiver, or null for <see cref="WebRtcPeerConnectionOptions.Audio"/>.</summary>
    public SdpMediaOfferOptions? Audio { get; init; }
}

/// <summary>
/// The result of the latest completed offer/answer exchange for one transceiver: the local and remote m-lines, the
/// direction this side ended up with, and the header extensions and feedback both sides agreed on.
/// </summary>
public sealed class WebRtcTransceiverNegotiation
{
    internal WebRtcTransceiverNegotiation(
        ulong generation,
        WebRtcNegotiationRole localRole,
        SdpMediaSection localSection,
        SdpMediaSection remoteSection,
        SdpMediaDirection direction,
        int audioLevelExtensionId,
        int midExtensionId,
        bool nack,
        uint[] remoteSsrcs)
    {
        Generation = generation;
        LocalRole = localRole;
        LocalSection = localSection;
        RemoteSection = remoteSection;
        Direction = direction;
        AudioLevelExtensionId = audioLevelExtensionId;
        MidExtensionId = midExtensionId;
        Nack = nack;
        RemoteSsrcs = remoteSsrcs;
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

    /// <summary>Gets the agreed <c>ssrc-audio-level</c> identifier, or 0 when it was not negotiated.</summary>
    public int AudioLevelExtensionId { get; }

    /// <summary>Gets the agreed <c>sdes:mid</c> identifier, or 0 when it was not negotiated.</summary>
    public int MidExtensionId { get; }

    /// <summary>Gets a value indicating whether generic NACK was agreed for the sent audio.</summary>
    public bool Nack { get; }

    /// <summary>Gets the SSRCs the peer's m-line names (<c>a=ssrc</c>).</summary>
    public ReadOnlyMemory<uint> RemoteSsrcs { get; }

    /// <summary>Gets a value indicating whether this side receives.</summary>
    public bool CanReceive => Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly;

    /// <summary>Gets a value indicating whether this side sends.</summary>
    public bool CanSend => Direction is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;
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
/// The transceivers the offer's new audio m-lines created. Each is answered <see cref="SdpMediaDirection.Inactive"/>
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
    Closed = 12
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

    /// <summary>Gets a description of the event, or null.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// One m-line of a <see cref="WebRtcPeerConnection"/>: its media identifier, the direction this side wants and the one
/// negotiated, the SSRC it sends with, and the <see cref="WebRtcMediaStream"/> that carries its packets.
/// </summary>
public sealed class WebRtcTransceiver
{
    private readonly WebRtcPeerConnection owner;
    private SdpMediaDirection direction;

    internal WebRtcTransceiver(
        WebRtcPeerConnection owner,
        string mid,
        SdpMediaDirection direction,
        uint localSsrc,
        SdpMsid? msid,
        SdpMediaOfferOptions audio,
        bool remoteOffered,
        WebRtcMediaStream stream)
    {
        this.owner = owner;
        Mid = mid;
        this.direction = direction;
        LocalSsrc = localSsrc;
        Msid = msid;
        Audio = audio;
        IsRemoteOffered = remoteOffered;
        Stream = stream;
    }

    /// <summary>Gets the media identifier (<c>a=mid</c>). Mids this side allocates are never reused.</summary>
    public string Mid { get; }

    /// <summary>Gets the media kind.</summary>
    public WebRtcMediaKind Kind => WebRtcMediaKind.Audio;

    /// <summary>
    /// Gets or sets the direction this side wants. Setting it on a negotiated transceiver asks for a new negotiation
    /// (<see cref="WebRtcPeerConnectionEventKind.NegotiationNeeded"/>); on a transceiver a pending remote offer added, it
    /// decides how <see cref="WebRtcPeerConnection.CreateAnswerAsync"/> answers it.
    /// </summary>
    public SdpMediaDirection Direction
    {
        get => direction;
        set => owner.SetDirection(this, value);
    }

    /// <summary>Gets the negotiated direction from this side's point of view, or null before an exchange covered the transceiver.</summary>
    public SdpMediaDirection? CurrentDirection => Negotiation?.Direction;

    /// <summary>Gets the SSRC this side sends and reports with.</summary>
    public uint LocalSsrc { get; }

    /// <summary>Gets the <c>a=msid</c> stream and track, or null.</summary>
    public SdpMsid? Msid { get; }

    /// <summary>Gets the local audio formats.</summary>
    public SdpMediaOfferOptions Audio { get; }

    /// <summary>Gets a value indicating whether a remote offer created the transceiver.</summary>
    public bool IsRemoteOffered { get; }

    /// <summary>
    /// Gets a value indicating whether the pending remote offer's m-line for this transceiver can be accepted: its DTLS
    /// setup is usable and it shares a codec with <see cref="Audio"/>.
    /// </summary>
    public bool CanAccept { get; internal set; }

    /// <summary>Gets a value indicating whether the transceiver is stopped, by this side or the peer (a rejected m-line).</summary>
    public bool IsStopped { get; internal set; }

    /// <summary>Gets the latest negotiation, or null before an exchange covered the transceiver or after it was rejected.</summary>
    public WebRtcTransceiverNegotiation? Negotiation { get; internal set; }

    /// <summary>Gets the plaintext RTP/RTCP path of the transceiver.</summary>
    public WebRtcMediaStream Stream { get; }

    /// <summary>Stops the transceiver: its stream ends and its m-line is rejected from the next description on.</summary>
    public void Stop() => owner.StopTransceiver(this);

    internal void SetDirectionCore(SdpMediaDirection value) => direction = value;
}
