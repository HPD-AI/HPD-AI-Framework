using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.LiveKit;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>Who may subscribe to the tracks a call publishes.</summary>
public enum LiveKitTrackVisibility
{
    /// <summary>
    /// Each participant may subscribe only to the track of their own call, and every egress participant (a recorder) to
    /// every track, so room recordings contain this side. The default.
    /// </summary>
    Private,

    /// <summary>Every participant may subscribe to every track, for rooms whose observers should hear every conversation.</summary>
    Room
}

/// <summary>
/// Which participants of a room become calls: the kinds, and optionally a predicate. Agents, egress (recorders) and ingress
/// participants are not selected by default, so two agents in one room do not answer each other and recorders are not
/// callers.
/// </summary>
public sealed record LiveKitParticipantSelection
{
    /// <summary>Gets the participant kinds that become calls. <see cref="LiveKitParticipantKind.Standard"/> and <see cref="LiveKitParticipantKind.Sip"/> by default.</summary>
    public IReadOnlyList<LiveKitParticipantKind> Kinds { get; init; } = [LiveKitParticipantKind.Standard, LiveKitParticipantKind.Sip];

    /// <summary>
    /// Gets a predicate a participant of a selected kind must also pass, or null for none. It runs on the room's event loop
    /// whenever a participant appears or changes (until it becomes a call), so it must be fast, must not block, and must not
    /// call back into the room. A participant that does not pass yet, for example a SIP participant whose
    /// <c>sip.callStatus</c> is not <c>active</c>, becomes a call when a later change makes it pass.
    /// </summary>
    public Func<LiveKitParticipant, bool>? Predicate { get; init; }

    /// <summary>Gets whether <paramref name="participant"/> is selected.</summary>
    /// <param name="participant">The participant.</param>
    /// <returns>Whether the participant's kind is selected and the predicate, if any, passes.</returns>
    public bool Selects(LiveKitParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        bool kind = false;
        foreach (LiveKitParticipantKind selected in Kinds)
        {
            if (selected == participant.Kind)
            {
                kind = true;
                break;
            }
        }

        return kind && (Predicate is null || Predicate(participant));
    }

    internal void Validate(string name)
    {
        ArgumentNullException.ThrowIfNull(Kinds, name + ".Kinds");
        foreach (LiveKitParticipantKind kind in Kinds)
        {
            if (!Enum.IsDefined(kind))
            {
                throw new ArgumentOutOfRangeException(name + ".Kinds", kind, "A participant kind is not defined.");
            }
        }
    }
}

/// <summary>
/// Configures the calls of LiveKit rooms: the RTP media of each call (codecs, jitter buffer, scheduling), and the WebRTC peer
/// connection each room membership runs every call on (DTLS, ICE servers, relay policy, ports). A record, so ready-made
/// defaults can be adjusted with <c>with { ... }</c>.
/// </summary>
/// <remarks>
/// <para>
/// LiveKit's SFU forwards audio without transcoding, so calls publish Opus: <see cref="RtpCallOptions.Codecs"/> must
/// hold an Opus codec, and the room offers and accepts Opus only. Each call encodes its outbound audio as Opus at 48 kHz in
/// 20 ms packets, with in-band FEC, and with DTX when the server's answer allows it (<see cref="Dtx"/>).
/// </para>
/// <para>
/// <see cref="RtpCallOptions.BindAddress"/>, <see cref="RtpCallOptions.Ports"/> and
/// <see cref="RtpCallOptions.AdvertisedAddress"/> configure the room's peer connection, which carries every call of the
/// room. <see cref="RtpCallOptions.TelephoneEvents"/> is not used: LiveKit forwards no RFC 4733 events; DTMF with
/// phone participants travels as data packets (<see cref="LiveKitOptions.Data"/>).
/// </para>
/// </remarks>
public sealed record LiveKitCallOptions : RtpCallOptions
{
    /// <summary>
    /// Gets the DTLS-SRTP handshake of a room's peer connection for the DTLS role the negotiation decides. The provider is
    /// injected so this package carries no TLS implementation; <c>RealtimeMediaDefaults.LiveKit</c> supplies BouncyCastle.
    /// </summary>
    public required Func<DtlsRole, ISecureHandshake> Dtls { get; init; }

    /// <summary>Gets the DTLS certificate, or null for a fresh self-signed ECDSA P-256 certificate per room membership.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Gets the SRTP profiles, in preference order.</summary>
    public IReadOnlyList<SrtpProtectionProfile> SrtpProfiles { get; init; } =
        [SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80];

    /// <summary>
    /// Gets STUN and TURN servers used besides the ones the LiveKit server sends with each join (which come first):
    /// <c>stun:</c>, <c>turn:</c> over UDP or TCP, and <c>turns:</c> over TLS.
    /// </summary>
    public ReadOnlyMemory<IceServerOptions> IceServers { get; init; }

    /// <summary>
    /// Gets which local candidates are gathered and paired. <see cref="IceGatheringPolicy.RelayOnly"/> forces relaying through
    /// TURN; the room also relays when the LiveKit server asks for it (<c>force_relay</c>).
    /// </summary>
    public IceGatheringPolicy IcePolicy { get; init; } = IceGatheringPolicy.All;

    /// <summary>Gets how long gathering candidates from STUN and TURN servers may take. Five seconds by default.</summary>
    public TimeSpan GatheringTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets whether a room's peer connection also runs ICE over TCP (RFC 6544, active side). A LiveKit server listens for
    /// ICE over TCP on <c>rtc.tcp_port</c> (7881) and offers <c>tcp passive</c> candidates, so where outgoing UDP is blocked
    /// TCP still reaches it; UDP pairs win wherever UDP works. <see cref="IceTcpPolicy.Enabled"/> by default.
    /// </summary>
    public IceTcpPolicy IceTcp { get; init; } = IceTcpPolicy.Enabled;

    /// <summary>
    /// Gets how calls send and receive video (<see cref="Call.Video"/> and <see cref="Call.Screen"/>), or null, the default,
    /// which keeps rooms as audio: nothing of video or of a screen's sound is subscribed or published, and the token allows the
    /// microphone only.
    /// </summary>
    public RtpVideoOptions? Video { get; init; }

    /// <summary>
    /// Gets a value indicating whether a call's published track lets its subscribers use Opus DTX (discontinuous
    /// transmission: almost nothing is sent during silence). True by default; false declares <c>TF_NO_DTX</c>, and the
    /// encoder uses DTX only when the server's answer says <c>usedtx=1</c>.
    /// </summary>
    public bool Dtx { get; init; } = true;

    /// <summary>Checks every option up front.</summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    internal void Validate(string name)
    {
        ArgumentNullException.ThrowIfNull(Dtls, name + ".Dtls");
        ArgumentNullException.ThrowIfNull(Codecs, name + ".Codecs");
        ArgumentNullException.ThrowIfNull(SrtpProfiles, name + ".SrtpProfiles");
        ArgumentNullException.ThrowIfNull(BindAddress, name + ".BindAddress");
        if (SrtpProfiles.Count == 0)
        {
            throw new ArgumentException("At least one SRTP profile is required.", name + ".SrtpProfiles");
        }

        if (!Codecs.Any(LiveKitMedia.IsOpus))
        {
            throw new ArgumentException("LiveKit forwards audio without transcoding, so calls publish Opus: the codecs must include Opus.", name + ".Codecs");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(GatheringTimeout, TimeSpan.Zero, name + ".GatheringTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RtcpInterval, TimeSpan.Zero, name + ".RtcpInterval");
        ArgumentNullException.ThrowIfNull(Audio, name + ".Audio");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Audio.InboundFrameCapacity, name + ".Audio.InboundFrameCapacity");
        if (!Enum.IsDefined(IcePolicy))
        {
            throw new ArgumentOutOfRangeException(name + ".IcePolicy", IcePolicy, "The ICE policy is not defined.");
        }

        if (!Enum.IsDefined(IceTcp))
        {
            throw new ArgumentOutOfRangeException(name + ".IceTcp", IceTcp, "The ICE-TCP policy must be Enabled or Disabled.");
        }

        Video?.Validate();
        LiveKitCall.ValidateMedia(this);
    }
}

/// <summary>
/// Configures how the application joins LiveKit rooms (<see cref="LiveKitRooms"/>): the server, the credentials that mint
/// access tokens, this side's identity, the rooms joined at start, which participants become calls, and the calls' media.
/// A record, so ready-made settings can be adjusted with <c>with { ... }</c>. <see cref="ToString"/> never prints the API
/// secret.
/// </summary>
public sealed record LiveKitOptions
{
    /// <summary>The default <see cref="RouteName"/>.</summary>
    public const string DefaultRouteName = "livekit";

    /// <summary>The default <see cref="IdentityPrefix"/>.</summary>
    public const string DefaultIdentityPrefix = "hpd-agent";

    /// <summary>Gets the LiveKit server URL: <c>wss</c>, <c>ws</c>, <c>https</c> or <c>http</c>, optionally with a path prefix.</summary>
    public required Uri Url { get; init; }

    /// <summary>
    /// Gets the API key that signs access tokens, or null when every join supplies its own token
    /// (<see cref="LiveKitJoinOptions.Token"/>). Rooms joined at start (<see cref="Rooms"/>) need it.
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>Gets the API secret that signs access tokens, or null with <see cref="ApiKey"/>. A secret: never logged.</summary>
    public string? ApiSecret { get; init; }

    /// <summary>Gets the route name of the calls (<see cref="Call.Route"/>), in logs, metrics and health checks. <c>livekit</c> by default.</summary>
    public string RouteName { get; init; } = DefaultRouteName;

    /// <summary>
    /// Gets a fixed participant identity for every membership, or null for a new identity per membership:
    /// <see cref="IdentityPrefix"/> followed by eight random hex digits, so a second instance of the application joining the
    /// same room never evicts the first.
    /// </summary>
    public string? Identity { get; init; }

    /// <summary>Gets the prefix of generated identities. <c>hpd-agent</c> by default.</summary>
    public string IdentityPrefix { get; init; } = DefaultIdentityPrefix;

    /// <summary>Gets this side's display name in rooms, or null for none.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// Gets the participant kind minted tokens declare: <see cref="LiveKitParticipantKind.Agent"/> (the default) or
    /// <see cref="LiveKitParticipantKind.Standard"/>.
    /// </summary>
    public LiveKitParticipantKind Kind { get; init; } = LiveKitParticipantKind.Agent;

    /// <summary>Gets the participant metadata minted tokens carry, or null.</summary>
    public string? Metadata { get; init; }

    /// <summary>Gets the participant attributes minted tokens carry, or null.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    /// <summary>
    /// Gets the rooms joined when <see cref="LiveKitRooms.StartAsync"/> runs. Each is joined concurrently; a room that fails to
    /// join, or whose membership ends other than by leaving, is joined again with a back-off until the rooms stop.
    /// </summary>
    public IReadOnlyList<string> Rooms { get; init; } = [];

    /// <summary>Gets which participants become calls. Standard and SIP participants by default.</summary>
    public LiveKitParticipantSelection Participants { get; init; } = new();

    /// <summary>Gets who may subscribe to the tracks each call publishes. <see cref="LiveKitTrackVisibility.Private"/> by default.</summary>
    public LiveKitTrackVisibility TrackVisibility { get; init; } = LiveKitTrackVisibility.Private;

    /// <summary>
    /// Gets a value indicating whether a room joined at start (<see cref="Rooms"/>) is left when its last call ends. False by
    /// default; rooms joined on demand default to true (<see cref="LiveKitJoinOptions.LeaveWhenEmpty"/>).
    /// </summary>
    public bool LeaveWhenEmpty { get; init; }

    /// <summary>
    /// Gets a value indicating whether rooms carry LiveKit data (SCTP data channels): data messages
    /// (<see cref="LiveKitCall.SendDataAsync"/>, <see cref="LiveKitRoom.SendDataAsync"/>), chat messages and
    /// transcriptions, and DTMF with phone participants, which LiveKit SIP carries only as data packets. True by default;
    /// <see cref="LiveKitJoinOptions.Data"/> overrides it per room. Off, phone participants' calls cannot send or receive
    /// DTMF, and the rooms log a warning when they start while dialing is configured (<see cref="Sip"/>).
    /// </summary>
    public bool Data { get; init; } = true;

    /// <summary>
    /// Gets how long a room may take to recover a lost session (resume and rejoin attempts) before its membership ends and
    /// its calls fail with <see cref="HPD.Calls.CallFailure.ConnectionLost"/>; also how long a room may fail to
    /// join (or stay unrecovered) before the health check reports it unhealthy. One minute by default.
    /// </summary>
    public TimeSpan ReconnectTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets the lifetime of minted access tokens. Six hours by default.</summary>
    public TimeSpan TokenTimeToLive { get; init; } = LiveKitTokenOptions.DefaultTimeToLive;

    /// <summary>Gets how long connecting and the server's join response may take together. Ten seconds by default.</summary>
    public TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets how long publishing a call's track may wait for the server. Ten seconds by default.</summary>
    public TimeSpan PublishTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets a value indicating whether a SIP participant's phone leg is hung up when its call ends on this side (the handler
    /// returns, the call is hung up, fails here, or the host stops): the participant is removed from the room through the
    /// server API (<c>RemoveParticipant</c>). True by default. It needs <see cref="ApiKey"/> and <see cref="ApiSecret"/>;
    /// without them the phone leg stays in the room, and the rooms log a warning when they start (event 5551). A participant
    /// that left on its own, or whose call was transferred, is not removed.
    /// </summary>
    public bool RemoveSipOnHangUp { get; init; } = true;

    /// <summary>
    /// Gets how this route places phone calls through LiveKit SIP (<see cref="LiveKitDialer"/>), or null when it places none.
    /// Dialing needs <see cref="ApiKey"/> and <see cref="ApiSecret"/>.
    /// </summary>
    public LiveKitSipOptions? Sip { get; init; }

    /// <summary>Gets the calls' media and the rooms' peer connection settings; <c>RealtimeMediaDefaults.LiveKit</c> supplies them.</summary>
    public required LiveKitCallOptions Calls { get; init; }

    /// <summary>Gets a callback that adjusts the signal WebSocket's options (proxy, client certificates, certificate validation), or null.</summary>
    public Action<ClientWebSocketOptions>? ConfigureWebSocket { get; init; }

    /// <summary>Gets the clock behind token lifetimes, retries and timeouts. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the logger factory, or null for none: rooms and calls log under <c>HPD.Calls.LiveKit.LiveKitRoom</c> (events
    /// 5500-5599), the room client under <c>HPD.Media.LiveKit</c> categories (5400-5499), the peer connection and the calls'
    /// RTP sessions under theirs. Tokens and the API secret are never logged; identities are.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the meter factory, or null for the process-wide <c>HPD.RealtimeMedia</c> meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    /// <summary>Checks every option.</summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Url, "options.Url");
        if (!Url.IsAbsoluteUri || Url.Scheme.ToLowerInvariant() is not ("wss" or "ws" or "https" or "http"))
        {
            throw new ArgumentException("The URL must be an absolute wss, ws, https or http URL.", "options.Url");
        }

        if (string.IsNullOrWhiteSpace(ApiKey) != string.IsNullOrWhiteSpace(ApiSecret))
        {
            throw new ArgumentException("Set both the API key and the API secret, or neither (every join then supplies a token).", string.IsNullOrWhiteSpace(ApiKey) ? "options.ApiKey" : "options.ApiSecret");
        }

        if (string.IsNullOrWhiteSpace(RouteName))
        {
            throw new ArgumentException("The route name must not be empty.", "options.RouteName");
        }

        if (Identity is not null && string.IsNullOrWhiteSpace(Identity))
        {
            throw new ArgumentException("The identity must not be empty; leave it null for a generated one.", "options.Identity");
        }

        if (string.IsNullOrWhiteSpace(IdentityPrefix))
        {
            throw new ArgumentException("The identity prefix must not be empty.", "options.IdentityPrefix");
        }

        if (Kind is not (LiveKitParticipantKind.Agent or LiveKitParticipantKind.Standard))
        {
            throw new ArgumentOutOfRangeException("options.Kind", Kind, "This side joins as an Agent or a Standard participant.");
        }

        ArgumentNullException.ThrowIfNull(Rooms, "options.Rooms");
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Rooms.Count; i++)
        {
            string? room = Rooms[i];
            if (string.IsNullOrWhiteSpace(room))
            {
                throw new ArgumentException($"Room {i} has no name.", "options.Rooms");
            }

            if (!names.Add(room))
            {
                throw new ArgumentException($"The room '{room}' is listed twice.", "options.Rooms");
            }
        }

        if (Rooms.Count > 0 && string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new ArgumentException("Rooms joined at start need the API key and secret to mint their tokens.", "options.ApiKey");
        }

        ArgumentNullException.ThrowIfNull(Participants, "options.Participants");
        Participants.Validate("options.Participants");
        if (!Enum.IsDefined(TrackVisibility))
        {
            throw new ArgumentOutOfRangeException("options.TrackVisibility", TrackVisibility, "The track visibility is not defined.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ReconnectTimeout, TimeSpan.Zero, "options.ReconnectTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(TokenTimeToLive, TimeSpan.Zero, "options.TokenTimeToLive");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(JoinTimeout, TimeSpan.Zero, "options.JoinTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PublishTimeout, TimeSpan.Zero, "options.PublishTimeout");
        ArgumentNullException.ThrowIfNull(Calls, "options.Calls");
        Calls.Validate("options.Calls");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        if (Sip is { } sip)
        {
            sip.Validate("options.Sip");
            if (string.IsNullOrWhiteSpace(ApiKey))
            {
                throw new ArgumentException("Dialing through LiveKit SIP (Sip.TrunkId) needs the API key and secret: the calls are placed through the server API.", "options.ApiKey");
            }
        }
    }

    /// <summary>Gets a value indicating whether the API key and secret are set, so the server API can be used.</summary>
    internal bool HasCredentials => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Url = ").Append(Url)
            .Append(", ApiKey = ").Append(ApiKey)
            .Append(", ApiSecret = ").Append(ApiSecret is null ? "(none)" : "(hidden)")
            .Append(", RouteName = ").Append(RouteName)
            .Append(", Identity = ").Append(Identity ?? IdentityPrefix + "-…")
            .Append(", Kind = ").Append(Kind)
            .Append(", Rooms = [").Append(string.Join(", ", Rooms)).Append(']')
            .Append(", TrackVisibility = ").Append(TrackVisibility)
            .Append(", Data = ").Append(Data)
            .Append(", RemoveSipOnHangUp = ").Append(RemoveSipOnHangUp)
            .Append(", Sip = ").Append(Sip);
        return true;
    }
}

/// <summary>
/// Configures how a LiveKit route places phone calls (<see cref="LiveKitDialer"/>): through which LiveKit SIP outbound trunk,
/// from which number, how long a call may ring, and the rooms the calls are placed into. A record, so ready-made settings can
/// be adjusted with <c>with { ... }</c>.
/// </summary>
public sealed record LiveKitSipOptions
{
    /// <summary>The default <see cref="DialRoomPrefix"/>.</summary>
    public const string DefaultDialRoomPrefix = "hpd-call";

    /// <summary>Gets the id of the LiveKit SIP outbound trunk calls are placed through (<c>ST_…</c>).</summary>
    public required string TrunkId { get; init; }

    /// <summary>
    /// Gets the caller number to present, or null for the trunk's number; <see cref="CallDialRequest.From"/> overrides
    /// it per call.
    /// </summary>
    public string? From { get; init; }

    /// <summary>
    /// Gets how long a call may ring before it fails with <see cref="CallFailure.NoAnswer"/>; 60 seconds by default
    /// (as SIP endpoints). <see cref="CallDialRequest.RingingTimeout"/> overrides it per call. Transfers wait as long
    /// for their target to answer.
    /// </summary>
    public TimeSpan RingingTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets the prefix of the rooms calls are placed into when the dial request names none (<c>livekit.room</c>): each call
    /// gets its own room, <c>{prefix}-{call id}</c>. <c>hpd-call</c> by default.
    /// </summary>
    public string DialRoomPrefix { get; init; } = DefaultDialRoomPrefix;

    /// <summary>
    /// Gets how long a room the dialer creates stays open when nobody joins it (<c>empty_timeout</c>), so a room is not left
    /// behind when this side fails to join it. One minute by default.
    /// </summary>
    public TimeSpan DialRoomEmptyTimeout { get; init; } = TimeSpan.FromMinutes(1);

    internal void Validate(string name)
    {
        if (string.IsNullOrWhiteSpace(TrunkId))
        {
            throw new ArgumentException("The SIP trunk id must not be empty.", name + ".TrunkId");
        }

        if (From is not null && string.IsNullOrWhiteSpace(From))
        {
            throw new ArgumentException("The caller number must not be empty; leave it null for the trunk's number.", name + ".From");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RingingTimeout, TimeSpan.Zero, name + ".RingingTimeout");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RingingTimeout, TimeSpan.FromMinutes(10), name + ".RingingTimeout");
        if (string.IsNullOrWhiteSpace(DialRoomPrefix))
        {
            throw new ArgumentException("The dial room prefix must not be empty.", name + ".DialRoomPrefix");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(DialRoomEmptyTimeout, TimeSpan.FromSeconds(1), name + ".DialRoomEmptyTimeout");
    }
}

/// <summary>
/// Configures one room joined on demand with <see cref="ILiveKitRooms.JoinAsync"/>. Every value left null comes from
/// <see cref="LiveKitOptions"/>. <see cref="ToString"/> never prints the token.
/// </summary>
public sealed record LiveKitJoinOptions
{
    /// <summary>Gets an access token to join with instead of minting one; it must name the room. A secret: never logged.</summary>
    public string? Token { get; init; }

    /// <summary>Gets the identity to mint the token for, or null for <see cref="LiveKitOptions.Identity"/> or a generated one.</summary>
    public string? Identity { get; init; }

    /// <summary>Gets the display name to mint the token with, or null for <see cref="LiveKitOptions.Name"/>.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the attributes to mint the token with, or null for <see cref="LiveKitOptions.Attributes"/>.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    /// <summary>Gets the metadata to mint the token with, or null for <see cref="LiveKitOptions.Metadata"/>.</summary>
    public string? Metadata { get; init; }

    /// <summary>Gets which participants become calls, or null for <see cref="LiveKitOptions.Participants"/>.</summary>
    public LiveKitParticipantSelection? Participants { get; init; }

    /// <summary>Gets who may subscribe to the calls' tracks, or null for <see cref="LiveKitOptions.TrackVisibility"/>.</summary>
    public LiveKitTrackVisibility? TrackVisibility { get; init; }

    /// <summary>Gets a value indicating whether the room is left when its last call ends, or null for true (the default for rooms joined on demand).</summary>
    public bool? LeaveWhenEmpty { get; init; }

    /// <summary>Gets a value indicating whether the room carries LiveKit data (and DTMF with phone participants), or null for <see cref="LiveKitOptions.Data"/>.</summary>
    public bool? Data { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Token = ").Append(Token is null ? "(minted)" : "(hidden)")
            .Append(", Identity = ").Append(Identity)
            .Append(", TrackVisibility = ").Append(TrackVisibility)
            .Append(", LeaveWhenEmpty = ").Append(LeaveWhenEmpty)
            .Append(", Data = ").Append(Data);
        return true;
    }
}
