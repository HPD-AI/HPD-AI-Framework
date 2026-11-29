#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>How <see cref="SipAudioCall.TransferAsync(string, SipTransferOptions?, CancellationToken)"/> transfers a call.</summary>
public sealed record SipTransferOptions
{
    /// <summary>
    /// Gets how long to wait for the final progress report (the NOTIFY with a final <c>message/sipfrag</c> status) after the
    /// REFER is accepted. The default is 30 s (livekit's transfer timeout, <c>livekit/pkg/service/sip.go:776-795</c>).
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets a value indicating whether a number target becomes a <c>tel:</c> URI (<c>tel:+15551234567</c>) instead of a SIP
    /// URI at the trunk's address. The default is false.
    /// </summary>
    public bool UseTelUri { get; init; }

    /// <summary>Gets a value indicating whether the REFER carries <c>Referred-By</c> with this side's identity (RFC 3892). The default is true.</summary>
    public bool SendReferredBy { get; init; } = true;

    /// <summary>Gets the <c>Referred-By</c> address to send instead of this side's identity, or null.</summary>
    public SipNameAddress? ReferredBy { get; init; }

    /// <summary>
    /// Gets a value indicating whether the REFER asks for no progress subscription (RFC 4488 <c>Refer-Sub: false</c>). The
    /// default is false. A peer that accepts without a subscription reports no outcome; the transfer then counts as done
    /// once the REFER is accepted (<see cref="SipTransferOutcomeKind.NoSubscription"/>).
    /// </summary>
    public bool NoSubscription { get; init; }

    /// <summary>
    /// Gets how long a successful transfer waits for the peer's BYE before this side sends BYE. The default is 2 s (livekit
    /// waits 1 s, <c>sip/pkg/sip/inbound.go:2100</c>).
    /// </summary>
    public TimeSpan HangUpWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets a callback that adds headers to the REFER (such as a Diversion a provider requires), or null.</summary>
    public Action<SipRequest>? Decorate { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Timeout, TimeSpan.Zero, "options.Timeout");
        ArgumentOutOfRangeException.ThrowIfLessThan(HangUpWait, TimeSpan.Zero, "options.HangUpWait");
    }
}

/// <summary>How a transfer this side started ended.</summary>
public enum SipTransferOutcomeKind
{
    /// <summary>The transfer target answered (the final progress report was a 2xx); the call ended with <see cref="HPD.Audio.Calls.AudioCallEnd.Transferred"/>.</summary>
    Succeeded = 0,

    /// <summary>The transfer target did not answer: the final progress report was 300-699. The call goes on.</summary>
    Failed = 1,

    /// <summary>The peer refused the REFER (403, 405, 501, and the like: transfers disabled or not supported). The call goes on.</summary>
    Rejected = 2,

    /// <summary>No final progress report arrived within <see cref="SipTransferOptions.Timeout"/>. The call goes on.</summary>
    TimedOut = 3,

    /// <summary>
    /// The peer accepted the REFER without a progress subscription (RFC 4488): no outcome follows, so the transfer counts as
    /// done (pjsua's rule, <c>pjsua_call.c:7870-7928</c>) and the call ended with <see cref="HPD.Audio.Calls.AudioCallEnd.Transferred"/>.
    /// </summary>
    NoSubscription = 4,

    /// <summary>The call ended before the transfer reported an outcome (a result arriving within 1 s of the end still wins).</summary>
    CallEnded = 5,

    /// <summary>
    /// The progress subscription ended without a final status: a NOTIFY with <c>Subscription-State: terminated</c> and no
    /// final <c>message/sipfrag</c> before it. Reported as it is rather than guessed. The call goes on.
    /// </summary>
    Unknown = 6
}

/// <summary>How a transfer ended.</summary>
/// <param name="Kind">The outcome.</param>
/// <param name="StatusCode">The final status the peer reported for the transfer (or its rejection of the REFER), or null.</param>
/// <param name="ReasonPhrase">Its reason phrase, or null.</param>
public sealed record SipTransferOutcome(SipTransferOutcomeKind Kind, int? StatusCode = null, string? ReasonPhrase = null)
{
    /// <summary>Gets whether the call left this side through the transfer (<see cref="SipTransferOutcomeKind.Succeeded"/> or <see cref="SipTransferOutcomeKind.NoSubscription"/>).</summary>
    public bool Transferred => Kind is SipTransferOutcomeKind.Succeeded or SipTransferOutcomeKind.NoSubscription;
}
