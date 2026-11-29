#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// The state of a client transaction (RFC 3261 section 17.1, with the RFC 6026 Accepted state).
/// </summary>
public enum SipClientTransactionState
{
    /// <summary>INVITE sent, no response yet; Timer A retransmits over unreliable transports, Timer B bounds the wait.</summary>
    Calling = 0,

    /// <summary>Non-INVITE request sent, no response yet; Timer E retransmits over unreliable transports, Timer F bounds the wait.</summary>
    Trying = 1,

    /// <summary>A provisional response arrived.</summary>
    Proceeding = 2,

    /// <summary>
    /// INVITE only: a 2xx arrived. Retransmitted and forked 2xx responses still reach the transaction user until
    /// Timer M fires (RFC 6026 section 7.2).
    /// </summary>
    Accepted = 3,

    /// <summary>
    /// A final response arrived (300-699 for INVITE, which the transaction acknowledges; any final for non-INVITE).
    /// Timer D or K absorbs retransmissions.
    /// </summary>
    Completed = 4,

    /// <summary>The transaction has ended.</summary>
    Terminated = 5
}

/// <summary>
/// The state of a server transaction (RFC 3261 section 17.2, with the RFC 6026 Accepted state).
/// </summary>
public enum SipServerTransactionState
{
    /// <summary>Non-INVITE request received; the transaction user has not answered.</summary>
    Trying = 0,

    /// <summary>
    /// INVITE received (100 Trying sent), or a provisional response sent. Request retransmissions are answered
    /// with the last provisional response.
    /// </summary>
    Proceeding = 1,

    /// <summary>
    /// INVITE only: a 2xx was sent. Request retransmissions are absorbed and ACKs go to the transaction user until
    /// Timer L fires (RFC 6026 section 8.5).
    /// </summary>
    Accepted = 2,

    /// <summary>
    /// A final response was sent (300-699 for INVITE, retransmitted by Timer G until the ACK or Timer H; any final
    /// for non-INVITE, kept for Timer J).
    /// </summary>
    Completed = 3,

    /// <summary>INVITE only: the ACK for a non-2xx final arrived; Timer I absorbs ACK retransmissions.</summary>
    Confirmed = 4,

    /// <summary>The transaction has ended.</summary>
    Terminated = 5
}

/// <summary>
/// Why a client transaction ended without a final response from the peer. The transaction then completes with a
/// synthesized final response: 408 for <see cref="Timeout"/>, 503 for the others.
/// </summary>
public enum SipClientTransactionFailure
{
    /// <summary>The final response came from the peer.</summary>
    None = 0,

    /// <summary>
    /// No final response before Timer B (INVITE), Timer F (non-INVITE), or the configured INVITE failover timeout on
    /// the last target.
    /// </summary>
    Timeout = 1,

    /// <summary>Sending failed or the connection was lost on every resolved target.</summary>
    TransportError = 2,

    /// <summary>The next hop did not resolve to any target (RFC 3263).</summary>
    ResolutionFailed = 3,

    /// <summary>The stack was disposed before a final response arrived.</summary>
    Disposed = 4,

    /// <summary>The client transaction limit was reached; the request was not sent.</summary>
    LimitReached = 5
}

/// <summary>
/// Why a server transaction failed (RFC 3261 sections 17.2.1 and 17.2.4, RFC 6026 section 8.8): the transaction user is
/// told. After <see cref="AckTimeout"/> the transaction has ended; after <see cref="TransportError"/> it keeps its state.
/// </summary>
public enum SipServerTransactionFailure
{
    /// <summary>INVITE only: no ACK for a 300-699 final response before Timer H.</summary>
    AckTimeout = 0,

    /// <summary>
    /// A final response could not be sent, after one retry over a new connection where the transport allows it. The
    /// transaction keeps its state (RFC 6026 section 8.8), so its timers still end it.
    /// </summary>
    TransportError = 1
}

/// <summary>
/// The role of the local user agent in a transaction, dialog, or session (RFC 3261 section 6).
/// </summary>
public enum SipRole
{
    /// <summary>User agent client: the local side sent the dialog-creating request.</summary>
    Uac = 0,

    /// <summary>User agent server: the local side received the dialog-creating request.</summary>
    Uas = 1
}
