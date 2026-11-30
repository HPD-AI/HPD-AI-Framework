using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Text;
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
    /// from <see cref="DataChannelSection"/>.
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
    /// Gets which participants' audio this side subscribes to, or null for none. For a selected participant the connection
    /// subscribes to the audio tracks whose source is in <see cref="SubscribedAudioSources"/> and that are not end-to-end
    /// encrypted, all of them or one per source (<see cref="AudioTrackSelection"/>). Called for every participant change,
    /// in order; it must be fast, must not block, and must not call back into the connection.
    /// <see cref="LiveKitRoomConnection.RefreshSubscriptionsAsync"/> applies a changed selection.
    /// </summary>
    public Func<LiveKitParticipantInfo, bool>? SubscribeAudio { get; init; }

    /// <summary>
    /// Gets how many of a selected participant's audio tracks are subscribed. <see cref="LiveKitAudioTrackSelection.EveryTrack"/>
    /// by default.
    /// </summary>
    public LiveKitAudioTrackSelection AudioTrackSelection { get; init; } = LiveKitAudioTrackSelection.EveryTrack;

    /// <summary>Gets the audio track sources subscribed for selected participants. <see cref="LiveKitTrackSource.Microphone"/> by default.</summary>
    public IReadOnlyList<LiveKitTrackSource> SubscribedAudioSources { get; init; } = [LiveKitTrackSource.Microphone];

    /// <summary>
    /// Gets a value indicating whether offers carry the data channel section (<c>m=application … webrtc-datachannel</c>).
    /// False by default. The server expects the <c>_reliable</c> and <c>_lossy</c> channels to open over it; without an SCTP
    /// association it fails the transport, so turn it on only with data channels running.
    /// </summary>
    public bool DataChannelSection { get; init; }

    /// <summary>Gets how long connecting and the join response may take together. Ten seconds by default.</summary>
    public TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets how long a publish waits for the server's track published response and the answer that negotiates its m-line. Ten seconds by default.</summary>
    public TimeSpan PublishTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long the peer connection may stay disconnected (ICE consent failing) before the session is resumed with an
    /// ICE restart. Two seconds by default. A peer connection that fails outright is replaced by a full rejoin at once.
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
        ArgumentNullException.ThrowIfNull(SubscribedAudioSources, "options.SubscribedAudioSources");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        if (!Enum.IsDefined(AudioTrackSelection))
        {
            throw new ArgumentOutOfRangeException("options.AudioTrackSelection", AudioTrackSelection, "The track selection is not defined.");
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(JoinTimeout, TimeSpan.Zero, "options.JoinTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(PublishTimeout, TimeSpan.Zero, "options.PublishTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ResumeAfter, TimeSpan.Zero, "options.ResumeAfter");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ReconnectTimeout, TimeSpan.Zero, "options.ReconnectTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSignalMessageBytes, 1024, "options.MaxSignalMessageBytes");
        ArgumentOutOfRangeException.ThrowIfLessThan(EventCapacity, 1, "options.EventCapacity");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EventCapacity, 1 << 20, "options.EventCapacity");
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Url = ").Append(Url).Append(", Token = (hidden), DataChannelSection = ").Append(DataChannelSection);
        return true;
    }
}

/// <summary>How many of a selected participant's audio tracks a <see cref="LiveKitRoomConnection"/> subscribes to.</summary>
public enum LiveKitAudioTrackSelection
{
    /// <summary>Every audio track of a subscribed source (a participant that publishes several, such as an agent with one track per conversation).</summary>
    EveryTrack = 0,

    /// <summary>
    /// One track per subscribed source: the first one the participant published (a person's microphone). A later track
    /// of the same source is subscribed only once that one is unpublished, or its subscription failed.
    /// </summary>
    FirstPerSource = 1
}
