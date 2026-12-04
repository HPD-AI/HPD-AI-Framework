#nullable enable

namespace HPD.RealtimeMedia.Hosting;

// The settings types mirror the configuration schema, with text and lists only (see SipSettings): they exist for
// binding, carry no behavior, and are mapped to LiveKitOptions with errors that name the configuration key.

/// <summary>
/// The configuration of a LiveKit route (<c>AddLiveKit(configuration.GetSection("LiveKit"))</c>). Durations are written
/// <c>hh:mm:ss</c>; enumerations are names, in any case. <c>ApiSecret</c> is a secret: keep it in the environment or a
/// secret store (<c>LiveKit__ApiSecret</c>); it is never logged.
/// </summary>
public sealed class LiveKitSettings
{
    /// <summary>Gets or sets the server URL: <c>wss</c>, <c>ws</c>, <c>https</c> or <c>http</c>. Required.</summary>
    public string? Url { get; set; }

    /// <summary>Gets or sets the API key that signs access tokens; required with <see cref="Rooms"/>.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Gets or sets the API secret that signs access tokens. A secret.</summary>
    public string? ApiSecret { get; set; }

    /// <summary>Gets or sets the route name of the calls, in logs, metrics and health checks. Default <c>livekit</c>.</summary>
    public string? RouteName { get; set; }

    /// <summary>Gets or sets a fixed participant identity, or leave it unset for a new one per membership.</summary>
    public string? Identity { get; set; }

    /// <summary>Gets or sets the prefix of generated identities. Default <c>hpd-agent</c>.</summary>
    public string? IdentityPrefix { get; set; }

    /// <summary>Gets or sets this side's display name in rooms.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the participant kind of this side: <c>Agent</c> (default) or <c>Standard</c>.</summary>
    public string? Kind { get; set; }

    /// <summary>Gets or sets the rooms joined at start.</summary>
    public List<string> Rooms { get; set; } = [];

    /// <summary>Gets or sets which participants become calls.</summary>
    public LiveKitParticipantsSettings? Participants { get; set; }

    /// <summary>Gets or sets who may subscribe to the calls' tracks: <c>Private</c> (default) or <c>Room</c>.</summary>
    public string? TrackVisibility { get; set; }

    /// <summary>Gets or sets whether a configured room is left when its last call ends. Default false.</summary>
    public string? LeaveWhenEmpty { get; set; }

    /// <summary>Gets or sets how long a room may stay unjoined before its health check is unhealthy. Default 00:01:00.</summary>
    public string? ReconnectTimeout { get; set; }

    /// <summary>Gets or sets the lifetime of minted access tokens. Default 06:00:00.</summary>
    public string? TokenTimeToLive { get; set; }

    /// <summary>
    /// Gets or sets whether rooms carry LiveKit data (SCTP data channels): data messages, chat, transcriptions, and DTMF with
    /// phone participants. Default true; off, phone calls have no DTMF.
    /// </summary>
    public string? Data { get; set; }

    /// <summary>Gets or sets the calls' audio.</summary>
    public LiveKitAudioSettings? Audio { get; set; }

    /// <summary>Gets or sets the network of the rooms' peer connections.</summary>
    public LiveKitNetworkSettings? Network { get; set; }

    /// <summary>Gets or sets phone calls through LiveKit SIP: dialing (with <c>TrunkId</c>) and hanging up phone participants.</summary>
    public LiveKitSipSettings? Sip { get; set; }
}

/// <summary>Phone calls through LiveKit SIP on a LiveKit route.</summary>
public sealed class LiveKitSipSettings
{
    /// <summary>
    /// Gets or sets the id of the LiveKit SIP outbound trunk calls are placed through (<c>ST_…</c>). The route dials only
    /// with it; dialing needs <c>ApiKey</c> and <c>ApiSecret</c>.
    /// </summary>
    public string? TrunkId { get; set; }

    /// <summary>Gets or sets the caller number to present. Default: the trunk's number.</summary>
    public string? From { get; set; }

    /// <summary>Gets or sets how long a call (or a transfer target) may ring. Default 00:01:00, at most 00:10:00.</summary>
    public string? RingingTimeout { get; set; }

    /// <summary>Gets or sets the prefix of the room each dialed call gets, <c>{prefix}-{call id}</c>. Default <c>hpd-call</c>.</summary>
    public string? DialRoomPrefix { get; set; }

    /// <summary>
    /// Gets or sets whether a phone participant's leg is hung up (the participant removed from the room) when its call ends
    /// on this side. Default true; it needs <c>ApiKey</c> and <c>ApiSecret</c>.
    /// </summary>
    public string? RemoveOnHangUp { get; set; }
}

/// <summary>Which participants of a LiveKit room become calls.</summary>
public sealed class LiveKitParticipantsSettings
{
    /// <summary>
    /// Gets or sets the participant kinds that become calls: <c>Standard</c>, <c>Sip</c>, <c>Agent</c>, <c>Egress</c>,
    /// <c>Ingress</c>, <c>Connector</c>, <c>Bridge</c>. Default <c>Standard</c> and <c>Sip</c>.
    /// </summary>
    public List<string> Kinds { get; set; } = [];
}

/// <summary>The audio of LiveKit calls.</summary>
public sealed class LiveKitAudioSettings
{
    /// <summary>Gets or sets whether subscribers may use Opus DTX on the calls' tracks. Default true.</summary>
    public string? Dtx { get; set; }

    /// <summary>Gets or sets the Opus encoder bitrate in bits per second, 6000 to 510000. Default 32000.</summary>
    public string? Bitrate { get; set; }
}

/// <summary>The network of the peer connections LiveKit rooms run on.</summary>
public sealed class LiveKitNetworkSettings
{
    /// <summary>Gets or sets whether only relay (TURN) candidates are used. Default false; the server can also ask for it.</summary>
    public string? ForceRelay { get; set; }

    /// <summary>Gets or sets STUN and TURN servers used besides the ones the LiveKit server sends.</summary>
    public List<LiveKitIceServerSettings> IceServers { get; set; } = [];

    /// <summary>Gets or sets the UDP port range of the peer connections, such as <c>50000-50100</c>.</summary>
    public string? Ports { get; set; }

    /// <summary>Gets or sets the local address the peer connections bind. Default <c>0.0.0.0</c>.</summary>
    public string? BindAddress { get; set; }

    /// <summary>Gets or sets the public address host candidates advertise.</summary>
    public string? AdvertisedAddress { get; set; }

    /// <summary>Gets or sets how long gathering candidates may take. Default 00:00:05.</summary>
    public string? GatheringTimeout { get; set; }

    /// <summary>
    /// Gets or sets whether the peer connections also run ICE over TCP to the server's <c>tcp passive</c> candidates, for
    /// networks that block outgoing UDP: <c>Enabled</c> (default) or <c>Disabled</c>.
    /// </summary>
    public string? IceTcp { get; set; }
}

/// <summary>A STUN or TURN server.</summary>
public sealed class LiveKitIceServerSettings
{
    /// <summary>Gets or sets the server URL: <c>stun:host[:port]</c>, <c>turn:host[:port][?transport=udp|tcp]</c>, or <c>turns:host[:port]</c>.</summary>
    public string? Url { get; set; }

    /// <summary>Gets or sets the TURN user name.</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets the TURN credential. A secret.</summary>
    public string? Credential { get; set; }
}
