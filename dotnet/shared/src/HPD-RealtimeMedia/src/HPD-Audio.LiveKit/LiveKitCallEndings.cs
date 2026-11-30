using HPD.Audio.Calls;
using HPD.Media.LiveKit;

namespace HPD.Audio.LiveKit;

/// <summary>How a call ends: <see cref="AudioCallEnd"/>, and the failure when it is <see cref="AudioCallEnd.Failed"/>.</summary>
/// <param name="End">The end.</param>
/// <param name="Failure">The failure, for <see cref="AudioCallEnd.Failed"/>.</param>
internal readonly record struct LiveKitCallEnding(AudioCallEnd End, AudioCallFailure? Failure);

/// <summary>The ending table of LiveKit calls (design T-S9 section 7.5).</summary>
internal static class LiveKitCallEndings
{
    /// <summary>How a call ends when its participant leaves the room for <paramref name="reason"/>.</summary>
    public static LiveKitCallEnding ForParticipantLeft(LiveKitDisconnectReason reason) => reason switch
    {
        LiveKitDisconnectReason.UserUnavailable => new(AudioCallEnd.Failed, AudioCallFailure.NoAnswer),
        LiveKitDisconnectReason.UserRejected => new(AudioCallEnd.Failed, AudioCallFailure.RemoteBusy),
        LiveKitDisconnectReason.SipTrunkFailure => new(AudioCallEnd.Failed, AudioCallFailure.Unreachable),
        LiveKitDisconnectReason.ConnectionTimeout or LiveKitDisconnectReason.MediaFailure => new(AudioCallEnd.Failed, AudioCallFailure.MediaTimeout),

        // Client initiated, removed by the server API, unknown, and every other reason: the participant hung up.
        _ => new(AudioCallEnd.RemoteHungUp, null)
    };

    /// <summary>
    /// How every call of a room ends when the membership ends with <paramref name="disconnect"/> without this side leaving:
    /// a deleted or closed room hangs up; anything else (another client with the same identity, a server disconnect for
    /// another reason, a lost signal or media connection) loses the connection.
    /// </summary>
    public static LiveKitCallEnding ForMembershipEnded(LiveKitRoomDisconnect disconnect) => RoomIsGone(disconnect)
        ? new(AudioCallEnd.RemoteHungUp, null)
        : new(AudioCallEnd.Failed, AudioCallFailure.ConnectionLost);

    /// <summary>Gets whether the membership ended because the room itself was deleted or closed, taking every participant with it.</summary>
    public static bool RoomIsGone(LiveKitRoomDisconnect disconnect) =>
        disconnect is { Kind: LiveKitRoomDisconnectKind.ServerLeave, Reason: LiveKitDisconnectReason.RoomDeleted or LiveKitDisconnectReason.RoomClosed };
}
