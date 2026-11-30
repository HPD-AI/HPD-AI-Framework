using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

/// <summary>
/// One membership in a LiveKit room over the bundled WebRTC peer connection: the signal connection (<c>/rtc/v1</c>,
/// protocol 18, SDK <c>DOTNET</c>), the room's participants and tracks, publishing audio tracks, subscribing to the audio
/// of selected participants, and who may subscribe to this side's tracks.
/// </summary>
/// <remarks>
/// <para>
/// <b>Model.</b> One ordered event loop per connection processes the server's messages, the peer connection's events and
/// the calls below in arrival order; nothing the application supplies runs on it except
/// <see cref="LiveKitRoomOptions.SubscribeAudio"/>. What happens is read in order with <see cref="ReadEventsAsync"/>; the
/// properties are snapshots, current as of the last processed message.
/// </para>
/// <para>
/// <b>Participants</b> are keyed by identity: a participant that rejoins with a new participant id is reported as
/// <see cref="LiveKitParticipantRejoinedEvent"/>, not a leave and a join. Participants already in the room when this side
/// joins are reported as <see cref="LiveKitParticipantJoinedEvent"/> with <c>AlreadyPresent</c>.
/// </para>
/// <para>
/// <b>Audio in.</b> The connection subscribes to the audio tracks of participants <see cref="LiveKitRoomOptions.SubscribeAudio"/>
/// selects (never to end-to-end encrypted tracks, which are reported as <see cref="LiveKitTrackRefusedEvent"/>). When the
/// server needs receive m-lines it asks for them and the connection adds and offers them; each answer says which track
/// arrives on which m-line, reported as <see cref="LiveKitRemoteAudioTrackSubscribedEvent"/> with the m-line's
/// <see cref="WebRtcMediaStream"/>.
/// </para>
/// <para>
/// <b>Audio out.</b> <see cref="PublishAudioTrackAsync"/> adds a send-only m-line and returns once the server published the
/// track; an RTP session sends on its <see cref="LiveKitLocalAudioTrack.Stream"/>.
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

    /// <summary>Gets this side's audio tracks: published ones and ones waiting for the server.</summary>
    public IReadOnlyList<LiveKitLocalAudioTrack> PublishedTracks => engine.PublishedTracks;

    /// <summary>Gets the remote audio tracks arriving now, with their streams.</summary>
    public IReadOnlyList<LiveKitRemoteAudioTrack> RemoteAudioTracks => engine.RemoteAudioTracks;

    /// <summary>
    /// Gets the state of the current peer connection (a full rejoin replaces it); a connection whose ICE restart selected a
    /// new pair after consent failed is <see cref="WebRtcPeerConnectionState.Connected"/>.
    /// </summary>
    public WebRtcPeerConnectionState MediaState => engine.MediaState;

    /// <summary>Gets the signal connection's latest round-trip time, or null before the first keepalive pong.</summary>
    public TimeSpan? SignalRoundTripTime => engine.Signal.RoundTripTime;

    /// <summary>Gets the number of events dropped because <see cref="LiveKitRoomOptions.EventCapacity"/> events were waiting.</summary>
    public long DroppedEvents => engine.DroppedEvents;

    /// <summary>Gets a task that completes with how the membership ended.</summary>
    public Task<LiveKitRoomDisconnect> Completion => engine.Completion;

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
    /// Publishes an audio track: sends <c>AddTrackRequest</c> (RED off, encryption none, <c>TF_NO_DTX</c> and
    /// <c>TF_STEREO</c> as the options say), adds a send-only transceiver whose <c>a=msid</c> track id is the cid, and
    /// re-offers. Returns once the server published the track and its m-line is negotiated (an answer covering it was
    /// applied), so an RTP session can start on <see cref="LiveKitLocalAudioTrack.Stream"/> at once.
    /// </summary>
    /// <exception cref="ArgumentException">An option is invalid, or the cid is in use.</exception>
    /// <exception cref="LiveKitRequestException">The server refused the track.</exception>
    /// <exception cref="TimeoutException">The track was not published and negotiated within <see cref="LiveKitRoomOptions.PublishTimeout"/>.</exception>
    /// <remarks>While the session is being recovered the request waits until it is recovered.</remarks>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task<LiveKitLocalAudioTrack> PublishAudioTrackAsync(LiveKitAudioTrackOptions options, CancellationToken cancellationToken = default) =>
        engine.PublishAsync(options, cancellationToken);

    /// <summary>Unpublishes a track: its transceiver stops and the next offer rejects its m-line. Unpublishing twice does nothing.</summary>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task UnpublishTrackAsync(LiveKitLocalAudioTrack track, CancellationToken cancellationToken = default) =>
        engine.UnpublishAsync(track, cancellationToken);

    /// <summary>Mutes or unmutes a published track for every subscriber.</summary>
    /// <exception cref="InvalidOperationException">The track is not published.</exception>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SetTrackMutedAsync(LiveKitLocalAudioTrack track, bool muted, CancellationToken cancellationToken = default) =>
        engine.SetMutedAsync(track, muted, cancellationToken);

    /// <summary>
    /// Sets who may subscribe to this side's tracks (null: everyone). The permissions name tracks by cid; they are sent now
    /// and again after every publish and unpublish, so a track published later is covered as soon as the server knows it,
    /// and again when a lost session is recovered.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SetSubscriptionPermissionsAsync(LiveKitSubscriptionPermissions? permissions, CancellationToken cancellationToken = default) =>
        engine.SetPermissionsAsync(permissions, cancellationToken);

    /// <summary>Replaces <see cref="LiveKitRoomOptions.SubscribeAudio"/> and applies it to every participant.</summary>
    /// <exception cref="ObjectDisposedException">The membership ended.</exception>
    public Task SetAudioSelectionAsync(Func<LiveKitParticipantInfo, bool>? subscribeAudio, CancellationToken cancellationToken = default) =>
        engine.SetSelectorAsync(subscribeAudio).AsTask().WaitAsync(cancellationToken);

    /// <summary>
    /// Applies the audio selection again to every participant, for a selector whose answers changed, and asks again for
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

    /// <summary>Test hook: drops the signal connection as a network failure would, so the session is resumed.</summary>
    internal void SimulateSignalLoss() => engine.SimulateSignalLoss();

    /// <summary>Test hook: processes a leave request as if the server had sent it (for example <c>RECONNECT</c> with <c>STATE_MISMATCH</c>).</summary>
    internal Task SimulateServerLeaveAsync(LiveKitLeaveAction action, LiveKitDisconnectReason reason) => engine.SimulateServerLeaveAsync(action, reason);
}
