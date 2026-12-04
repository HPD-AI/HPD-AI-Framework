namespace HPD.Media.LiveKit;

/// <summary>Which of a room's data channels a message travels on.</summary>
public enum LiveKitDataChannelKind
{
    /// <summary>
    /// <c>_reliable</c>: ordered and retransmitted until delivered. Each packet this side sends carries a sequence number,
    /// so a resumed session replays the packets the server did not receive and receivers drop repeats.
    /// </summary>
    Reliable = 0,

    /// <summary><c>_lossy</c>: unordered and sent once; a message lost on the way, or behind a full send buffer, is dropped.</summary>
    Lossy = 1
}

/// <summary>An application data message received in a room (LiveKit <c>UserPacket</c>).</summary>
/// <param name="Payload">The message bytes; the message owns them.</param>
/// <param name="Topic">The topic the sender gave, or null.</param>
/// <param name="SenderIdentity">
/// The sender's identity, or null when the message has no sender: it came through the server API (<c>SendData</c>), or
/// from a hidden participant.
/// </param>
/// <param name="SenderSid">The sender's participant id, or null when the message has no sender.</param>
/// <param name="Channel">The channel it arrived on.</param>
/// <param name="DestinationIdentities">The identities it was addressed to; empty when it was sent to everyone.</param>
/// <param name="Id">The sender's message id, or null.</param>
public sealed record LiveKitDataMessage(
    ReadOnlyMemory<byte> Payload,
    string? Topic,
    string? SenderIdentity,
    string? SenderSid,
    LiveKitDataChannelKind Channel,
    IReadOnlyList<string> DestinationIdentities,
    string? Id);

/// <summary>A chat message received in a room (LiveKit <c>ChatMessage</c>), such as one typed in LiveKit's own clients.</summary>
/// <param name="Id">The message id; an edit or a deletion names the message it changes.</param>
/// <param name="Timestamp">When the message was written.</param>
/// <param name="EditedAt">When the message was edited, for an edit of an earlier message; otherwise null.</param>
/// <param name="Text">The text.</param>
/// <param name="Deleted">Whether the message removes the earlier message with <paramref name="Id"/>.</param>
/// <param name="Generated">Whether an agent generated the message from a participant's speech.</param>
/// <param name="SenderIdentity">The sender's identity, or null when the message has no sender.</param>
/// <param name="SenderSid">The sender's participant id, or null when the message has no sender.</param>
public sealed record LiveKitChatMessage(
    string Id,
    DateTimeOffset Timestamp,
    DateTimeOffset? EditedAt,
    string Text,
    bool Deleted,
    bool Generated,
    string? SenderIdentity,
    string? SenderSid);

/// <summary>One segment of a <see cref="LiveKitTranscription"/>.</summary>
/// <param name="Id">The segment id; a later segment with the same id replaces it.</param>
/// <param name="Text">The text.</param>
/// <param name="StartTime">Where the segment starts in the track, in the sender's units.</param>
/// <param name="EndTime">Where the segment ends in the track, in the sender's units.</param>
/// <param name="Final">Whether the segment is final (an interim one is replaced later).</param>
/// <param name="Language">The language, or an empty string.</param>
public sealed record LiveKitTranscriptionSegment(string Id, string Text, ulong StartTime, ulong EndTime, bool Final, string Language);

/// <summary>A transcription of a participant's track received in a room (LiveKit <c>Transcription</c>), as agents publish them.</summary>
/// <param name="TranscribedParticipantIdentity">Whose speech was transcribed.</param>
/// <param name="TrackSid">The transcribed track.</param>
/// <param name="Segments">The segments.</param>
/// <param name="SenderIdentity">The identity of the participant that published the transcription, or null.</param>
/// <param name="SenderSid">The participant id of the participant that published the transcription, or null.</param>
public sealed record LiveKitTranscription(
    string TranscribedParticipantIdentity,
    string TrackSid,
    IReadOnlyList<LiveKitTranscriptionSegment> Segments,
    string? SenderIdentity,
    string? SenderSid);

/// <summary>An application data message arrived (<see cref="LiveKitRoomConnection.SendDataAsync"/> on the sending side).</summary>
/// <param name="Message">The message.</param>
public sealed record LiveKitDataReceivedEvent(LiveKitDataMessage Message) : LiveKitRoomEvent;

/// <summary>
/// A DTMF digit arrived as a LiveKit <c>sip_dtmf</c> packet: a phone participant bridged by LiveKit SIP pressed a key.
/// Each packet is reported once; a reliable packet repeated after a resume is dropped.
/// </summary>
/// <param name="SenderIdentity">The sender's identity (the phone participant), or null when the packet has no sender.</param>
/// <param name="SenderSid">The sender's participant id, or null.</param>
/// <param name="Code">The RFC 4733 event code: 0-9, 10 for <c>*</c>, 11 for <c>#</c>, 12-15 for <c>A</c>-<c>D</c>.</param>
/// <param name="Digit">The key as the bridge names it (<c>0</c>-<c>9</c>, <c>*</c>, <c>#</c>, <c>A</c>-<c>D</c>).</param>
public sealed record LiveKitSipDtmfReceivedEvent(string? SenderIdentity, string? SenderSid, int Code, string Digit) : LiveKitRoomEvent;

/// <summary>A chat message arrived.</summary>
/// <param name="Message">The message.</param>
public sealed record LiveKitChatMessageReceivedEvent(LiveKitChatMessage Message) : LiveKitRoomEvent;

/// <summary>A transcription arrived.</summary>
/// <param name="Transcription">The transcription.</param>
public sealed record LiveKitTranscriptionReceivedEvent(LiveKitTranscription Transcription) : LiveKitRoomEvent;
