#nullable enable

namespace HPD.Calls.Sip;

/// <summary>
/// How far a SIP call that is not connected yet has come (<see cref="SipCall.Progress"/>). The call's
/// <see cref="HPD.Calls.Call.State"/> stays <see cref="HPD.Calls.CallState.Connecting"/> through
/// all of these; once the call connects, the progress returns to <see cref="None"/>.
/// </summary>
public enum SipCallProgress
{
    /// <summary>Nothing to report: the INVITE is not sent yet, or the call has connected or ended.</summary>
    None = 0,

    /// <summary>Outbound: the INVITE is sent and no provisional response other than 100 Trying has arrived.</summary>
    Trying = 1,

    /// <summary>The called party is alerted: 180 or 183 without SDP arrived (outbound), or 180 was sent (incoming, ring decision).</summary>
    Ringing = 2,

    /// <summary>
    /// Media flows before the answer: 183 (or 180) with SDP arrived and <see cref="HPD.Calls.CallAudio.Inbound"/>
    /// carries the early media (outbound), or the application started early media (incoming,
    /// <see cref="SipCall.StartEarlyMediaAsync"/>).
    /// </summary>
    EarlyMedia = 3
}

/// <summary>The hold state of a SIP call, as <see cref="SipCall.ReadHoldChangesAsync"/> reports it.</summary>
/// <param name="IsOnHold">Whether this side holds the call (<see cref="SipCall.HoldAsync"/>).</param>
/// <param name="IsRemoteHold">Whether the peer holds the call: its description is <c>sendonly</c>, <c>inactive</c>, or <c>c=0.0.0.0</c>.</param>
public readonly record struct SipHoldState(bool IsOnHold, bool IsRemoteHold);
