using HPD.Audio.Calls;
using HPD.Media.LiveKit;

namespace HPD.Audio.LiveKit;

/// <summary>The state of a <see cref="LiveKitRoom"/>.</summary>
public enum LiveKitRoomState
{
    /// <summary>The membership is being set up.</summary>
    Joining,

    /// <summary>The room is joined: participants become calls.</summary>
    Joined,

    /// <summary>The membership lost its session and is recovering it; every call of the room is <see cref="AudioCallState.Disconnected"/>.</summary>
    Reconnecting,

    /// <summary>The membership ended; every call of the room has ended.</summary>
    Left
}

/// <summary>
/// A participant is in the room (<see cref="LiveKitRoom.ReadEventsAsync"/>): present when this side joined
/// (<paramref name="AlreadyPresent"/>), or joined later. Every participant is reported, whether or not it becomes a call.
/// </summary>
/// <param name="Participant">The participant.</param>
/// <param name="AlreadyPresent">Whether the participant was in the room when this side joined.</param>
public sealed record LiveKitRoomParticipantJoinedEvent(LiveKitParticipant Participant, bool AlreadyPresent) : LiveKitRoomEvent;

/// <summary>A participant's name, metadata or attributes changed, or it rejoined with a new <see cref="LiveKitParticipant.Sid"/>.</summary>
/// <param name="Participant">The participant as it is now.</param>
public sealed record LiveKitRoomParticipantChangedEvent(LiveKitParticipant Participant) : LiveKitRoomEvent;

/// <summary>A participant left the room.</summary>
/// <param name="Participant">The participant as it was last.</param>
/// <param name="Reason">Why, as the server says.</param>
public sealed record LiveKitRoomParticipantLeftEvent(LiveKitParticipant Participant, LiveKitDisconnectReason Reason) : LiveKitRoomEvent;

/// <summary>The room's state changed. The last event of a room has <see cref="LiveKitRoomState.Left"/>.</summary>
/// <param name="State">The new state.</param>
/// <param name="Disconnect">How the membership ended, with <see cref="LiveKitRoomState.Left"/>.</param>
public sealed record LiveKitRoomStateChangedEvent(LiveKitRoomState State, LiveKitRoomDisconnect? Disconnect) : LiveKitRoomEvent;
