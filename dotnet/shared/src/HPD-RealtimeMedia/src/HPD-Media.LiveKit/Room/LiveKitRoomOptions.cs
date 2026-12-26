using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Text;
using HPD.Media.Sctp;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;

namespace HPD.Media.LiveKit;

/// <summary>
/// Configures a <see cref="LiveKitRoomConnection"/>. A record, so ready-made settings can be adjusted with
/// <c>with { ... }</c>; every value is checked when the connection starts. <see cref="ToString"/> never prints the token.
/// </summary>
public sealed record LiveKitRoomOptions
{
    /// <summary>Gets the LiveKit server URL: <c>wss</c>, <c>ws</c>, <c>https</c> or <c>http</c>, optionally with a path prefix.</summary>
    public required Uri Url { get; init; }

    /// <summary>
    /// Gets the access token: it names the room and the identity and grants the join (<see cref="LiveKitAccessToken"/>
    /// mints one). Sent as <c>Authorization: Bearer</c>, never in the URL.
    /// </summary>
    public required string Token { get; init; }

    /// <summary>
    /// Gets the peer connection settings: DTLS and SRTP providers, audio formats (publish Opus), bind address, ports. The
    /// connection adds the server's ICE servers (from the join response) before the configured ones, and gathers relay
    /// candidates only when the server sets <c>force_relay</c> or <see cref="WebRtcPeerConnectionOptions.IcePolicy"/> is
    /// <see cref="IceGatheringPolicy.RelayOnly"/>. <see cref="WebRtcPeerConnectionOptions.EnableDataChannelSection"/> is set
    /// from <see cref="Data"/>, <see cref="WebRtcPeerConnectionOptions.Sctp"/> from <see cref="Sctp"/>, and
    /// <see cref="WebRtcPeerConnectionOptions.IceTcp"/> from <see cref="IceTcp"/>.
    /// </summary>
    public required WebRtcPeerConnectionOptions PeerConnection { get; init; }

    /// <summary>
    /// Gets whether the peer connection also runs ICE over TCP (RFC 6544, active side), which replaces
    /// <see cref="WebRtcPeerConnectionOptions.IceTcp"/>. A LiveKit server listens for ICE over TCP on <c>rtc.tcp_port</c>
    /// (7881) and offers <c>tcp passive</c> candidates, and its TURN is off by default, so where outgoing UDP is blocked TCP
    /// is the only path; UDP pairs still win wherever UDP works. <see cref="IceTcpPolicy.Enabled"/> by default.
    /// </summary>
    public IceTcpPolicy IceTcp { get; init; } = IceTcpPolicy.Enabled;

    /// <summary>Gets the participant metadata to join with, or null.</summary>
    public string? Metadata { get; init; }

    /// <summary>Gets the participant attributes to join with (needs <c>canUpdateOwnMetadata</c>), or null.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    /// <summary>
    /// Gets which remote tracks this side subscribes to: nothing by default. <see cref="LiveKitRoomConnection.SetSubscriptionsAsync"/>
    /// replaces it, and <see cref="LiveKitRoomConnection.RefreshSubscriptionsAsync"/> applies a selection that changed.
    /// Subscribing video needs video codecs in <see cref="PeerConnection"/>.
    /// </summary>
    public LiveKitSubscriptions Subscriptions { get; init; } = new();

    /// <summary>
    /// Gets a value indicating whether the membership carries LiveKit data: the first offer has the data channel section
    /// (<c>m=application … webrtc-datachannel</c>), an SCTP association runs over DTLS once media connects, and the
    /// negotiated channels <c>_reliable</c> (stream 100, ordered) and <c>_lossy</c> (stream 101, unordered, no
    /// retransmissions) open on it, as LiveKit's protocol 18 expects (no DCEP). Data messages, chat messages, transcriptions
    /// and the <c>sip_dtmf</c> packets of phone participants travel on them
    /// (<see cref="LiveKitRoomConnection.SendDataAsync"/>, <see cref="LiveKitDataReceivedEvent"/>). True by default; off,
    /// the first offer carries one receive-only audio m-line instead and the membership has no data.
    /// </summary>
    public bool Data { get; init; } = true;

    /// <summary>
    /// Gets the SCTP settings of the data channel association, which replace <see cref="WebRtcPeerConnectionOptions.Sctp"/>.
    /// By default the retransmission timeouts of WebRTC's own SCTP stack (initial 500 ms, minimum 400 ms, maximum 60 s)
    /// rather than RFC 9260's one second: data on a LiveKit room is interactive (DTMF, chat, application messages), the
    /// SFU's SCTP acknowledges within its 200 ms delayed acknowledgement, and a lost message is then resent after
    /// 400 ms rather than a second. The connection sets the ports, sizes, clock, logger and meters.
    /// </summary>
    public SctpAssociationOptions Sctp { get; init; } = DefaultSctp;

    /// <summary>
    /// Gets how many received data messages (with chat messages, transcriptions and DTMF packets) may wait for
    /// <see cref="LiveKitRoomConnection.ReadEventsAsync"/>. At the limit the connection stops reading its data channels: the
    /// reliable channel's receive window closes, so the server holds further messages until the reader catches up, and the
    /// lossy channel drops its oldest unread message (counted in <c>hpd.livekit.data.dropped</c>). 256 by default.
    /// </summary>
    public int DataReceiveCapacity { get; init; } = 256;

    /// <summary>Gets how long connecting and the join response may take together. Ten seconds by default.</summary>
    public TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets how long a publish waits for the server's track published response and the answer that negotiates its m-line. Ten seconds by default.</summary>
    public TimeSpan PublishTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long the peer connection may stay disconnected (ICE consent failing) before the session is resumed with an
    /// ICE restart. Two seconds by default. A peer connection that fails outright is replaced by a full rejoin at once.
    /// Data channels the server closed wait as long before the rejoin, so that a leave request on its way ends the membership.
    /// </summary>
    public TimeSpan ResumeAfter { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets how long a lost session may take to recover (resume or rejoin attempts, backing off 0, 0.3, 1.2, 2.7 and 4.8
    /// seconds, then every 7 seconds, each with ±20 % jitter) before the membership ends with
    /// <see cref="LiveKitRoomDisconnectKind.ReconnectFailed"/>. One minute by default.
    /// </summary>
    public TimeSpan ReconnectTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets the largest signal message accepted; a larger one closes the connection. 1 MiB by default.</summary>
    public int MaxSignalMessageBytes { get; init; } = 1 << 20;

    /// <summary>
    /// Gets how many events wait for <see cref="LiveKitRoomConnection.ReadEventsAsync"/>. When full, further events are
    /// dropped and counted (<see cref="LiveKitRoomConnection.DroppedEvents"/>); the snapshots stay current. 1024 by default.
    /// </summary>
    public int EventCapacity { get; init; } = 1024;

    /// <summary>Gets a callback that adjusts the signal WebSocket's options (proxy, client certificates, certificate validation), or null.</summary>
    public Action<ClientWebSocketOptions>? ConfigureWebSocket { get; init; }

    /// <summary>Gets the clock behind the timeouts, the keepalive and the reconnect back-off. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the logger factory (events 5400-5499), or null for none. The peer connection logs through its own options.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// Gets the meter factory for <c>hpd.livekit.rooms</c>, <c>hpd.livekit.reconnects</c> and <c>hpd.livekit.signal.rtt</c>,
    /// or null for the process-wide meter.
    /// </summary>
    public IMeterFactory? MeterFactory { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Url, "options.Url");
        if (!Url.IsAbsoluteUri || Url.Scheme.ToLowerInvariant() is not ("wss" or "ws" or "https" or "http"))
        {
            throw new ArgumentException("The URL must be an absolute wss, ws, https or http URL.", "options.Url");
        }

        if (string.IsNullOrWhiteSpace(Token))
        {
            throw new ArgumentException("A token is required.", "options.Token");
        }

        ArgumentNullException.ThrowIfNull(PeerConnection, "options.PeerConnection");
        ArgumentNullException.ThrowIfNull(Subscriptions, "options.Subscriptions");
        Subscriptions.Validate(PeerConnection.Codecs, "options.Subscriptions");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(JoinTimeout, TimeSpan.Zero, "options.JoinTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PublishTimeout, TimeSpan.Zero, "options.PublishTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ResumeAfter, TimeSpan.Zero, "options.ResumeAfter");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ReconnectTimeout, TimeSpan.Zero, "options.ReconnectTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSignalMessageBytes, 1024, "options.MaxSignalMessageBytes");
        ArgumentOutOfRangeException.ThrowIfLessThan(EventCapacity, 1, "options.EventCapacity");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EventCapacity, 1 << 20, "options.EventCapacity");
        ArgumentNullException.ThrowIfNull(Sctp, "options.Sctp");
        ArgumentOutOfRangeException.ThrowIfLessThan(DataReceiveCapacity, 1, "options.DataReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DataReceiveCapacity, 65536, "options.DataReceiveCapacity");
        if (!Enum.IsDefined(IceTcp))
        {
            throw new ArgumentOutOfRangeException("options.IceTcp", IceTcp, "The ICE-TCP policy must be Enabled or Disabled.");
        }
    }

    /// <summary>
    /// The default <see cref="Sctp"/>: the retransmission timeouts of the SCTP stack in browsers (initial 500 ms, minimum
    /// 400 ms, maximum 60 s), so a room's data channels recover from loss as a browser client's do.
    /// </summary>
    /// <remarks>
    /// Verified 2026-12-04 against libwebrtc's dcsctp, <c>net/dcsctp/public/dcsctp_options.h</c> on main
    /// (https://webrtc.googlesource.com/src/+/refs/heads/main/net/dcsctp/public/dcsctp_options.h):
    /// <c>rto_initial = DurationMs(500)</c>, <c>rto_min = DurationMs(400)</c>, <c>rto_max = DurationMs(60'000)</c>.
    /// The server's side, pion/sctp v1.12.1 (the version livekit-server v1.14.1 pins in go.mod), keeps RFC 9260's values
    /// (https://github.com/pion/sctp/blob/v1.12.1/rtx_timer.go): <c>rtoInitial = 1.0 * 1000</c>, <c>rtoMin = 1.0 * 1000</c>,
    /// <c>defaultRTOMax = 60.0 * 1000</c> ms. Each side's timer governs only its own retransmissions, so this side takes
    /// the browsers' values: it is a WebRTC client like them, and the lower minimum shortens recovery after a loss on a
    /// low-latency path, while staying above the 200 ms delayed acknowledgement of both stacks (dcsctp
    /// <c>delayed_ack_max_timeout = DurationMs(200)</c>; pion/sctp v1.12.1 <c>ack_timer.go</c>
    /// <c>ackInterval = 200 * time.Millisecond</c>).
    /// </remarks>
    internal static SctpAssociationOptions DefaultSctp { get; } = new()
    {
        RtoInitial = TimeSpan.FromMilliseconds(500),
        RtoMin = TimeSpan.FromMilliseconds(400),
        RtoMax = TimeSpan.FromSeconds(60)
    };

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Url = ").Append(Url).Append(", Token = (hidden), Data = ").Append(Data);
        return true;
    }
}

/// <summary>Which remote tracks a <see cref="LiveKitRoomConnection"/> subscribes to, audio and video each on its own.</summary>
public sealed record LiveKitSubscriptions
{
    /// <summary>Gets the audio tracks subscribed, or null for none.</summary>
    public LiveKitTrackSubscription? Audio { get; init; }

    /// <summary>Gets the camera and screen share tracks subscribed, or null for none.</summary>
    public LiveKitTrackSubscription? Video { get; init; }

    internal void Validate(RtpCodecCapabilities codecs, string name)
    {
        Audio?.Validate(name + ".Audio", video: false);
        Video?.Validate(name + ".Video", video: true);
        if (Video is not null && (codecs.Video?.Count ?? 0) == 0)
        {
            throw new ArgumentException("Subscribing video needs video codecs in the peer connection's options.", name + ".Video");
        }
    }
}

/// <summary>
/// The tracks of one media type this side subscribes to: those of selected participants, of a subscribed source, that are not
/// end-to-end encrypted.
/// </summary>
public sealed record LiveKitTrackSubscription
{
    private static readonly LiveKitTrackSource[] AudioSources = [LiveKitTrackSource.Microphone];
    private static readonly LiveKitTrackSource[] VideoSources = [LiveKitTrackSource.Camera, LiveKitTrackSource.ScreenShare];

    /// <summary>
    /// Gets which participants' tracks are subscribed. Called for every participant change, in order; it must be fast, must
    /// not block, and must not call back into the connection.
    /// </summary>
    public required Func<LiveKitParticipantInfo, bool> Participants { get; init; }

    /// <summary>
    /// Gets the sources subscribed, or null for the default: the microphone for audio, the camera and the screen share for
    /// video.
    /// </summary>
    public IReadOnlyList<LiveKitTrackSource>? Sources { get; init; }

    /// <summary>Gets how many of a selected participant's tracks are subscribed. Every track by default.</summary>
    public LiveKitTrackSelection Selection { get; init; } = LiveKitTrackSelection.EveryTrack;

    internal bool Takes(LiveKitTrackSource source, bool video)
    {
        IReadOnlyList<LiveKitTrackSource> sources = Sources ?? (video ? VideoSources : AudioSources);
        for (int i = 0; i < sources.Count; i++)
        {
            if (sources[i] == source)
            {
                return true;
            }
        }

        return false;
    }

    internal void Validate(string name, bool video)
    {
        ArgumentNullException.ThrowIfNull(Participants, name + ".Participants");
        if (!Enum.IsDefined(Selection))
        {
            throw new ArgumentOutOfRangeException(name + ".Selection", Selection, "The track selection is not defined.");
        }
    }
}

/// <summary>How many of a selected participant's tracks of one media type a <see cref="LiveKitRoomConnection"/> subscribes to.</summary>
public enum LiveKitTrackSelection
{
    /// <summary>Every track of a subscribed source (a participant that publishes several, such as an agent with one track per conversation).</summary>
    EveryTrack = 0,

    /// <summary>
    /// One track per subscribed source: the first one the participant published (a person's microphone or camera). A later
    /// track of the same source is subscribed only once that one is unpublished, or its subscription failed.
    /// </summary>
    FirstPerSource = 1
}
