#nullable enable

namespace HPD.Media.Sip;

/// <summary>The state of an INVITE session (pjsip's states, <c>pjua/sip_inv.c:65-74</c>).</summary>
public enum SipInviteSessionState
{
    /// <summary>User agent client: the INVITE is sent and no provisional with a To tag has arrived.</summary>
    Calling = 0,

    /// <summary>User agent server: the INVITE arrived and nothing but 100 Trying has been sent.</summary>
    Incoming = 1,

    /// <summary>A provisional with a To tag was sent or received: an early dialog exists.</summary>
    Early = 2,

    /// <summary>User agent server: the 2xx is sent and its ACK has not arrived (the 2xx is being retransmitted).</summary>
    Connecting = 3,

    /// <summary>User agent client: a 2xx arrived and was acknowledged; user agent server: the ACK arrived.</summary>
    Confirmed = 4,

    /// <summary>The session ended; <see cref="SipInviteSession.Termination"/> says why.</summary>
    Terminated = 5
}

/// <summary>Why an INVITE session ended.</summary>
public enum SipSessionEndCause
{
    /// <summary>The local side sent BYE.</summary>
    LocalBye = 0,

    /// <summary>The peer sent BYE.</summary>
    RemoteBye = 1,

    /// <summary>The local side cancelled the INVITE (a 487, or a 2xx that crossed the CANCEL and was acknowledged and ended).</summary>
    LocalCancel = 2,

    /// <summary>
    /// The peer cancelled the INVITE (user agent server; the transaction layer answered 487). The CANCEL is the
    /// termination's <see cref="SipSessionTermination.Request"/> and its <c>Reason</c> (RFC 3326) the termination's Reason.
    /// </summary>
    RemoteCancel = 3,

    /// <summary>The local side rejected the INVITE (user agent server, a 300-699).</summary>
    LocalReject = 4,

    /// <summary>The peer rejected the INVITE with a 400-699 (user agent client).</summary>
    RemoteReject = 5,

    /// <summary>The peer redirected the INVITE with a 3xx; the Contacts are in the outcome (not followed).</summary>
    Redirected = 6,

    /// <summary>User agent server: no ACK for the 2xx within 64·T1; BYE was sent (RFC 3261 section 13.3.1.4).</summary>
    AckTimeout = 7,

    /// <summary>The session timer expired without a refresh; BYE was sent (RFC 4028 section 10).</summary>
    SessionExpired = 8,

    /// <summary>User agent server: a reliable provisional was never acknowledged; 504 was sent (RFC 3262 section 3).</summary>
    PrackTimeout = 9,

    /// <summary>A request got no response (Timer B or F, a 408): for the INVITE, the session never connected; in a dialog, BYE was sent.</summary>
    Timeout = 10,

    /// <summary>The transport failed (a synthesized 503, a lost connection, or no resolvable target).</summary>
    TransportFailed = 11,

    /// <summary>A digest challenge could not be answered: no matching credentials, rejected credentials, or the round limit.</summary>
    AuthenticationFailed = 12,

    /// <summary>
    /// Offer/answer failed in a way that ends the session: an answer the handler rejected or that was missing in a 2xx or
    /// ACK, or an offer in a 2xx it could not answer; the 2xx was acknowledged and BYE sent with <c>Reason: SIP;cause=488</c>.
    /// </summary>
    OfferAnswerFailed = 13,

    /// <summary>A request in the dialog got a dialog-ending response (481 and the others of RFC 5057 section 5.1).</summary>
    DialogTerminated = 14,

    /// <summary>The session, its stack, or its dialog layer was disposed.</summary>
    Disposed = 15
}

/// <summary>Which side ended a session.</summary>
public enum SipSessionEndedBy
{
    /// <summary>The local side (an API call, a local timer, or a local protocol failure).</summary>
    Local = 0,

    /// <summary>The peer (BYE, CANCEL, a final response, a dialog-ending response).</summary>
    Remote = 1
}

/// <summary>Why and how an INVITE session ended.</summary>
/// <param name="Cause">The cause.</param>
/// <param name="EndedBy">Which side ended it.</param>
public sealed record SipSessionTermination(SipSessionEndCause Cause, SipSessionEndedBy EndedBy)
{
    /// <summary>
    /// Gets the status code that ended it: the final response to the INVITE (received or sent), the dialog-ending response,
    /// or the synthesized 408/503; null for BYE and local timers.
    /// </summary>
    public int? StatusCode { get; init; }

    /// <summary>Gets the Reason (RFC 3326) of the BYE or CANCEL that ended it, sent or received, or null.</summary>
    public SipReason? Reason { get; init; }

    /// <summary>Gets the response that ended it (a final response to the INVITE, a dialog-ending response), or null.</summary>
    public SipResponse? Response { get; init; }

    /// <summary>Gets the request that ended it (the peer's BYE or CANCEL), or null.</summary>
    public SipRequest? Request { get; init; }
}

/// <summary>Something that happened in an INVITE session, for its owner (<see cref="SipInviteSession.ReadEventsAsync"/>).</summary>
public abstract record SipSessionEvent
{
    private protected SipSessionEvent()
    {
    }

    /// <summary>
    /// A provisional response arrived (user agent client): 180, 183 and the rest, 100 excluded. With a body it may carry
    /// early media's answer, already passed to the description handler.
    /// </summary>
    /// <param name="Response">The response.</param>
    /// <param name="RemoteTag">The fork's To tag, or null when the response had none.</param>
    /// <param name="HasBody">Whether it carried a session description.</param>
    public sealed record Provisional(SipResponse Response, string? RemoteTag, bool HasBody) : SipSessionEvent;

    /// <summary>The session is established: the 2xx was acknowledged (user agent client) or its ACK arrived (user agent server).</summary>
    /// <param name="Dialog">The confirmed dialog.</param>
    public sealed record Connected(SipDialog Dialog) : SipSessionEvent;

    /// <summary>The peer modified the session with a re-INVITE or UPDATE, and the session answered it with a 2xx.</summary>
    /// <param name="Kind">The kind of exchange: <see cref="SipOfferKind.Reinvite"/>, <see cref="SipOfferKind.Update"/>, or <see cref="SipOfferKind.OfferInFinalResponse"/> for an offer-less re-INVITE.</param>
    /// <param name="BodyChanged">Whether the peer's description differs from its previous one; false for a refresh without a body.</param>
    public sealed record RemoteModified(SipOfferKind Kind, bool BodyChanged) : SipSessionEvent;

    /// <summary>The session timer was refreshed (RFC 4028).</summary>
    /// <param name="Interval">The negotiated session interval.</param>
    public sealed record SessionRefreshed(TimeSpan Interval) : SipSessionEvent;

    /// <summary>The session ended. Always the last event; never dropped.</summary>
    /// <param name="Termination">Why it ended.</param>
    public sealed record Terminated(SipSessionTermination Termination) : SipSessionEvent;
}

/// <summary>How a call to <see cref="SipInviteSession.InviteAsync"/> or <see cref="SipInviteSession.RetryAsync"/> ended.</summary>
public enum SipInviteOutcomeKind
{
    /// <summary>A 2xx arrived and was acknowledged; the session is confirmed.</summary>
    Connected = 0,

    /// <summary>The peer rejected the INVITE with a 400-699 (other than 487 to our CANCEL). <see cref="SipInviteSession.RetryAsync"/> may try again.</summary>
    Rejected = 1,

    /// <summary>The peer answered with a 3xx; the Contacts are in <see cref="SipInviteOutcome.Contacts"/>. <see cref="SipInviteSession.RetryAsync"/> may try again.</summary>
    Redirected = 2,

    /// <summary>The INVITE was cancelled.</summary>
    Cancelled = 3,

    /// <summary>The INVITE failed without a usable answer: a timeout, a transport failure, an authentication failure, or an offer/answer failure.</summary>
    Failed = 4
}

/// <summary>How an INVITE attempt ended.</summary>
/// <param name="Kind">The outcome.</param>
/// <param name="Response">The final response (received or synthesized), or null.</param>
public sealed record SipInviteOutcome(SipInviteOutcomeKind Kind, SipResponse? Response)
{
    /// <summary>Gets the status code of <see cref="Response"/>, or 0.</summary>
    public int StatusCode => Response?.StatusCode ?? 0;

    /// <summary>Gets the confirmed dialog of a <see cref="SipInviteOutcomeKind.Connected"/> outcome, or null.</summary>
    public SipDialog? Dialog { get; init; }

    /// <summary>Gets the Contacts of a 3xx, in the order received; empty otherwise.</summary>
    public IReadOnlyList<SipContact> Contacts { get; init; } = [];

    /// <summary>Gets the termination when the attempt ended the session (every outcome but <see cref="SipInviteOutcomeKind.Connected"/>), or null.</summary>
    public SipSessionTermination? Termination { get; init; }

    /// <summary>Gets whether <see cref="SipInviteSession.RetryAsync"/> may start another attempt in this session.</summary>
    public bool CanRetry { get; init; }
}

/// <summary>Which request modifies a session.</summary>
public enum SipModifyMethod
{
    /// <summary>A re-INVITE (RFC 3261 section 14).</summary>
    Reinvite = 0,

    /// <summary>An UPDATE (RFC 3311): allowed in confirmed dialogs, and in early dialogs after a reliable offer/answer exchange.</summary>
    Update = 1
}

/// <summary>How <see cref="SipInviteSession.ModifyAsync"/> modifies a session.</summary>
public sealed record SipModifyOptions
{
    /// <summary>Gets the request: re-INVITE (default) or UPDATE.</summary>
    public SipModifyMethod Method { get; init; } = SipModifyMethod.Reinvite;

    /// <summary>
    /// Gets whether the request carries an offer (default true). False sends a re-INVITE without one, which asks the peer
    /// for an offer in its 2xx (answered in the ACK), or an UPDATE without body (a session refresh).
    /// </summary>
    public bool WithOffer { get; init; } = true;

    /// <summary>Gets a Reason (RFC 3326) to send with the request, or null.</summary>
    public SipReason? Reason { get; init; }

    /// <summary>Gets a callback that adds headers to the request before it is sent, or null.</summary>
    public Action<SipRequest>? Decorate { get; init; }
}

/// <summary>How a session modification ended.</summary>
public enum SipModifyOutcomeKind
{
    /// <summary>The peer accepted it with a 2xx (and the answer, if any, was usable).</summary>
    Accepted = 0,

    /// <summary>The peer rejected it (488, 491 after the retries, 500, 487 after <see cref="SipInviteSession.CancelModifyAsync"/>); the offer was rolled back and the session is unchanged.</summary>
    Rejected = 1,

    /// <summary>The session ended during or because of it (481, 408, a transport failure, BYE, an unusable answer), or had already ended.</summary>
    Terminated = 2
}

/// <summary>How a session modification ended.</summary>
/// <param name="Kind">The outcome.</param>
/// <param name="Response">The final response, or null.</param>
public sealed record SipModifyOutcome(SipModifyOutcomeKind Kind, SipResponse? Response)
{
    /// <summary>Gets the status code of <see cref="Response"/>, or 0.</summary>
    public int StatusCode => Response?.StatusCode ?? 0;
}

/// <summary>An INVITE session operation failed because the session ended or reached a state that forbids it.</summary>
public sealed class SipSessionException : Exception
{
    /// <summary>Creates the exception for a session that ended.</summary>
    /// <param name="termination">Why the session ended.</param>
    /// <param name="message">The message, or null for one derived from the termination.</param>
    public SipSessionException(SipSessionTermination termination, string? message = null)
        : base(message ?? "The SIP session ended: " + termination.Cause + (termination.StatusCode is { } status ? " (" + status + ")" : string.Empty) + ".")
    {
        Termination = termination ?? throw new ArgumentNullException(nameof(termination));
    }

    /// <summary>Gets why the session ended.</summary>
    public SipSessionTermination Termination { get; }

    /// <summary>Gets the cause of the termination.</summary>
    public SipSessionEndCause Cause => Termination.Cause;
}
