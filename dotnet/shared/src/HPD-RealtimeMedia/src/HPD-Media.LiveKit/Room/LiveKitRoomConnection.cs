using HPD.Media.LiveKit.Protocol;
using HPD.Media.RtpTransport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

/// <summary>
/// One membership in a LiveKit room over the bundled WebRTC peer connection: the signal connection (<c>/rtc/v1</c>,
/// protocol 18, SDK <c>DOTNET</c>), the room's participants and tracks, publishing audio and video tracks, subscribing to the
/// tracks of selected participants, and who may subscribe to this side's tracks.
/// </summary>
/// <remarks>
/// <para>
/// <b>Model.</b> One ordered event loop per connection processes the server's messages, the peer connection's events and
/// the calls below in arrival order; nothing the application supplies runs on it except
/// the predicates of <see cref="LiveKitRoomOptions.Subscriptions"/>. What happens is read in order with <see cref="ReadEventsAsync"/>; the
/// properties are snapshots, current as of the last processed message.
/// </para>
/// <para>
/// <b>Participants</b> are keyed by identity: a participant that rejoins with a new participant id is reported as
/// <see cref="LiveKitParticipantRejoinedEvent"/>, not a leave and a join. Participants already in the room when this side
/// joins are reported as <see cref="LiveKitParticipantJoinedEvent"/> with <c>AlreadyPresent</c>.
/// </para>
/// <para>
/// <b>Media in.</b> The connection subscribes to the audio and video tracks <see cref="LiveKitRoomOptions.Subscriptions"/>
/// takes (never to end-to-end encrypted tracks, which are reported as <see cref="LiveKitTrackRefusedEvent"/>). When the
/// server needs receive m-lines it asks for them and the connection adds and offers them; each answer says which track
/// arrives on which m-line, reported as <see cref="LiveKitRemoteTrackSubscribedEvent"/> with the m-line's
/// <see cref="WebRtcTransceiver.Receiver"/>.
/// A video track sends nothing until <see cref="SetTrackSettingsAsync"/> says what is wanted of it.
/// </para>
/// <para>
/// <b>Media out.</b> <see cref="PublishTrackAsync"/> adds a send-only m-line and returns once the server published the
/// track; a media pipeline sends on its <see cref="LiveKitLocalTrack.Sender"/>.
/// </para>
/// <para>
/// <b>Reconnection.</b> A lost signal connection, media disconnected longer than <see cref="LiveKitRoomOptions.ResumeAfter"/>,
/// or the server's request to resume puts the connection in <see cref="LiveKitRoomConnectionState.Reconnecting"/> and resumes
/// the session (same participant, then an ICE restart); a failed peer connection, a failed resume, or the server's request to
/// reconnect rejoins the room as a new participant, publishing this side's tracks again with the same cids
/// (<see cref="LiveKitLocalTrackRepublishedEvent"/>) and rebuilding subscriptions and permissions. Attempts are reported as
/// <see cref="LiveKitReconnectingEvent"/> and success as <see cref="LiveKitReconnectedEvent"/>. Requests that need the server
/// wait while the session is recovered.
/// </para>
/// <para>
/// <b>Data.</b> With <see cref="LiveKitRoomOptions.Data"/> (the default) the connection opens LiveKit's negotiated data
/// channels over SCTP: <see cref="SendDataAsync"/> sends application messages (reliable ones numbered and replayed after a
/// resume), <see cref="SendSipDtmfAsync"/> sends DTMF to phone participants, and received messages, DTMF packets, chat
/// messages and transcriptions are events (<see cref="LiveKitDataReceivedEvent"/>, <see cref="LiveKitSipDtmfReceivedEvent"/>,
/// <see cref="LiveKitChatMessageReceivedEvent"/>, <see cref="LiveKitTranscriptionReceivedEvent"/>), each reliable packet
/// once. At most <see cref="LiveKitRoomOptions.DataReceiveCapacity"/> of them wait for the reader; beyond that the
/// connection stops reading the channels until the reader catches up.
/// </para>
/// <para>
/// <b>Ending.</b> <see cref="LeaveAsync"/> (or disposing) sends a leave request and closes both connections. The server
/// ending the membership (<see cref="LiveKitLeaveAction.Disconnect"/>), a protocol error, or a recovery that does not succeed
/// within <see cref="LiveKitRoomOptions.ReconnectTimeout"/> end it too; <see cref="Disconnect"/> and the last event say how.
/// </para>
/// </remarks>
public sealed class LiveKitRoomConnection : IAsyncDisposable
{
    private readonly LiveKitRoomEngine engine;

    private LiveKitRoomConnection(LiveKitRoomEngine engine)
    {
        this.engine = engine;
    }

    /// <summary>Gets the connection state.</summary>
    public LiveKitRoomConnectionState State => engine.State;

    /// <summary>Gets how the membership ended, or null while it lasts.</summary>
    public LiveKitRoomDisconnect? Disconnect => engine.Disconnect;

    /// <summary>Gets the room.</summary>
    public LiveKitRoomInfo Room => engine.Room;

    /// <summary>Gets this side's participant.</summary>
    public LiveKitParticipantInfo LocalParticipant => engine.LocalParticipant;

    /// <summary>Gets the other participants in the room.</summary>
    public IReadOnlyList<LiveKitParticipantInfo> Participants => engine.Participants;

    /// <summary>Gets this side's tracks: published ones and ones waiting for the server.</summary>
    public IReadOnlyList<LiveKitLocalTrack> PublishedTracks => engine.PublishedTracks;

    /// <summary>Gets the remote tracks arriving now, with their streams.</summary>
    public IReadOnlyList<LiveKitRemoteTrack> RemoteTracks => engine.RemoteTracks;

    /// <summary>Gets the state of the current peer connection (a full rejoin replaces it).</summary>
    public WebRtcPeerConnectionState MediaState => engine.MediaState;

    /// <summary>
    /// Gets the bandwidth estimate of the room's peer connection (<see cref="RtpTransport.Bandwidth"/>), or null while the room has no usable peer: the
    /// peer connection is still connecting, failed or closed, which is also the case between the two peers of a full rejoin.
    /// </summary>
    /// <remarks>
    /// The estimate belongs to the room's one peer connection, and every call in the room shares it: it is not the call's own. LiveKit negotiates
    /// transport-wide congestion control for video only (livekit-server v1.14.1), so on a room that carries audio alone the estimate stays in
    /// <see cref="HPD.Media.Congestion.BandwidthState.NoFeedback"/>: its target is the start rate and measures nothing.
    /// </remarks>
    public RtpBandwidthEstimate? Bandwidth => engine.Bandwidth;

    /// <summary>
    /// Gets a value indicating whether the path from the server to this side is limited: what the room receives overloaded it, and nothing since has
    /// shown more room (<see cref="RtpTransportStatistics.IsReceiveBandwidthLimited"/>). False while the room has no usable peer.
    /// </summary>
    public bool IsReceiveBandwidthLimited => engine.IsReceiveBandwidthLimited;

    /// <summary>Gets the signal connection's latest round-trip time, or null before the first keepalive pong.</summary>
    public TimeSpan? SignalRoundTripTime => engine.Signal.RoundTripTime;

    /// <summary>Gets the number of events dropped because <see cref="LiveKitRoomOptions.EventCapacity"/> events were waiting.</summary>
    public long DroppedEvents => engine.DroppedEvents;

    /// <summary>Gets a task that completes with how the membership ended.</summary>
    public Task<LiveKitRoomDisconnect> Completion => engine.Completion;

    /// <summary>
    /// Gets the data packets dropped so far, sent and received: lossy messages that found the channel unavailable or its
    /// buffer full, received ones that repeated, were addressed to others, could not be decoded, are not supported, or found
    /// the event queue full. Also counted in <c>hpd.livekit.data.dropped</c> by reason.
    /// </summary>
    public long DroppedDataMessages => engine.DroppedData;

    /// <summary>
    /// Joins the room the token names: connects the signal connection, processes the join response (the participants
    /// already present become the first events), subscribes as selected, and starts negotiating the peer connection.
    /// Returns when joined; media connects in the background (<see cref="WaitForMediaConnectedAsync"/>).
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    /// <exception cref="LiveKitJoinException">The join failed; <see cref="LiveKitJoinException.Failure"/> says why.</exception>
    public static async Task<LiveKitRoomConnection> ConnectAsync(LiveKitRoomOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        LiveKitRoomEngine engine = await LiveKitRoomEngine.StartAsync(options, cancellationToken).ConfigureAwait(false);
        return new LiveKitRoomConnection(engine);
    }

    /// <summary>Reads the events in order. The sequence ends after the <see cref="LiveKitConnectionStateChangedEvent"/> of the disconnect. One reader at a time.</summary>
    public IAsyncEnumerable<LiveKitRoomEvent> ReadEventsAsync(CancellationToken cancellationToken = default) => engine.ReadEventsAsync(cancellationToken);

    /// <summary>
    /// Waits until media is connected (ICE selected a pair and DTLS-SRTP keyed it). A peer connection that fails is replaced
    /// by a full rejoin and the wait goes on with the new one.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The membership ended first.</exception>
    public Task WaitForMediaConnectedAsync(CancellationToken cancellationToken = default) => engine.WaitForMediaConnectedAsync(cancellationToken);

    /// <summary>
    /// Waits until the data channels of the current peer connection are open (they open once media connects; a full rejoin
    /// opens fresh ones and the wait goes on with them). Sends wait for this themselves.
    /// </summary>
    /// <exception cref="InvalidOperationException">Data is off (<see cref="LiveKitRoomOptions.Data"/>), or the channels could not be opened.</exception>
    /// <exception cref="ObjectDisposedException">The membership ended first.</exception>
    public Task WaitForDataChannelsAsync(CancellationToken cancellationToken = default) => engine.WaitForDataChannelsAsync(cancellationToken);

    /// <summary>
    /// Sends an application data message (LiveKit <c>UserPacket</c>) to everyone in the room, or to the participants named in
    /// <paramref name="destinationIdentities"/>. The server sets the sender; the token needs <c>canPublishData</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Reliable</b> (the default): ordered and retransmitted; returns once the message is in the channel's send buffer,
    /// waiting while the channels open and while the buffer is full. While the session is being recovered the message is
    /// queued and goes out, in order, when it is recovered: a resume also sends again the messages the server had not
    /// received; after a full rejoin, messages sent before the session was lost may be lost. Many messages queued during a
    /// recovery make further sends wait for it.
    /// </para>
    /// <para>
    /// <b>Lossy</b>: unordered and sent once; returns at once. A message the channel cannot take (not open, the session being
    /// recovered, or its buffer full) is dropped and counted in <see cref="DroppedDataMessages"/>.
    /// </para>
    /// </remarks>
    /// <param name="payload">The message bytes, copied before the call returns.</param>
    /// <param name="topic">A topic receivers can filter on, or null.</param>
    /// <param name="destinationIdentities">The identities to deliver to, or null (or empty) for everyone.</param>
    /// <param name="reliable">Whether to send on the reliable channel (true) or the lossy one.</param>
    /// <param name="cancellationToken">Stops waiting; a reliable message not yet in the send buffer is not sent.</param>
    /// <exception cref="ArgumentException">The message is larger than the server accepts (its <c>a=max-message-size</c>), or an identity is empty.</exception>
    /// <exception cref="InvalidOperationException">Data is off (<see cref="LiveKitRoomOptions.Data"/>), or the reliable channel could not be opened.</exception>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SendDataAsync(
        ReadOnlyMemory<byte> payload,
        string? topic = null,
        IReadOnlyList<string>? destinationIdentities = null,
        bool reliable = true,
        CancellationToken cancellationToken = default)
    {
        var packet = new DataPacket
        {
            Kind = reliable ? DataPacket.Types.Kind.Reliable : DataPacket.Types.Kind.Lossy,
            User = new UserPacket { Payload = payload.ToArray(), Topic = topic }
        };
        AddDestinations(packet, destinationIdentities);
        return engine.SendDataPacketAsync(packet, reliable ? LiveKitDataChannelKind.Reliable : LiveKitDataChannelKind.Lossy, cancellationToken);
    }

    /// <summary>
    /// Sends one DTMF digit as a LiveKit <c>sip_dtmf</c> packet on the reliable channel, to the phone participants named in
    /// <paramref name="destinationIdentities"/> (or everyone): LiveKit SIP plays it to the phone as an RFC 4733 event.
    /// One packet is one key press; space them by the tone duration plus a pause.
    /// </summary>
    /// <param name="code">The RFC 4733 event code, 0-15: 0-9, 10 for <c>*</c>, 11 for <c>#</c>, 12-15 for <c>A</c>-<c>D</c>.</param>
    /// <param name="digit">The key, as LiveKit SIP plays it: one of <c>0123456789*#ABCD</c>.</param>
    /// <param name="destinationIdentities">The phone participants to deliver to, or null for everyone.</param>
    /// <param name="cancellationToken">Stops waiting; a packet not yet in the send buffer is not sent.</param>
    /// <exception cref="ArgumentException">The code or digit is not a DTMF key, or they disagree.</exception>
    /// <exception cref="InvalidOperationException">Data is off, or the reliable channel could not be opened.</exception>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SendSipDtmfAsync(int code, string digit, IReadOnlyList<string>? destinationIdentities = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(digit);
        const string Keys = "0123456789*#ABCD";
        if (code is < 0 or > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, "A DTMF event code is 0-15.");
        }

        if (digit.Length != 1 || Keys[code] != char.ToUpperInvariant(digit[0]))
        {
            throw new ArgumentException($"The digit '{digit}' is not the key of event code {code} ('{Keys[code]}').", nameof(digit));
        }

        var packet = new DataPacket
        {
            Kind = DataPacket.Types.Kind.Reliable,
            SipDtmf = new SipDTMF { Code = (uint)code, Digit = Keys[code].ToString() }
        };
        AddDestinations(packet, destinationIdentities);
        return engine.SendDataPacketAsync(packet, LiveKitDataChannelKind.Reliable, cancellationToken);
    }

    private static void AddDestinations(DataPacket packet, IReadOnlyList<string>? destinationIdentities)
    {
        if (destinationIdentities is null)
        {
            return;
        }

        foreach (string identity in destinationIdentities)
        {
            if (string.IsNullOrWhiteSpace(identity))
            {
                throw new ArgumentException("A destination identity is empty.", nameof(destinationIdentities));
            }

            packet.DestinationIdentities.Add(identity);
        }
    }

    /// <summary>
    /// Publishes a track: sends <c>AddTrackRequest</c> (encryption none; for audio RED off, <c>TF_NO_DTX</c> and
    /// <c>TF_STEREO</c> as the options say; for a <see cref="LiveKitVideoTrackOptions"/> its size, one layer and one codec),
    /// adds a send-only transceiver whose <c>a=msid</c> track id is the cid, and re-offers. Returns once the server published the track and its m-line is negotiated (an answer covering it was
    /// applied), so a media pipeline can start on <see cref="LiveKitLocalTrack.Sender"/> at once.
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid, or the cid is in use.</exception>
    /// <exception cref="LiveKitRequestException">The server refused the track.</exception>
    /// <exception cref="TimeoutException">The track was not published and negotiated within <see cref="LiveKitRoomOptions.PublishTimeout"/>.</exception>
    /// <remarks>While the session is being recovered the request waits until it is recovered.</remarks>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task<LiveKitLocalTrack> PublishTrackAsync(LiveKitTrackOptions options, CancellationToken cancellationToken = default) =>
        engine.PublishAsync(options, cancellationToken);

    /// <summary>Unpublishes a track: its transceiver stops and the next offer rejects its m-line. Unpublishing twice does nothing.</summary>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task UnpublishTrackAsync(LiveKitLocalTrack track, CancellationToken cancellationToken = default) =>
        engine.UnpublishAsync(track, cancellationToken);

    /// <summary>Mutes or unmutes a published track for every subscriber.</summary>
    /// <exception cref="InvalidOperationException">The track is not published.</exception>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SetTrackMutedAsync(LiveKitLocalTrack track, bool muted, CancellationToken cancellationToken = default) =>
        engine.SetMutedAsync(track, muted, cancellationToken);

    /// <summary>
    /// Sets who may subscribe to this side's tracks (null: everyone). The permissions name tracks by cid; they are sent now
    /// and again after every publish and unpublish, so a track published later is covered as soon as the server knows it,
    /// and again when a lost session is recovered.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SetSubscriptionPermissionsAsync(LiveKitSubscriptionPermissions? permissions, CancellationToken cancellationToken = default) =>
        engine.SetPermissionsAsync(permissions, cancellationToken);

    /// <summary>
    /// Replaces which remote tracks are subscribed (<see cref="LiveKitRoomOptions.Subscriptions"/>) and applies it; null
    /// subscribes to nothing.
    /// </summary>
    /// <exception cref="ArgumentException">The subscriptions are invalid, or take video without video codecs.</exception>
    public Task SetSubscriptionsAsync(LiveKitSubscriptions? subscriptions, CancellationToken cancellationToken = default) =>
        engine.SetSubscriptionsAsync(subscriptions).AsTask().WaitAsync(cancellationToken);

    /// <summary>
    /// Says what is wanted of a subscribed video track (<c>UpdateTrackSettings</c>). The settings are sent whole, at most one
    /// message every 100 ms for a track (the newest wins), and again after the session is resumed or rejoined. A track that is
    /// not known, such as one that just ended, is ignored.
    /// </summary>
    /// <param name="trackSid">The track.</param>
    /// <param name="settings">The whole wish.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <exception cref="ArgumentException">The track is an audio track, or a limit is out of range.</exception>
    public Task SetTrackSettingsAsync(string trackSid, LiveKitTrackSettings settings, CancellationToken cancellationToken = default) =>
        engine.SetTrackSettingsAsync(trackSid, settings, cancellationToken);

    /// <summary>
    /// Applies the subscriptions again to every participant, for a selector whose answers changed, and asks again for
    /// tracks whose subscription failed (<see cref="LiveKitSubscriptionFailedEvent"/>).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task RefreshSubscriptionsAsync(CancellationToken cancellationToken = default) =>
        engine.RefreshSubscriptionsAsync().AsTask().WaitAsync(cancellationToken);

    /// <summary>
    /// Updates this side's participant attributes (<c>UpdateParticipantMetadata</c>), and its name or metadata when given,
    /// and returns once the server accepted the update. Attributes are merged into the current ones; an empty value removes
    /// an attribute. Needs the <c>canUpdateOwnMetadata</c> grant.
    /// </summary>
    /// <param name="attributes">The attributes to set.</param>
    /// <param name="name">The new display name, or null to keep it.</param>
    /// <param name="metadata">The new metadata, or null to keep it.</param>
    /// <param name="cancellationToken">Stops waiting for the server's answer.</param>
    /// <exception cref="LiveKitRequestException">The server refused the update (no grant, or above its size limits).</exception>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task UpdateLocalParticipantAsync(IReadOnlyDictionary<string, string>? attributes, string? name = null, string? metadata = null, CancellationToken cancellationToken = default) =>
        engine.UpdateLocalParticipantAsync(attributes, name, metadata, cancellationToken);

    /// <summary>Leaves the room: a leave request (client initiated), then the signal and peer connections close. Idempotent.</summary>
    public Task LeaveAsync(CancellationToken cancellationToken = default) => engine.LeaveAsync(cancellationToken);

    /// <summary>Leaves the room (<see cref="LeaveAsync"/>) and releases the connection.</summary>
    public ValueTask DisposeAsync() => engine.DisposeAsync();

    /// <summary>Test hook: the sequence numbers of the reliable data packets kept for a replay, oldest first.</summary>
    internal IReadOnlyList<uint> ReplaySequences => engine.ReplaySequences;

    /// <summary>Test hook: the events waiting for the reader.</summary>
    internal int PendingEvents => engine.Events.Count;

    /// <summary>Test hook: the current peer connection.</summary>
    internal WebRtcPeerConnection Peer => engine.Peer;

    /// <summary>Test hook: drops the signal connection as a network failure would, so the session is resumed.</summary>
    internal void SimulateSignalLoss() => engine.SimulateSignalLoss();

    /// <summary>Test hook: delivers a peer connection event as if the given peer connection had raised it.</summary>
    internal void SimulatePeerEvent(WebRtcPeerConnection source, WebRtcPeerConnectionEvent peerEvent) => engine.SimulatePeerEvent(source, peerEvent);

    /// <summary>Test hook: processes a leave request as if the server had sent it (for example <c>RECONNECT</c> with <c>STATE_MISMATCH</c>).</summary>
    internal Task SimulateServerLeaveAsync(LiveKitLeaveAction action, LiveKitDisconnectReason reason) => engine.SimulateServerLeaveAsync(action, reason);
}
