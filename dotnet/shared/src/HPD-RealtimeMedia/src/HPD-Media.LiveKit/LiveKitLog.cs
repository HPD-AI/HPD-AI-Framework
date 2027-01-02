using HPD.Media.LiveKit.Signal;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;

namespace HPD.Media.LiveKit;

/// <summary>
/// Log events of the LiveKit room client: ids 5400-5499 (design T-S9 section 10). The signal connection logs under
/// <c>HPD.Media.LiveKit.LiveKitSignalClient</c>, the room under <c>HPD.Media.LiveKit.LiveKitRoomConnection</c> inside a
/// <c>{Room}</c> / <c>{RoomSid}</c> scope. Tokens, API secrets, TURN credentials and data payloads are never written;
/// participant identities and track ids are (they are not secrets). Nothing is logged per packet.
/// </summary>
internal static partial class LiveKitLog
{
    public const string SignalCategory = "HPD.Media.LiveKit.LiveKitSignalClient";
    public const string RoomCategory = "HPD.Media.LiveKit.LiveKitRoomConnection";
    public const string ServerCategory = "HPD.Media.LiveKit.LiveKitServerClient";

    private static readonly Func<ILogger, string, string, IDisposable?> RoomScopeFormatter =
        LoggerMessage.DefineScope<string, string>("Room {Room} ({RoomSid})");

    public static IDisposable? RoomScope(ILogger logger, string room, string roomSid) => RoomScopeFormatter(logger, room, roomSid);

    // ---- signal connection: 5400-5419 ----

    [LoggerMessage(EventId = 5400, EventName = "LiveKitSignalConnecting", Level = LogLevel.Debug,
        Message = "LiveKit: connecting the signal connection to {Endpoint} (join request {JoinRequestBytes} bytes, compressed: {Compressed}).")]
    public static partial void SignalConnecting(ILogger logger, string endpoint, int joinRequestBytes, bool compressed);

    [LoggerMessage(EventId = 5401, EventName = "LiveKitSignalConnected", Level = LogLevel.Debug,
        Message = "LiveKit: signal connection to {Endpoint} open; waiting for the join response.")]
    public static partial void SignalConnected(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 5402, EventName = "LiveKitJoinFailed", Level = LogLevel.Warning,
        Message = "LiveKit: joining through {Endpoint} failed ({Failure}, HTTP {StatusCode}): {Reason}")]
    public static partial void JoinFailed(ILogger logger, string endpoint, LiveKitJoinFailure failure, int? statusCode, string reason);

    [LoggerMessage(EventId = 5403, EventName = "LiveKitSignalClosed", Level = LogLevel.Information,
        Message = "LiveKit: the signal connection closed ({Reason}): {Detail}")]
    public static partial void SignalClosed(ILogger logger, LiveKitSignalCloseReason reason, string detail);

    [LoggerMessage(EventId = 5404, EventName = "LiveKitSignalProtocolError", Level = LogLevel.Warning,
        Message = "LiveKit: signal protocol error ({Reason}); the connection is closed: {Detail}")]
    public static partial void SignalProtocolError(ILogger logger, LiveKitSignalCloseReason reason, string detail);

    [LoggerMessage(EventId = 5405, EventName = "LiveKitPingTimeout", Level = LogLevel.Warning,
        Message = "LiveKit: no pong within {TimeoutSeconds} s; the signal connection is lost.")]
    public static partial void PingTimeout(ILogger logger, int timeoutSeconds);

    [LoggerMessage(EventId = 5406, EventName = "LiveKitKeepaliveStarted", Level = LogLevel.Debug,
        Message = "LiveKit: keepalive every {IntervalSeconds} s, timeout {TimeoutSeconds} s.")]
    public static partial void KeepaliveStarted(ILogger logger, int intervalSeconds, int timeoutSeconds);

    [LoggerMessage(EventId = 5407, EventName = "LiveKitSignalWriteFailed", Level = LogLevel.Debug,
        Message = "LiveKit: a {Request} request could not be written; the signal connection is closed.")]
    public static partial void SignalWriteFailed(ILogger logger, string request, Exception exception);

    [LoggerMessage(EventId = 5408, EventName = "LiveKitDroppedBeforeReconnect", Level = LogLevel.Debug,
        Message = "LiveKit: a {Message} message arrived before the reconnect response; dropped.")]
    public static partial void DroppedBeforeReconnect(ILogger logger, string message);

    // ---- room membership: 5420-5439 ----

    [LoggerMessage(EventId = 5420, EventName = "LiveKitJoined", Level = LogLevel.Information,
        Message = "LiveKit: joined room {Room} ({RoomSid}) as {Identity} ({ParticipantSid}); {OtherCount} other participants, server {ServerVersion} protocol {ServerProtocol}.")]
    public static partial void Joined(ILogger logger, string room, string roomSid, string identity, string participantSid, int otherCount, string serverVersion, int serverProtocol);

    [LoggerMessage(EventId = 5421, EventName = "LiveKitLeaving", Level = LogLevel.Information,
        Message = "LiveKit: leaving the room.")]
    public static partial void Leaving(ILogger logger);

    [LoggerMessage(EventId = 5422, EventName = "LiveKitDisconnected", Level = LogLevel.Information,
        Message = "LiveKit: the room membership ended ({Kind}, server reason {Reason}): {Detail}")]
    public static partial void Disconnected(ILogger logger, LiveKitRoomDisconnectKind kind, LiveKitDisconnectReason reason, string detail);

    [LoggerMessage(EventId = 5423, EventName = "LiveKitServerLeave", Level = LogLevel.Information,
        Message = "LiveKit: the server asks to leave (action {Action}, reason {Reason}, can reconnect: {CanReconnect}).")]
    public static partial void ServerLeave(ILogger logger, LiveKitLeaveAction action, LiveKitDisconnectReason reason, bool canReconnect);

    [LoggerMessage(EventId = 5424, EventName = "LiveKitTokenRefreshed", Level = LogLevel.Debug,
        Message = "LiveKit: the server sent a refreshed token; it is kept for the next connection.")]
    public static partial void TokenRefreshed(ILogger logger);

    [LoggerMessage(EventId = 5425, EventName = "LiveKitEventsDropped", Level = LogLevel.Warning,
        Message = "LiveKit: the room event queue is full; {Dropped} events dropped so far. Read events faster or resynchronize from the snapshot.")]
    public static partial void EventsDropped(ILogger logger, long dropped);

    [LoggerMessage(EventId = 5426, EventName = "LiveKitMediaState", Level = LogLevel.Debug,
        Message = "LiveKit: peer connection {State}.")]
    public static partial void MediaState(ILogger logger, WebRtcPeerConnectionState state);

    [LoggerMessage(EventId = 5427, EventName = "LiveKitMediaFailed", Level = LogLevel.Warning,
        Message = "LiveKit: the peer connection failed ({Failure}): {Detail}")]
    public static partial void MediaFailed(ILogger logger, WebRtcPeerConnectionFailure failure, string detail);

    [LoggerMessage(EventId = 5428, EventName = "LiveKitIceServerSkipped", Level = LogLevel.Warning,
        Message = "LiveKit: an ICE server URL from the join response is skipped: {Reason}")]
    public static partial void IceServerSkipped(ILogger logger, string reason);

    [LoggerMessage(EventId = 5429, EventName = "LiveKitUnexpectedSignal", Level = LogLevel.Debug,
        Message = "LiveKit: signal message {Message} is not handled by this client and is ignored.")]
    public static partial void UnexpectedSignal(ILogger logger, string message);

    [LoggerMessage(EventId = 5430, EventName = "LiveKitRequestFailed", Level = LogLevel.Warning,
        Message = "LiveKit: the server refused a {Request} request ({Reason}): {Detail}")]
    public static partial void RequestFailed(ILogger logger, string request, LiveKitRequestError reason, string detail);

    [LoggerMessage(EventId = 5432, EventName = "LiveKitMetadataUpdateRequested", Level = LogLevel.Debug,
        Message = "LiveKit: updating this participant (request {RequestId}, {Attributes} attributes).")]
    public static partial void MetadataUpdateRequested(ILogger logger, uint requestId, int attributes);

    [LoggerMessage(EventId = 5431, EventName = "LiveKitSelectionFailed", Level = LogLevel.Warning,
        Message = "LiveKit: a subscription selector threw for {Identity}; the participant is treated as not selected.")]
    public static partial void SelectionFailed(ILogger logger, string identity, Exception exception);

    // ---- negotiation: 5440-5449 ----

    [LoggerMessage(EventId = 5440, EventName = "LiveKitOfferSent", Level = LogLevel.Debug,
        Message = "LiveKit: offer {OfferId} sent ({Transceivers} media m-lines).")]
    public static partial void OfferSent(ILogger logger, long offerId, int transceivers);

    [LoggerMessage(EventId = 5441, EventName = "LiveKitAnswerApplied", Level = LogLevel.Debug,
        Message = "LiveKit: answer {OfferId} applied; {Mapped} m-lines carry remote tracks.")]
    public static partial void AnswerApplied(ILogger logger, uint offerId, int mapped);

    [LoggerMessage(EventId = 5442, EventName = "LiveKitAnswerIgnored", Level = LogLevel.Debug,
        Message = "LiveKit: answer {OfferId} ignored ({Status}).")]
    public static partial void AnswerIgnored(ILogger logger, uint offerId, WebRtcSessionStatus status);

    [LoggerMessage(EventId = 5443, EventName = "LiveKitNegotiationFailed", Level = LogLevel.Warning,
        Message = "LiveKit: negotiation failed: {Detail}")]
    public static partial void NegotiationFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 5444, EventName = "LiveKitMediaSectionsRequired", Level = LogLevel.Debug,
        Message = "LiveKit: the server asks for {Audios} audio and {Videos} video receive sections; re-offering.")]
    public static partial void MediaSectionsRequired(ILogger logger, uint audios, uint videos);

    [LoggerMessage(EventId = 5446, EventName = "LiveKitRemoteOfferAnswered", Level = LogLevel.Debug,
        Message = "LiveKit: the server offered ({OfferId}); answered.")]
    public static partial void RemoteOfferAnswered(ILogger logger, uint offerId);

    [LoggerMessage(EventId = 5447, EventName = "LiveKitRemoteCandidateRejected", Level = LogLevel.Debug,
        Message = "LiveKit: a trickled candidate is ignored: {Reason}")]
    public static partial void RemoteCandidateRejected(ILogger logger, string reason);

    // ---- tracks: 5450-5466 ----

    [LoggerMessage(EventId = 5450, EventName = "LiveKitSubscribedQualities", Level = LogLevel.Debug,
        Message = "LiveKit: the server asks for the qualities {Qualities} (bit 0 low, 1 medium, 2 high) of track {TrackSid}, and {BackupQualities} of its backup codec.")]
    public static partial void SubscribedQualities(ILogger logger, string trackSid, int qualities, int backupQualities);

    [LoggerMessage(EventId = 5452, EventName = "LiveKitBackupPublished", Level = LogLevel.Information,
        Message = "LiveKit: a viewer cannot read the codec of track {TrackSid}: it is published in {Codec} as well.")]
    public static partial void BackupPublished(ILogger logger, string trackSid, string codec);

    [LoggerMessage(EventId = 5451, EventName = "LiveKitSubscribedQualitiesIgnored", Level = LogLevel.Debug,
        Message = "LiveKit: qualities for track {TrackSid}, which this side no longer publishes, are ignored.")]
    public static partial void SubscribedQualitiesIgnored(ILogger logger, string trackSid);

    [LoggerMessage(EventId = 5455, EventName = "LiveKitSubscriptionUpdated", Level = LogLevel.Debug,
        Message = "LiveKit: {Action} {Count} tracks.")]
    public static partial void SubscriptionUpdated(ILogger logger, string action, int count);

    [LoggerMessage(EventId = 5456, EventName = "LiveKitRemoteTrackMapped", Level = LogLevel.Debug,
        Message = "LiveKit: track {TrackSid} of {Identity} arrives on m-line {Mid}.")]
    public static partial void RemoteTrackMapped(ILogger logger, string trackSid, string identity, string mid);

    [LoggerMessage(EventId = 5457, EventName = "LiveKitRemoteTrackUnmapped", Level = LogLevel.Debug,
        Message = "LiveKit: track {TrackSid} of {Identity} left m-line {Mid} ({Reason}).")]
    public static partial void RemoteTrackUnmapped(ILogger logger, string trackSid, string identity, string mid, LiveKitTrackEndReason reason);

    [LoggerMessage(EventId = 5458, EventName = "LiveKitSubscriptionFailed", Level = LogLevel.Warning,
        Message = "LiveKit: subscribing to track {TrackSid} failed ({Error}).")]
    public static partial void SubscriptionFailed(ILogger logger, string trackSid, LiveKitSubscriptionError error);

    [LoggerMessage(EventId = 5459, EventName = "LiveKitEncryptedTrackRefused", Level = LogLevel.Warning,
        Message = "LiveKit: track {TrackSid} of {Identity} is end-to-end encrypted ({Encryption}); it is not subscribed.")]
    public static partial void EncryptedTrackRefused(ILogger logger, string trackSid, string identity, LiveKitTrackEncryption encryption);

    [LoggerMessage(EventId = 5460, EventName = "LiveKitPublishRequested", Level = LogLevel.Debug,
        Message = "LiveKit: publishing track {Cid} ({Name}).")]
    public static partial void PublishRequested(ILogger logger, string cid, string name);

    [LoggerMessage(EventId = 5461, EventName = "LiveKitPublished", Level = LogLevel.Information,
        Message = "LiveKit: track {Cid} published as {TrackSid} on m-line {Mid}.")]
    public static partial void Published(ILogger logger, string cid, string trackSid, string mid);

    [LoggerMessage(EventId = 5462, EventName = "LiveKitPublishFailed", Level = LogLevel.Warning,
        Message = "LiveKit: publishing track {Cid} failed: {Detail}")]
    public static partial void PublishFailed(ILogger logger, string cid, string detail);

    [LoggerMessage(EventId = 5463, EventName = "LiveKitUnpublished", Level = LogLevel.Information,
        Message = "LiveKit: track {TrackSid} ({Cid}) unpublished (by the server: {ByServer}).")]
    public static partial void Unpublished(ILogger logger, string trackSid, string cid, bool byServer);

    [LoggerMessage(EventId = 5448, EventName = "LiveKitTrackSettingsSent", Level = LogLevel.Debug,
        Message = "LiveKit: track settings of {TrackSid} sent: disabled {Disabled}, {Width}x{Height}, {FrameRate} frames a second (0: no limit).")]
    public static partial void TrackSettingsSent(ILogger logger, string trackSid, bool disabled, uint width, uint height, uint frameRate);

    [LoggerMessage(EventId = 5449, EventName = "LiveKitStreamStateChanged", Level = LogLevel.Debug,
        Message = "LiveKit: the server's stream of {TrackSid} is held back: {Paused}.")]
    public static partial void StreamStateChanged(ILogger logger, string trackSid, bool paused);

    [LoggerMessage(EventId = 5464, EventName = "LiveKitTrackMuted", Level = LogLevel.Debug,
        Message = "LiveKit: track {TrackSid} muted: {Muted} (by the server: {ByServer}).")]
    public static partial void TrackMuted(ILogger logger, string trackSid, bool muted, bool byServer);

    [LoggerMessage(EventId = 5465, EventName = "LiveKitPermissionsSent", Level = LogLevel.Debug,
        Message = "LiveKit: subscription permissions sent (all participants: {AllParticipants}, {Entries} entries).")]
    public static partial void PermissionsSent(ILogger logger, bool allParticipants, int entries);

    [LoggerMessage(EventId = 5466, EventName = "LiveKitPermissionChanged", Level = LogLevel.Debug,
        Message = "LiveKit: permission to subscribe to track {TrackSid} is now {Allowed}.")]
    public static partial void PermissionChanged(ILogger logger, string trackSid, bool allowed);

    // ---- data channels: 5467-5479 ----

    [LoggerMessage(EventId = 5467, EventName = "LiveKitDataChannelOpen", Level = LogLevel.Debug,
        Message = "LiveKit: data channel {Label} (stream {StreamId}) is open; the server accepts messages up to {MaxMessageBytes} bytes (0: no limit).")]
    public static partial void DataChannelOpen(ILogger logger, string label, ushort streamId, long maxMessageBytes);

    [LoggerMessage(EventId = 5468, EventName = "LiveKitDataChannelClosed", Level = LogLevel.Warning,
        Message = "LiveKit: data channel {Label} closed while the membership lasts ({Reason}); the room is rejoined for fresh channels, unless the server ends the session first.")]
    public static partial void DataChannelClosed(ILogger logger, string label, string reason);

    [LoggerMessage(EventId = 5469, EventName = "LiveKitDataReplayed", Level = LogLevel.Information,
        Message = "LiveKit: replayed {Packets} reliable data packet(s) above sequence {LastMessageSeq} after the session was recovered.")]
    public static partial void DataReplayed(ILogger logger, int packets, uint lastMessageSeq);

    [LoggerMessage(EventId = 5470, EventName = "LiveKitDataReplayFailed", Level = LogLevel.Warning,
        Message = "LiveKit: replaying reliable data stopped after {Sent} of {Packets} packet(s): {Reason}")]
    public static partial void DataReplayFailed(ILogger logger, int sent, int packets, string reason);

    [LoggerMessage(EventId = 5471, EventName = "LiveKitDataFreshChannels", Level = LogLevel.Information,
        Message = "LiveKit: the full rejoin opens fresh data channels; {Queued} queued reliable packet(s) go out on them, {Forgotten} sent before the session was lost may not have reached the server.")]
    public static partial void DataFreshChannels(ILogger logger, int queued, int forgotten);

    [LoggerMessage(EventId = 5472, EventName = "LiveKitDataDropped", Level = LogLevel.Debug,
        Message = "LiveKit: {Count} {Direction} data packet(s) dropped so far ({Reason}).")]
    public static partial void DataDropped(ILogger logger, long count, string direction, string reason);

    [LoggerMessage(EventId = 5473, EventName = "LiveKitDataMalformed", Level = LogLevel.Warning,
        Message = "LiveKit: a data packet on {Channel} could not be decoded ({Count} so far): {Detail}")]
    public static partial void DataMalformed(ILogger logger, LiveKitDataChannelKind channel, long count, string detail);

    [LoggerMessage(EventId = 5474, EventName = "LiveKitDataUnsupported", Level = LogLevel.Debug,
        Message = "LiveKit: data packets of kind {Kind} are not supported and are ignored (reported once per kind).")]
    public static partial void DataUnsupported(ILogger logger, string kind);

    [LoggerMessage(EventId = 5475, EventName = "LiveKitDataOldServer", Level = LogLevel.Warning,
        Message = "LiveKit: the server speaks protocol {Protocol}; negotiated data channels need 18 or later, so data may not flow.")]
    public static partial void DataOldServer(ILogger logger, int protocol);

    [LoggerMessage(EventId = 5476, EventName = "LiveKitDataDeferred", Level = LogLevel.Debug,
        Message = "LiveKit: the session is being recovered; reliable data packets are queued for the replay.")]
    public static partial void DataDeferred(ILogger logger);

    // ---- participants: 5480-5499 ----

    [LoggerMessage(EventId = 5480, EventName = "LiveKitParticipantJoined", Level = LogLevel.Information,
        Message = "LiveKit: participant {Identity} ({ParticipantSid}, {Kind}) is in the room (present at join: {AlreadyPresent}).")]
    public static partial void ParticipantJoined(ILogger logger, string identity, string participantSid, LiveKitParticipantKind kind, bool alreadyPresent);

    [LoggerMessage(EventId = 5481, EventName = "LiveKitParticipantRejoined", Level = LogLevel.Information,
        Message = "LiveKit: participant {Identity} rejoined as {ParticipantSid} (was {PreviousSid}).")]
    public static partial void ParticipantRejoined(ILogger logger, string identity, string participantSid, string previousSid);

    [LoggerMessage(EventId = 5482, EventName = "LiveKitParticipantLeft", Level = LogLevel.Information,
        Message = "LiveKit: participant {Identity} ({ParticipantSid}) left ({Reason}).")]
    public static partial void ParticipantLeft(ILogger logger, string identity, string participantSid, LiveKitDisconnectReason reason);

    [LoggerMessage(EventId = 5483, EventName = "LiveKitParticipantUpdateDropped", Level = LogLevel.Trace,
        Message = "LiveKit: an update of {Identity} ({ParticipantSid}) at version {Version} is not newer than version {Current}; dropped.")]
    public static partial void ParticipantUpdateDropped(ILogger logger, string identity, string participantSid, uint version, uint current);

    // ---- reconnection: 5484-5499 ----

    [LoggerMessage(EventId = 5484, EventName = "LiveKitSessionLost", Level = LogLevel.Warning,
        Message = "LiveKit: the session is lost ({Reason}); recovering it, first by {Kind}.")]
    public static partial void SessionLost(ILogger logger, string reason, LiveKitReconnectKind kind);

    [LoggerMessage(EventId = 5485, EventName = "LiveKitReconnectScheduled", Level = LogLevel.Information,
        Message = "LiveKit: {Kind} attempt {Attempt} in {DelayMilliseconds:F0} ms.")]
    public static partial void ReconnectScheduled(ILogger logger, LiveKitReconnectKind kind, int attempt, double delayMilliseconds);

    [LoggerMessage(EventId = 5486, EventName = "LiveKitReconnectAttemptFailed", Level = LogLevel.Warning,
        Message = "LiveKit: {Kind} attempt {Attempt} failed: {Detail}")]
    public static partial void ReconnectAttemptFailed(ILogger logger, LiveKitReconnectKind kind, int attempt, string detail);

    [LoggerMessage(EventId = 5487, EventName = "LiveKitReconnected", Level = LogLevel.Information,
        Message = "LiveKit: the session is recovered by {Kind} after {Attempts} attempt(s) in {DurationMilliseconds:F0} ms.")]
    public static partial void Reconnected(ILogger logger, LiveKitReconnectKind kind, int attempts, double durationMilliseconds);

    [LoggerMessage(EventId = 5488, EventName = "LiveKitReconnectGaveUp", Level = LogLevel.Warning,
        Message = "LiveKit: the session could not be recovered within {TimeoutSeconds:0.#} s ({Attempts} attempt(s)).")]
    public static partial void ReconnectGaveUp(ILogger logger, double timeoutSeconds, int attempts);

    [LoggerMessage(EventId = 5489, EventName = "LiveKitResumeAnswered", Level = LogLevel.Debug,
        Message = "LiveKit: the server resumed the session (last reliable sequence {LastMessageSeq}, {IceServers} ICE server URL(s)); state synchronized, restarting ICE.")]
    public static partial void ResumeAnswered(ILogger logger, uint lastMessageSeq, int iceServers);

    [LoggerMessage(EventId = 5490, EventName = "LiveKitRejoined", Level = LogLevel.Information,
        Message = "LiveKit: rejoined the room as {ParticipantSid} (was {PreviousSid}); publishing {Tracks} track(s) again.")]
    public static partial void Rejoined(ILogger logger, string participantSid, string previousSid, int tracks);

    [LoggerMessage(EventId = 5491, EventName = "LiveKitTrackRepublished", Level = LogLevel.Information,
        Message = "LiveKit: track {Cid} published again as {TrackSid} (was {PreviousSid}) on m-line {Mid}.")]
    public static partial void TrackRepublished(ILogger logger, string cid, string trackSid, string previousSid, string mid);

    [LoggerMessage(EventId = 5492, EventName = "LiveKitMediaDown", Level = LogLevel.Debug,
        Message = "LiveKit: media disconnected; the session is resumed in {DelayMilliseconds:F0} ms unless it recovers.")]
    public static partial void MediaDown(ILogger logger, double delayMilliseconds);

    [LoggerMessage(EventId = 5493, EventName = "LiveKitRejoinRequired", Level = LogLevel.Information,
        Message = "LiveKit: the session cannot be resumed; the next attempt rejoins the room: {Reason}")]
    public static partial void RejoinRequired(ILogger logger, string reason);

    [LoggerMessage(EventId = 5494, EventName = "LiveKitOfferRolledBack", Level = LogLevel.Debug,
        Message = "LiveKit: offer {OfferId} was outstanding when the session was lost; it is rolled back before the ICE restart.")]
    public static partial void OfferRolledBack(ILogger logger, uint offerId);

    [LoggerMessage(EventId = 5495, EventName = "LiveKitMediaRecovered", Level = LogLevel.Debug,
        Message = "LiveKit: media is connected again ({How}).")]
    public static partial void MediaRecovered(ILogger logger, string how);

    // ---- server API: 5496-5499 ----

    [LoggerMessage(EventId = 5496, EventName = "LiveKitServerCall", Level = LogLevel.Debug,
        Message = "LiveKit server API {Method} answered in {DurationMilliseconds:F0} ms (attempt {Attempt}).")]
    public static partial void ServerCall(ILogger logger, string method, double durationMilliseconds, int attempt);

    [LoggerMessage(EventId = 5497, EventName = "LiveKitServerCallFailed", Level = LogLevel.Warning,
        Message = "LiveKit server API {Method} failed ({Code}, HTTP {Status}) after {Attempts} attempt(s): {Detail}")]
    public static partial void ServerCallFailed(ILogger logger, string method, string code, int? status, int attempts, string detail);

    [LoggerMessage(EventId = 5498, EventName = "LiveKitServerCallRetry", Level = LogLevel.Information,
        Message = "LiveKit server API {Method} attempt {Attempt} failed ({Code}): retrying in {DelayMilliseconds:F0} ms.")]
    public static partial void ServerCallRetry(ILogger logger, string method, int attempt, string code, double delayMilliseconds);

    [LoggerMessage(EventId = 5499, EventName = "LiveKitServerTokenMinted", Level = LogLevel.Trace,
        Message = "LiveKit server API: minted an admin token ({Grants}), valid for {Minutes} minutes.")]
    public static partial void ServerTokenMinted(ILogger logger, string grants, double minutes);
}
