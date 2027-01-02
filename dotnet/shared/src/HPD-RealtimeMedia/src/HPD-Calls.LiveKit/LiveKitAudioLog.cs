using System.Collections;
using HPD.Calls;
using HPD.Media.LiveKit;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>
/// The logs of LiveKit rooms and calls: event ids 5500-5599 (design T-S9 section 10). Call lines are written inside the
/// call's scope (<c>CallId</c>, <c>Route</c>, <c>Direction</c>), room lines inside the room's (<c>Room</c>, <c>RoomSid</c>).
/// Tokens and the API secret are never logged; identities are (they are not secrets).
/// </summary>
internal static partial class LiveKitAudioLog
{
    /// <summary>The category of room, call and front-end lines.</summary>
    public const string Category = "HPD.Calls.LiveKit.LiveKitRoom";

    // ---- rooms: 5500-5509 ----

    [LoggerMessage(EventId = 5500, EventName = "LiveKitRoomJoined", Level = LogLevel.Information,
        Message = "LiveKit room {Room} ({RoomSid}) joined as {Identity} on route {Route}; {Participants} other participant(s).")]
    public static partial void RoomJoined(ILogger logger, string room, string roomSid, string identity, string route, int participants);

    [LoggerMessage(EventId = 5501, EventName = "LiveKitRoomLeft", Level = LogLevel.Information,
        Message = "LiveKit room {Room} left ({Kind}, {Reason}).")]
    public static partial void RoomLeft(ILogger logger, string room, LiveKitRoomDisconnectKind kind, LiveKitDisconnectReason reason);

    [LoggerMessage(EventId = 5502, EventName = "LiveKitRoomJoinFailed", Level = LogLevel.Warning,
        Message = "Joining LiveKit room {Room} failed ({Failure}): {Detail}")]
    public static partial void RoomJoinFailed(ILogger logger, string room, string failure, string detail);

    [LoggerMessage(EventId = 5503, EventName = "LiveKitRoomJoinRetry", Level = LogLevel.Information,
        Message = "Joining LiveKit room {Room} again in {DelayMilliseconds:F0} ms (attempt {Attempt}).")]
    public static partial void RoomJoinRetry(ILogger logger, string room, double delayMilliseconds, int attempt);

    [LoggerMessage(EventId = 5504, EventName = "LiveKitRoomReconnecting", Level = LogLevel.Warning,
        Message = "LiveKit room {Room} lost its session; its {Calls} call(s) are disconnected while it recovers.")]
    public static partial void RoomReconnecting(ILogger logger, string room, int calls);

    [LoggerMessage(EventId = 5505, EventName = "LiveKitRoomReconnected", Level = LogLevel.Information,
        Message = "LiveKit room {Room} recovered its session; its {Calls} call(s) are connected again.")]
    public static partial void RoomReconnected(ILogger logger, string room, int calls);

    [LoggerMessage(EventId = 5506, EventName = "LiveKitRoomLeavingEmpty", Level = LogLevel.Information,
        Message = "The last call of LiveKit room {Room} ended; leaving the room.")]
    public static partial void RoomLeavingEmpty(ILogger logger, string room);

    [LoggerMessage(EventId = 5507, EventName = "LiveKitPermissionsUpdated", Level = LogLevel.Debug,
        Message = "LiveKit room {Room}: track permissions set for {Calls} call(s) and {Recorders} recorder(s) (visibility {Visibility}).")]
    public static partial void PermissionsUpdated(ILogger logger, string room, int calls, int recorders, LiveKitTrackVisibility visibility);

    [LoggerMessage(EventId = 5508, EventName = "LiveKitRoomRequestFailed", Level = LogLevel.Warning,
        Message = "LiveKit room {Room}: {Request} failed.")]
    public static partial void RoomRequestFailed(ILogger logger, string room, string request, Exception exception);

    [LoggerMessage(EventId = 5509, EventName = "LiveKitAttributesUpdated", Level = LogLevel.Debug,
        Message = "LiveKit room {Room}: {Attributes} attribute(s) of this side updated.")]
    public static partial void AttributesUpdated(ILogger logger, string room, int attributes);

    // ---- participants and calls: 5510-5529 ----

    [LoggerMessage(EventId = 5510, EventName = "LiveKitParticipantSelected", Level = LogLevel.Debug,
        Message = "Participant {Identity} ({Kind}) is selected; admitting call {CallId}.")]
    public static partial void ParticipantSelected(ILogger logger, string identity, LiveKitParticipantKind kind, string callId);

    [LoggerMessage(EventId = 5511, EventName = "LiveKitParticipantNotSelected", Level = LogLevel.Debug,
        Message = "Participant {Identity} ({Kind}) is not selected; it does not become a call.")]
    public static partial void ParticipantNotSelected(ILogger logger, string identity, LiveKitParticipantKind kind);

    [LoggerMessage(EventId = 5512, EventName = "LiveKitParticipantRefused", Level = LogLevel.Warning,
        Message = "Participant {Identity} refused: {Detail} No track is published for them; they stay refused until they leave and rejoin.")]
    public static partial void ParticipantRefused(ILogger logger, string identity, string detail);

    [LoggerMessage(EventId = 5513, EventName = "LiveKitCallBound", Level = LogLevel.Information,
        Message = "Call {CallId} is bound to participant {Identity} ({ParticipantSid}, {Kind}).")]
    public static partial void CallBound(ILogger logger, string callId, string identity, string participantSid, LiveKitParticipantKind kind);

    [LoggerMessage(EventId = 5514, EventName = "LiveKitCallTrackPublished", Level = LogLevel.Debug,
        Message = "Call {CallId}: track {Cid} published as {TrackSid} on m-line {Mid}.")]
    public static partial void CallTrackPublished(ILogger logger, string callId, string cid, string trackSid, string mid);

    [LoggerMessage(EventId = 5515, EventName = "LiveKitCallConnected", Level = LogLevel.Debug,
        Message = "Call {CallId}: the track is published and permitted for {Identity}; the call is connected.")]
    public static partial void CallConnected(ILogger logger, string callId, string identity);

    [LoggerMessage(EventId = 5516, EventName = "LiveKitCallSetupFailed", Level = LogLevel.Warning,
        Message = "Call {CallId} could not start ({Failure}).")]
    public static partial void CallSetupFailed(ILogger logger, string callId, CallFailure failure, Exception exception);

    [LoggerMessage(EventId = 5517, EventName = "LiveKitCallAudioStarted", Level = LogLevel.Debug,
        Message = "Call {CallId}: receiving track {TrackSid} on m-line {Mid}.")]
    public static partial void CallAudioStarted(ILogger logger, string callId, string trackSid, string mid);

    [LoggerMessage(EventId = 5518, EventName = "LiveKitCallAudioStopped", Level = LogLevel.Debug,
        Message = "Call {CallId}: track {TrackSid} stopped arriving ({Reason}).")]
    public static partial void CallAudioStopped(ILogger logger, string callId, string trackSid, LiveKitTrackEndReason reason);

    [LoggerMessage(EventId = 5519, EventName = "LiveKitCallParticipantLeft", Level = LogLevel.Information,
        Message = "Call {CallId}: participant {Identity} left ({Reason}); the call ends ({End}).")]
    public static partial void CallParticipantLeft(ILogger logger, string callId, string identity, LiveKitDisconnectReason reason, CallEnd end);

    [LoggerMessage(EventId = 5520, EventName = "LiveKitCallsEndedWithRoom", Level = LogLevel.Information,
        Message = "LiveKit room {Room}: the membership ended ({Kind}, {Reason}); {Calls} call(s) end ({End}).")]
    public static partial void CallsEndedWithRoom(ILogger logger, string room, LiveKitRoomDisconnectKind kind, LiveKitDisconnectReason reason, int calls, CallEnd end);

    [LoggerMessage(EventId = 5521, EventName = "LiveKitCallTrackRefused", Level = LogLevel.Warning,
        Message = "Call {CallId}: track {TrackSid} is end-to-end encrypted ({Encryption}) and is not received; the call hears nothing from it.")]
    public static partial void CallTrackRefused(ILogger logger, string callId, string trackSid, LiveKitTrackEncryption encryption);

    [LoggerMessage(EventId = 5522, EventName = "LiveKitCallSubscriptionFailed", Level = LogLevel.Warning,
        Message = "Call {CallId}: subscribing to track {TrackSid} failed ({Error}).")]
    public static partial void CallSubscriptionFailed(ILogger logger, string callId, string trackSid, LiveKitSubscriptionError error);

    [LoggerMessage(EventId = 5523, EventName = "LiveKitCallTrackUnpublishedByServer", Level = LogLevel.Warning,
        Message = "Call {CallId}: the server unpublished the call's track {TrackSid}; the call ends.")]
    public static partial void CallTrackUnpublishedByServer(ILogger logger, string callId, string trackSid);

    [LoggerMessage(EventId = 5524, EventName = "LiveKitParticipantChangedHandlerFailed", Level = LogLevel.Warning,
        Message = "Call {CallId}: a ParticipantChanged handler threw.")]
    public static partial void ParticipantChangedHandlerFailed(ILogger logger, string callId, Exception exception);

    [LoggerMessage(EventId = 5525, EventName = "LiveKitCallReleased", Level = LogLevel.Debug,
        Message = "Call {CallId} ended ({End}): its track is unpublished and {Identity} is unsubscribed; they are not called again until they leave and rejoin.")]
    public static partial void CallReleased(ILogger logger, string callId, CallEnd end, string identity);

    [LoggerMessage(EventId = 5526, EventName = "LiveKitCallReleaseFailed", Level = LogLevel.Debug,
        Message = "Call {CallId}: releasing its track or subscription failed.")]
    public static partial void CallReleaseFailed(ILogger logger, string callId, Exception exception);

    [LoggerMessage(EventId = 5527, EventName = "LiveKitCallOutboundPaused", Level = LogLevel.Debug,
        Message = "Call {CallId}: the room's media is down; playbacks are paused, and other outbound audio is dropped and counted, until it is back.")]
    public static partial void CallOutboundPaused(ILogger logger, string callId);

    [LoggerMessage(EventId = 5528, EventName = "LiveKitCallOutboundResumed", Level = LogLevel.Information,
        Message = "Call {CallId}: outbound audio flows again and paused playbacks go on; {DroppedMilliseconds:F0} ms ({DroppedFrames} frames) written straight to the call meanwhile were dropped and are reported as not played.")]
    public static partial void CallOutboundResumed(ILogger logger, string callId, double droppedMilliseconds, long droppedFrames);

    [LoggerMessage(EventId = 5529, EventName = "LiveKitCallTrackRepublished", Level = LogLevel.Information,
        Message = "Call {CallId}: its track {Cid} was published again as {TrackSid} after the room rejoined; sending on m-line {Mid}.")]
    public static partial void CallTrackRepublished(ILogger logger, string callId, string cid, string trackSid, string mid);

    // ---- data and DTMF: 5530-5539, and the startup warning 5570 (digits and payloads are never logged) ----

    [LoggerMessage(EventId = 5530, EventName = "LiveKitCallDtmfReceived", Level = LogLevel.Debug,
        Message = "Call {CallId}: a DTMF digit arrived from {Identity} on the data channel.")]
    public static partial void CallDtmfReceived(ILogger logger, string callId, string identity);

    [LoggerMessage(EventId = 5531, EventName = "LiveKitCallDtmfIgnored", Level = LogLevel.Debug,
        Message = "A sip_dtmf packet from {Identity} was ignored: {Reason}")]
    public static partial void CallDtmfIgnored(ILogger logger, string identity, string reason);

    [LoggerMessage(EventId = 5532, EventName = "LiveKitCallDtmfSent", Level = LogLevel.Debug,
        Message = "Call {CallId}: sent {Digits} DTMF digit(s) to {Identity} as sip_dtmf packets.")]
    public static partial void CallDtmfSent(ILogger logger, string callId, int digits, string identity);

    [LoggerMessage(EventId = 5533, EventName = "LiveKitCallDataDropped", Level = LogLevel.Debug,
        Message = "Call {CallId}: {Count} data message(s) from {Identity} dropped so far because a ReadDataAsync reader fell behind.")]
    public static partial void CallDataDropped(ILogger logger, string callId, string identity, long count);

    [LoggerMessage(EventId = 5570, EventName = "LiveKitDataOffWithDialing", Level = LogLevel.Warning,
        Message = "LiveKit route {Route}: Data is off while Sip:TrunkId is set, so phone calls placed through LiveKit SIP cannot send or receive DTMF (LiveKit SIP carries DTMF only as data packets). Turn Data on.")]
    public static partial void DataOffWithDialing(ILogger logger, string route);

    // ---- configured rooms and the front end: 5540-5559 ----

    [LoggerMessage(EventId = 5540, EventName = "LiveKitInsecureUrl", Level = LogLevel.Warning,
        Message = "LiveKit route {Route}: the URL {Url} is not encrypted (ws or http) and its host is not loopback; access tokens travel in clear. Use wss or https.")]
    public static partial void InsecureUrl(ILogger logger, string route, string url);

    [LoggerMessage(EventId = 5541, EventName = "LiveKitRoomVisibilityShared", Level = LogLevel.Warning,
        Message = "LiveKit route {Route}: track visibility is Room and {Kinds} participant kinds are selected; every participant hears the calls of the others.")]
    public static partial void RoomVisibilityShared(ILogger logger, string route, int kinds);

    [LoggerMessage(EventId = 5542, EventName = "LiveKitRoomsStarting", Level = LogLevel.Information,
        Message = "LiveKit route {Route}: joining {Rooms} configured room(s) at {Url}.")]
    public static partial void RoomsStarting(ILogger logger, string route, int rooms, string url);

    [LoggerMessage(EventId = 5543, EventName = "LiveKitRoomsStopped", Level = LogLevel.Information,
        Message = "LiveKit route {Route}: left {Rooms} room(s).")]
    public static partial void RoomsStopped(ILogger logger, string route, int rooms);

    [LoggerMessage(EventId = 5544, EventName = "LiveKitConfiguredRoomEnded", Level = LogLevel.Warning,
        Message = "LiveKit room {Room}: the membership ended ({Kind}, {Reason}); joining it again.")]
    public static partial void ConfiguredRoomEnded(ILogger logger, string room, LiveKitRoomDisconnectKind kind, LiveKitDisconnectReason reason);

    [LoggerMessage(EventId = 5545, EventName = "LiveKitConfiguredRoomTakenOver", Level = LogLevel.Error,
        Message = "LiveKit room {Room}: another client joined with this side's identity; the room is not joined again (give each instance its own Identity, or leave it unset).")]
    public static partial void ConfiguredRoomTakenOver(ILogger logger, string room);

    // ---- SIP participants: hang-up and transfer, 5546-5552 ----

    [LoggerMessage(EventId = 5546, EventName = "LiveKitSipLegRemoved", Level = LogLevel.Information,
        Message = "Call {CallId}: SIP participant {Identity} removed from the room; its phone leg is hung up.")]
    public static partial void SipLegRemoved(ILogger logger, string callId, string identity);

    [LoggerMessage(EventId = 5547, EventName = "LiveKitSipLegRemoveFailed", Level = LogLevel.Warning,
        Message = "Call {CallId}: removing SIP participant {Identity} failed ({Code}); its phone leg may stay in the room: {Detail}")]
    public static partial void SipLegRemoveFailed(ILogger logger, string callId, string identity, string code, string detail);

    [LoggerMessage(EventId = 5548, EventName = "LiveKitTransferStarted", Level = LogLevel.Information,
        Message = "Call {CallId}: transferring SIP participant {Identity} to {Target}.")]
    public static partial void TransferStarted(ILogger logger, string callId, string identity, string target);

    [LoggerMessage(EventId = 5549, EventName = "LiveKitTransferCompleted", Level = LogLevel.Information,
        Message = "Call {CallId}: the transfer of {Identity} completed ({Reason}); the call ends as transferred.")]
    public static partial void TransferCompleted(ILogger logger, string callId, string identity, LiveKitSipTransferReason reason);

    [LoggerMessage(EventId = 5550, EventName = "LiveKitTransferFailed", Level = LogLevel.Warning,
        Message = "Call {CallId}: the transfer of {Identity} failed ({Failure}, {Code}); the call goes on: {Detail}")]
    public static partial void TransferFailed(ILogger logger, string callId, string identity, CallFailure failure, string code, string detail);

    [LoggerMessage(EventId = 5551, EventName = "LiveKitSipLegsStayWithoutCredentials", Level = LogLevel.Warning,
        Message = "LiveKit route {Route}: RemoveSipOnHangUp is on but no API key and secret are configured, so a SIP participant's phone leg stays in the room when its call ends here (and SIP participants cannot be transferred). Configure ApiKey and ApiSecret, or set RemoveSipOnHangUp to false.")]
    public static partial void SipLegsStayWithoutCredentials(ILogger logger, string route);

    [LoggerMessage(EventId = 5552, EventName = "LiveKitTransferLegLingered", Level = LogLevel.Debug,
        Message = "Call {CallId}: SIP participant {Identity} was still in the room {WaitMilliseconds:F0} ms after its transfer; the call ends as transferred.")]
    public static partial void TransferLegLingered(ILogger logger, string callId, string identity, double waitMilliseconds);

    // ---- dialing through LiveKit SIP: 5553-5569 ----

    [LoggerMessage(EventId = 5553, EventName = "LiveKitDialStarted", Level = LogLevel.Information,
        Message = "Call {CallId}: dialing {To} through LiveKit SIP trunk {TrunkId} into room {Room} as {Identity}.")]
    public static partial void DialStarted(ILogger logger, string callId, string to, string trunkId, string room, string identity);

    [LoggerMessage(EventId = 5554, EventName = "LiveKitDialRoomCreated", Level = LogLevel.Debug,
        Message = "Call {CallId}: room {Room} created for the call (empty timeout {EmptyTimeoutSeconds:F0} s).")]
    public static partial void DialRoomCreated(ILogger logger, string callId, string room, double emptyTimeoutSeconds);

    [LoggerMessage(EventId = 5555, EventName = "LiveKitDialRequested", Level = LogLevel.Information,
        Message = "Call {CallId}: LiveKit SIP placed the call ({SipCallId}); participant {Identity} ({ParticipantSid}) joined the room.")]
    public static partial void DialRequested(ILogger logger, string callId, string sipCallId, string identity, string participantSid);

    [LoggerMessage(EventId = 5556, EventName = "LiveKitDialStatus", Level = LogLevel.Information,
        Message = "Call {CallId}: SIP call status {Status}.")]
    public static partial void DialStatus(ILogger logger, string callId, string status);

    [LoggerMessage(EventId = 5557, EventName = "LiveKitDialAnswered", Level = LogLevel.Information,
        Message = "Call {CallId}: answered.")]
    public static partial void DialAnswered(ILogger logger, string callId);

    [LoggerMessage(EventId = 5558, EventName = "LiveKitDialFailed", Level = LogLevel.Warning,
        Message = "Call {CallId}: placing the call failed ({Failure}, {Code}): {Detail}")]
    public static partial void DialFailed(ILogger logger, string callId, CallFailure failure, string code, string detail);

    [LoggerMessage(EventId = 5559, EventName = "LiveKitDialConfigurationError", Level = LogLevel.Error,
        Message = "Call {CallId}: LiveKit refused to place the call ({Code}); check the route's SIP trunk id {TrunkId} and that the API key has the SIP call grant: {Detail}")]
    public static partial void DialConfigurationError(ILogger logger, string callId, string code, string trunkId, string detail);

    [LoggerMessage(EventId = 5560, EventName = "LiveKitDialNotAnswered", Level = LogLevel.Warning,
        Message = "Call {CallId}: not answered within {TimeoutSeconds:F0} s (ringing timeout and grace); the call fails with no answer.")]
    public static partial void DialNotAnswered(ILogger logger, string callId, double timeoutSeconds);

    [LoggerMessage(EventId = 5561, EventName = "LiveKitDialRoomDeleted", Level = LogLevel.Debug,
        Message = "Call {CallId}: room {Room}, created for the call, deleted after the call.")]
    public static partial void DialRoomDeleted(ILogger logger, string callId, string room);

    [LoggerMessage(EventId = 5562, EventName = "LiveKitDialRoomKept", Level = LogLevel.Debug,
        Message = "Call {CallId}: room {Room} is kept after the call: {Reason}.")]
    public static partial void DialRoomKept(ILogger logger, string callId, string room, string reason);

    [LoggerMessage(EventId = 5563, EventName = "LiveKitDialRoomCleanupFailed", Level = LogLevel.Warning,
        Message = "Call {CallId}: cleaning up room {Room} after the call failed ({Code}); the server closes it after its departure timeout: {Detail}")]
    public static partial void DialRoomCleanupFailed(ILogger logger, string callId, string room, string code, string detail);

    [LoggerMessage(EventId = 5564, EventName = "LiveKitDialCanceled", Level = LogLevel.Information,
        Message = "Call {CallId}: hung up before LiveKit SIP was asked to place it; nothing was dialed.")]
    public static partial void DialCanceled(ILogger logger, string callId);

    [LoggerMessage(EventId = 5565, EventName = "LiveKitDialIdentityMismatch", Level = LogLevel.Warning,
        Message = "Call {CallId}: LiveKit SIP created participant {Actual}, not {Expected}; the call follows {Expected} and removes {Actual} when it ends.")]
    public static partial void DialIdentityMismatch(ILogger logger, string callId, string expected, string actual);

    [LoggerMessage(EventId = 5571, EventName = "LiveKitCallVideoFailed", Level = LogLevel.Warning,
        Message = "LiveKit call {CallId}: its {Source} video failed; the call and its sound go on.")]
    public static partial void CallVideoFailed(ILogger logger, string callId, LiveKitTrackSource source, Exception exception);

    [LoggerMessage(EventId = 5574, EventName = "LiveKitCallScreenAudioFailed", Level = LogLevel.Warning,
        Message = "LiveKit call {CallId}: the screen's sound can no longer be sent; the call goes on.")]
    public static partial void CallScreenAudioFailed(ILogger logger, string callId, Exception? exception);

    [LoggerMessage(EventId = 5572, EventName = "LiveKitCallVideoNotRepublished", Level = LogLevel.Warning,
        Message = "LiveKit call {CallId}: its {Source} video could not be published again in its new size; it stays as it was published.")]
    public static partial void CallVideoNotRepublished(ILogger logger, string callId, LiveKitTrackSource source, Exception exception);

    [LoggerMessage(EventId = 5573, EventName = "LiveKitBroadcastOpened", Level = LogLevel.Information,
        Message = "LiveKit: broadcast {CallId} opened to the room {Room}.")]
    public static partial void BroadcastOpened(ILogger logger, string callId, string room);
}

/// <summary>The log scope of a call's lines: <c>CallId</c>, <c>Route</c> and <c>Direction</c>, as the host writes them.</summary>
internal sealed class LiveKitCallScope(string callId, string route, CallDirection direction) : IReadOnlyList<KeyValuePair<string, object?>>
{
    public int Count => 3;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new("CallId", callId),
        1 => new("Route", route),
        2 => new("Direction", direction),
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (int i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => $"CallId:{callId} Route:{route} Direction:{direction}";
}

/// <summary>The log scope of a room's lines: <c>Room</c> and <c>RoomSid</c>.</summary>
internal sealed class LiveKitRoomScope(string room, Func<string> roomSid) : IReadOnlyList<KeyValuePair<string, object?>>
{
    public int Count => 2;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new("Room", room),
        1 => new("RoomSid", roomSid()),
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        yield return this[0];
        yield return this[1];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => $"Room:{room} RoomSid:{roomSid()}";
}
