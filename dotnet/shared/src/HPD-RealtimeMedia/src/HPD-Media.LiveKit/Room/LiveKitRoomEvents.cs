using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

/// <summary>The state of a <see cref="LiveKitRoomConnection"/>.</summary>
public enum LiveKitRoomConnectionState
{
    /// <summary>The signal connection is opening and the join response has not been processed yet.</summary>
    Connecting = 0,

    /// <summary>Joined: the room's state is live and requests can be made.</summary>
    Connected = 1,

    /// <summary>The membership ended; <see cref="LiveKitRoomConnection.Disconnect"/> says how.</summary>
    Disconnected = 2,

    /// <summary>
    /// The session was lost and the connection is recovering it (a resume, or a full rejoin): requests that need the server
    /// wait until it is <see cref="Connected"/> again, and the membership ends when recovery takes longer than
    /// <see cref="LiveKitRoomOptions.ReconnectTimeout"/>.
    /// </summary>
    Reconnecting = 3
}

/// <summary>How a <see cref="LiveKitRoomConnection"/> recovers a lost session.</summary>
public enum LiveKitReconnectKind
{
    /// <summary>
    /// Resume: a new signal connection continues the same participant (same participant id, tracks and subscriptions),
    /// then an ICE restart moves media to a fresh candidate pair. Media keeps flowing on the old pair while it still works.
    /// </summary>
    Resume = 0,

    /// <summary>
    /// Full rejoin: a new signal connection and a new peer connection join as a new participant id; this side's tracks are
    /// published again with the same client track ids, subscriptions and permissions are rebuilt, and the other
    /// participants are matched by identity.
    /// </summary>
    Rejoin = 1
}

/// <summary>How a room membership ended.</summary>
public enum LiveKitRoomDisconnectKind
{
    /// <summary>This side left (<see cref="LiveKitRoomConnection.LeaveAsync"/>).</summary>
    Left = 0,

    /// <summary>The server sent a leave request (<see cref="LiveKitRoomDisconnect.Action"/>, <see cref="LiveKitRoomDisconnect.Reason"/>).</summary>
    ServerLeave = 1,

    /// <summary>The server broke the signal protocol or sent a description that could not be applied.</summary>
    ProtocolError = 2,

    /// <summary>
    /// The session was lost and could not be recovered: no resume or rejoin succeeded within
    /// <see cref="LiveKitRoomOptions.ReconnectTimeout"/> (the signal connection or media stayed lost), or the server refused
    /// the token while recovering (for example an expired one).
    /// </summary>
    ReconnectFailed = 3
}

/// <summary>What the server asks a client to do when it sends a leave request (LiveKit <c>LeaveRequest.Action</c>).</summary>
public enum LiveKitLeaveAction
{
    /// <summary>Disconnect: the membership is over.</summary>
    Disconnect = 0,

    /// <summary>Resume the session over a new signal connection (same participant).</summary>
    Resume = 1,

    /// <summary>Rejoin as a new participant (full reconnect).</summary>
    Reconnect = 2
}

/// <summary>How a room membership ended.</summary>
/// <param name="Kind">How.</param>
/// <param name="Reason">The server's reason, when it gave one.</param>
/// <param name="Action">The server's requested action, for <see cref="LiveKitRoomDisconnectKind.ServerLeave"/>.</param>
/// <param name="Message">A description.</param>
public sealed record LiveKitRoomDisconnect(LiveKitRoomDisconnectKind Kind, LiveKitDisconnectReason Reason, LiveKitLeaveAction? Action, string Message);

/// <summary>Why a request made through the signal connection was refused (LiveKit <c>RequestResponse.Reason</c>).</summary>
public enum LiveKitRequestError
{
    /// <summary>Not refused.</summary>
    None = 0,

    /// <summary>What the request names does not exist.</summary>
    NotFound = 1,

    /// <summary>The token does not allow it.</summary>
    NotAllowed = 2,

    /// <summary>A limit was reached (for example too many pending tracks).</summary>
    LimitExceeded = 3,

    /// <summary>The request is queued.</summary>
    Queued = 4,

    /// <summary>The request type is not supported.</summary>
    UnsupportedType = 5,

    /// <summary>Another error.</summary>
    UnclassifiedError = 6,

    /// <summary>An invalid handle.</summary>
    InvalidHandle = 7,

    /// <summary>An invalid name.</summary>
    InvalidName = 8,

    /// <summary>A handle already in use.</summary>
    DuplicateHandle = 9,

    /// <summary>A name already in use.</summary>
    DuplicateName = 10,

    /// <summary>The request is malformed.</summary>
    InvalidRequest = 11
}

/// <summary>Why subscribing to a track failed (LiveKit <c>SubscriptionError</c>).</summary>
public enum LiveKitSubscriptionError
{
    /// <summary>An unknown error.</summary>
    Unknown = 0,

    /// <summary>The track's codec cannot be sent to this client.</summary>
    CodecUnsupported = 1,

    /// <summary>The track does not exist (any more).</summary>
    TrackNotFound = 2
}

/// <summary>Why a remote track is not subscribed.</summary>
public enum LiveKitTrackRefusal
{
    /// <summary>The track is end-to-end encrypted, which this client cannot decode.</summary>
    Encrypted = 0
}

/// <summary>Why a remote track stopped arriving on its m-line.</summary>
public enum LiveKitTrackEndReason
{
    /// <summary>The subscription ended: this side unsubscribed, or the server stopped sending the track.</summary>
    Unsubscribed = 0,

    /// <summary>The publisher unpublished the track.</summary>
    Unpublished = 1,

    /// <summary>The publisher left the room.</summary>
    ParticipantLeft = 2,

    /// <summary>The publisher rejoined as a new participant; its new tracks arrive as new subscriptions.</summary>
    ParticipantRejoined = 3,

    /// <summary>The server moved another track onto the m-line.</summary>
    Replaced = 4,

    /// <summary>The room membership ended.</summary>
    Disconnected = 5,

    /// <summary>This side rejoined the room on a new peer connection; the track is subscribed again and arrives on a new m-line.</summary>
    Rejoined = 6,

    /// <summary>
    /// The server sends the track on the same m-line with a new SSRC. A <see cref="LiveKitRemoteTrackSubscribedEvent"/>
    /// for the same track follows at once, so a receiver bound to the old SSRC starts afresh. Sequence numbers and timestamps
    /// that start over on the same SSRC (as after a resume) are not a restart of the track: a receiver's jitter buffer and
    /// reception statistics resynchronize to them (RFC 3550 appendix A.1).
    /// </summary>
    Restarted = 7
}

/// <summary>Something that happened in a room, read in order with <see cref="LiveKitRoomConnection.ReadEventsAsync"/>.</summary>
public abstract record LiveKitRoomEvent;

/// <summary>A participant is in the room: present when this side joined (<paramref name="AlreadyPresent"/>), or joined later.</summary>
/// <param name="Participant">The participant.</param>
/// <param name="AlreadyPresent">Whether the participant was in the room when this side joined.</param>
public sealed record LiveKitParticipantJoinedEvent(LiveKitParticipantInfo Participant, bool AlreadyPresent) : LiveKitRoomEvent;

/// <summary>A participant's info changed: name, metadata, attributes, tracks, mute states, permission or state.</summary>
/// <param name="Participant">The new info.</param>
/// <param name="Previous">The info before.</param>
public sealed record LiveKitParticipantUpdatedEvent(LiveKitParticipantInfo Participant, LiveKitParticipantInfo Previous) : LiveKitRoomEvent;

/// <summary>
/// A participant rejoined with a new participant id (after its full reconnect): the same identity, so the same
/// participant. Subscriptions to its old tracks ended; its new tracks are subscribed as selected.
/// </summary>
/// <param name="Participant">The new info.</param>
/// <param name="PreviousSid">The participant id it had before.</param>
public sealed record LiveKitParticipantRejoinedEvent(LiveKitParticipantInfo Participant, string PreviousSid) : LiveKitRoomEvent;

/// <summary>
/// A participant left the room. It may come without a <see cref="LiveKitParticipantJoinedEvent"/> before it: the server batches
/// the join of a participant that publishes nothing for up to 3 seconds, and a departure within that window replaces the join.
/// </summary>
/// <param name="Participant">The participant's last info.</param>
/// <param name="Reason">Why, as the server says.</param>
public sealed record LiveKitParticipantLeftEvent(LiveKitParticipantInfo Participant, LiveKitDisconnectReason Reason) : LiveKitRoomEvent;

/// <summary>This side's participant info changed (for example its permission).</summary>
/// <param name="Participant">The new info.</param>
public sealed record LiveKitLocalParticipantUpdatedEvent(LiveKitParticipantInfo Participant) : LiveKitRoomEvent;

/// <summary>A remote track arrives: its packets come out of <see cref="LiveKitRemoteTrack.Receiver"/>.</summary>
/// <param name="Track">The track and the stream it arrives on.</param>
public sealed record LiveKitRemoteTrackSubscribedEvent(LiveKitRemoteTrack Track) : LiveKitRoomEvent;

/// <summary>A remote track stopped arriving on its m-line.</summary>
/// <param name="Track">The track as it was.</param>
/// <param name="Reason">Why.</param>
public sealed record LiveKitRemoteTrackUnsubscribedEvent(LiveKitRemoteTrack Track, LiveKitTrackEndReason Reason) : LiveKitRoomEvent;

/// <summary>A remote track is not subscribed because this client cannot take it.</summary>
/// <param name="ParticipantIdentity">The publisher's identity.</param>
/// <param name="Track">The track.</param>
/// <param name="Refusal">Why.</param>
public sealed record LiveKitTrackRefusedEvent(string ParticipantIdentity, LiveKitTrackInfo Track, LiveKitTrackRefusal Refusal) : LiveKitRoomEvent;

/// <summary>Subscribing to a remote track failed.</summary>
/// <param name="ParticipantIdentity">The publisher's identity, or null when the track is not known.</param>
/// <param name="TrackSid">The track id.</param>
/// <param name="Error">Why.</param>
public sealed record LiveKitSubscriptionFailedEvent(string? ParticipantIdentity, string TrackSid, LiveKitSubscriptionError Error) : LiveKitRoomEvent;

/// <summary>A publisher's permission for this side to subscribe to one of its tracks changed.</summary>
/// <param name="ParticipantSid">The publisher's participant id.</param>
/// <param name="ParticipantIdentity">The publisher's identity, or null when the participant is not known.</param>
/// <param name="TrackSid">The track id.</param>
/// <param name="Allowed">Whether this side may subscribe.</param>
public sealed record LiveKitSubscriptionPermissionChangedEvent(string ParticipantSid, string? ParticipantIdentity, string TrackSid, bool Allowed) : LiveKitRoomEvent;

/// <summary>A subscribed remote track was muted or unmuted by its publisher.</summary>
/// <param name="Track">The track as it now is.</param>
public sealed record LiveKitRemoteTrackMutedEvent(LiveKitRemoteTrack Track) : LiveKitRoomEvent;

/// <summary>
/// The server holds a subscribed track back for want of bandwidth, or sends it again (<c>StreamStateUpdate</c>). A server
/// reached over one peer connection, as this client joins, does not send it (livekit-server 1.14.1,
/// <c>pkg/rtc/transport.go</c>).
/// </summary>
/// <param name="ParticipantIdentity">The publisher's identity, when known.</param>
/// <param name="TrackSid">The track.</param>
/// <param name="Paused">Whether it is held back.</param>
public sealed record LiveKitTrackStreamStateChangedEvent(string? ParticipantIdentity, string TrackSid, bool Paused) : LiveKitRoomEvent;

/// <summary>
/// The server said that somebody watches one of this side's video tracks again, or that nobody does any more
/// (<see cref="LiveKitLocalTrack.IsWatched"/>), or that another size of it is the largest watched
/// (<see cref="LiveKitLocalTrack.LargestWatchedEncoding"/>). A track that is watched again should send a keyframe.
/// </summary>
/// <param name="Track">The track.</param>
/// <param name="IsWatched">Whether the server asks for any of it now.</param>
public sealed record LiveKitLocalTrackWatchedChangedEvent(LiveKitLocalTrack Track, bool IsWatched) : LiveKitRoomEvent;

/// <summary>
/// The server asked for the backup codec of a track this side publishes, and its sender is there: the publisher sends the same pictures
/// on <see cref="LiveKitLocalTrack.Backup"/> from now on, as long as the track lives.
/// </summary>
/// <param name="Track">The track.</param>
public sealed record LiveKitLocalTrackBackupStartedEvent(LiveKitLocalTrack Track) : LiveKitRoomEvent;

/// <summary>The server muted or unmuted one of this side's tracks.</summary>
/// <param name="Track">The track.</param>
/// <param name="Muted">Whether it is muted now.</param>
public sealed record LiveKitLocalTrackMutedEvent(LiveKitLocalTrack Track, bool Muted) : LiveKitRoomEvent;

/// <summary>
/// One of this side's tracks was published again after a full rejoin: same client track id, a new track id
/// (<see cref="LiveKitLocalTrack.Sid"/>) and a new send-only m-line on the new peer connection, whose
/// <see cref="LiveKitLocalTrack.Sender"/> an audio pipeline sends on from now on. Raised once the new m-line is negotiated
/// and the new peer connection is connected, before the <see cref="LiveKitReconnectedEvent"/>.
/// </summary>
/// <param name="Track">The track, with its new transceiver.</param>
/// <param name="PreviousSid">The track id it had before the rejoin.</param>
public sealed record LiveKitLocalTrackRepublishedEvent(LiveKitLocalTrack Track, string PreviousSid) : LiveKitRoomEvent;

/// <summary>The server unpublished one of this side's tracks (for example through the server API).</summary>
/// <param name="Track">The track; its transceiver is stopped.</param>
public sealed record LiveKitLocalTrackUnpublishedEvent(LiveKitLocalTrack Track) : LiveKitRoomEvent;

/// <summary>The active speakers changed (deltas: inactive entries leave the set).</summary>
/// <param name="Speakers">The changed speakers.</param>
public sealed record LiveKitActiveSpeakersChangedEvent(IReadOnlyList<LiveKitSpeaker> Speakers) : LiveKitRoomEvent;

/// <summary>Participants' connection quality changed.</summary>
/// <param name="Updates">The new qualities.</param>
public sealed record LiveKitConnectionQualityChangedEvent(IReadOnlyList<LiveKitParticipantQuality> Updates) : LiveKitRoomEvent;

/// <summary>The room's info changed (metadata, counts, recording).</summary>
/// <param name="Room">The new info.</param>
public sealed record LiveKitRoomUpdatedEvent(LiveKitRoomInfo Room) : LiveKitRoomEvent;

/// <summary>
/// The server sent a leave request. <see cref="LiveKitLeaveAction.Disconnect"/> ends the membership (a
/// <see cref="LiveKitConnectionStateChangedEvent"/> follows); <see cref="LiveKitLeaveAction.Resume"/> makes this side resume
/// the session at once, and <see cref="LiveKitLeaveAction.Reconnect"/> rejoin the room (<see cref="LiveKitReconnectKind"/>).
/// </summary>
/// <param name="Action">What the server asks.</param>
/// <param name="Reason">Why.</param>
/// <param name="CanReconnect">Whether the server allows reconnecting.</param>
public sealed record LiveKitServerLeaveEvent(LiveKitLeaveAction Action, LiveKitDisconnectReason Reason, bool CanReconnect) : LiveKitRoomEvent;

/// <summary>The server refused a request made through the signal connection, other than a publish (which fails its call).</summary>
/// <param name="Request">The request kind, such as <c>Mute</c> or <c>Trickle</c>.</param>
/// <param name="Error">Why.</param>
/// <param name="Message">The server's explanation.</param>
public sealed record LiveKitRequestFailedEvent(string Request, LiveKitRequestError Error, string Message) : LiveKitRoomEvent;

/// <summary>The server sent a refreshed access token; it is kept for the next signal connection (the token itself is not exposed in events).</summary>
public sealed record LiveKitTokenRefreshedEvent : LiveKitRoomEvent;

/// <summary>
/// An attempt to recover the lost session starts. The first attempt of a recovery follows the
/// <see cref="LiveKitConnectionStateChangedEvent"/> to <see cref="LiveKitRoomConnectionState.Reconnecting"/>; attempts back
/// off 0, 0.3, 1.2, 2.7 and 4.8 seconds, then every 7 seconds, each with ±20 % jitter.
/// </summary>
/// <param name="Kind">How this attempt recovers.</param>
/// <param name="Attempt">The attempt number, from 1.</param>
/// <param name="Reason">Why the session is being recovered, or why the previous attempt failed.</param>
public sealed record LiveKitReconnectingEvent(LiveKitReconnectKind Kind, int Attempt, string Reason) : LiveKitRoomEvent;

/// <summary>
/// The lost session is recovered: a <see cref="LiveKitConnectionStateChangedEvent"/> to
/// <see cref="LiveKitRoomConnectionState.Connected"/> precedes it.
/// </summary>
/// <param name="Kind">How the session was recovered.</param>
/// <param name="Attempts">How many attempts it took.</param>
/// <param name="Duration">How long the session was being recovered.</param>
public sealed record LiveKitReconnectedEvent(LiveKitReconnectKind Kind, int Attempts, TimeSpan Duration) : LiveKitRoomEvent;

/// <summary>The peer connection's state changed.</summary>
/// <param name="State">The new state.</param>
public sealed record LiveKitMediaStateChangedEvent(WebRtcPeerConnectionState State) : LiveKitRoomEvent;

/// <summary>
/// The connection's state changed: <see cref="LiveKitRoomConnectionState.Reconnecting"/> when the session is lost,
/// <see cref="LiveKitRoomConnectionState.Connected"/> again when it is recovered. The last event has
/// <see cref="LiveKitRoomConnectionState.Disconnected"/>.
/// </summary>
/// <param name="State">The new state.</param>
/// <param name="Disconnect">How the membership ended, for <see cref="LiveKitRoomConnectionState.Disconnected"/>.</param>
public sealed record LiveKitConnectionStateChangedEvent(LiveKitRoomConnectionState State, LiveKitRoomDisconnect? Disconnect) : LiveKitRoomEvent;
