#nullable enable

using HPD.Events;
using HPD.Events.Struct;

namespace HPD.Media.Diagnostics;

/// <summary>
/// Identifies the SIP method a SIP telemetry sample concerns.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipTelemetryMethod
{
    /// <summary>An extension method other than those listed.</summary>
    Other = 0,

    /// <summary>INVITE (RFC 3261).</summary>
    Invite = 1,

    /// <summary>ACK (RFC 3261).</summary>
    Ack = 2,

    /// <summary>BYE (RFC 3261).</summary>
    Bye = 3,

    /// <summary>CANCEL (RFC 3261).</summary>
    Cancel = 4,

    /// <summary>OPTIONS (RFC 3261).</summary>
    Options = 5,

    /// <summary>REGISTER (RFC 3261).</summary>
    Register = 6,

    /// <summary>PRACK (RFC 3262).</summary>
    Prack = 7,

    /// <summary>UPDATE (RFC 3311).</summary>
    Update = 8,

    /// <summary>INFO (RFC 6086).</summary>
    Info = 9,

    /// <summary>REFER (RFC 3515).</summary>
    Refer = 10,

    /// <summary>NOTIFY (RFC 6665).</summary>
    Notify = 11,

    /// <summary>SUBSCRIBE (RFC 6665).</summary>
    Subscribe = 12,

    /// <summary>MESSAGE (RFC 3428).</summary>
    Message = 13,

    /// <summary>PUBLISH (RFC 3903).</summary>
    Publish = 14
}

/// <summary>
/// Identifies a SIP transaction timer (RFC 3261 table 4, RFC 6026) or a stack deadline that ends a transaction.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipTransactionTimer
{
    /// <summary>Timer A: INVITE request retransmission.</summary>
    A = 0,

    /// <summary>Timer B: INVITE transaction timeout (64·T1).</summary>
    B = 1,

    /// <summary>Timer D: wait for response retransmissions after a non-2xx final (INVITE client).</summary>
    D = 2,

    /// <summary>Timer E: non-INVITE request retransmission.</summary>
    E = 3,

    /// <summary>Timer F: non-INVITE transaction timeout (64·T1).</summary>
    F = 4,

    /// <summary>Timer G: INVITE non-2xx final response retransmission.</summary>
    G = 5,

    /// <summary>Timer H: wait for the ACK of an INVITE non-2xx final response (64·T1).</summary>
    H = 6,

    /// <summary>Timer I: wait for ACK retransmissions (INVITE server Confirmed).</summary>
    I = 7,

    /// <summary>Timer J: wait for non-INVITE request retransmissions.</summary>
    J = 8,

    /// <summary>Timer K: wait for non-INVITE response retransmissions.</summary>
    K = 9,

    /// <summary>Timer L: INVITE server Accepted state (RFC 6026).</summary>
    L = 10,

    /// <summary>Timer M: INVITE client Accepted state (RFC 6026).</summary>
    M = 11,

    /// <summary>The configured INVITE failover timeout, shorter than Timer B, that moves to the next resolved target.</summary>
    InviteFailover = 12,

    /// <summary>The deadline after which the stack answers a non-INVITE request its handler has not answered.</summary>
    HandlerDeadline = 13
}

/// <summary>
/// Why the SIP stack rejected or dropped a received message.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipRejectReason
{
    /// <summary>The message did not parse (400 for requests; responses are dropped).</summary>
    Malformed = 0,

    /// <summary>A mandatory header is missing or does not parse (400).</summary>
    MissingMandatoryHeader = 1,

    /// <summary>The CSeq method does not match the request method, or a branch was reused with another CSeq (400).</summary>
    CSeqMismatch = 2,

    /// <summary>The top Via branch is only the RFC 3261 magic cookie (400).</summary>
    InvalidBranch = 3,

    /// <summary>The SIP version is not SIP/2.0 (505).</summary>
    UnsupportedVersion = 4,

    /// <summary>The message exceeds a parser limit (513).</summary>
    MessageTooLarge = 5,

    /// <summary>The Request-URI scheme is not supported (416).</summary>
    UnsupportedUriScheme = 6,

    /// <summary>The request requires an extension the stack does not support (420).</summary>
    BadExtension = 7,

    /// <summary>The body type or encoding is not supported (415).</summary>
    UnsupportedMediaType = 8,

    /// <summary>The request's Accept excludes every type the stack can answer with (406).</summary>
    NotAcceptable = 9,

    /// <summary>The request merged with an ongoing transaction (482).</summary>
    LoopDetected = 10,

    /// <summary>The request or CANCEL matches no dialog or transaction (481).</summary>
    DoesNotExist = 11,

    /// <summary>The method is known but has no handler (405).</summary>
    MethodNotAllowed = 12,

    /// <summary>The method is unknown (501).</summary>
    NotImplemented = 13,

    /// <summary>The in-dialog CSeq is lower than or equal to the last one (500).</summary>
    CSeqOutOfOrder = 14,

    /// <summary>The inbound queue is full (503 with Retry-After).</summary>
    Overloaded = 15,

    /// <summary>The dialog's queue is full (500 with Retry-After).</summary>
    DialogQueueFull = 16,

    /// <summary>The source exceeded its rate limit; the message was dropped.</summary>
    RateLimited = 17,

    /// <summary>The transaction or dialog limit was reached (503).</summary>
    LimitReached = 18,

    /// <summary>A response matched no transaction or dialog and was dropped.</summary>
    UnmatchedResponse = 19,

    /// <summary>An ACK matched no transaction or dialog and was dropped.</summary>
    UnmatchedAck = 20
}

/// <summary>
/// Identifies the SIP transport a SIP telemetry sample concerns.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipTelemetryTransport
{
    /// <summary>UDP.</summary>
    Udp = 0,

    /// <summary>TCP.</summary>
    Tcp = 1,

    /// <summary>TLS over TCP.</summary>
    Tls = 2
}

/// <summary>
/// Classifies SIP transport failures.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipTransportError
{
    /// <summary>A send failed.</summary>
    SendFailed = 0,

    /// <summary>A connection could not be established.</summary>
    ConnectFailed = 1,

    /// <summary>The peer reset or closed a connection unexpectedly.</summary>
    ConnectionLost = 2,

    /// <summary>The TLS handshake failed.</summary>
    TlsHandshakeFailed = 3,

    /// <summary>The peer's TLS certificate was rejected.</summary>
    TlsCertificateRejected = 4,

    /// <summary>Stream framing was lost (missing or invalid Content-Length, oversized header block) and the connection closed.</summary>
    FramingError = 5,

    /// <summary>A connection's write queue was full.</summary>
    WriteQueueFull = 6,

    /// <summary>A connection was refused because of the connection limits.</summary>
    ConnectionLimit = 7,

    /// <summary>A keep-alive got no answer and the flow was declared failed.</summary>
    KeepAliveTimeout = 8
}

/// <summary>
/// Identifies which side of digest authentication a SIP authentication sample concerns.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipAuthenticationDirection
{
    /// <summary>The stack answered a challenge from a peer (401, 407).</summary>
    Client = 0,

    /// <summary>The stack challenged a peer and verified its credentials.</summary>
    Server = 1
}

/// <summary>
/// The outcome of one digest authentication step.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipAuthenticationStatus
{
    /// <summary>A challenge was received (client) or sent (server).</summary>
    Challenged = 0,

    /// <summary>The client sent credentials in answer to a challenge.</summary>
    Answered = 1,

    /// <summary>The credentials were accepted.</summary>
    Accepted = 2,

    /// <summary>The credentials were wrong: a repeated challenge (client) or a response that did not verify (server).</summary>
    Rejected = 3,

    /// <summary>The nonce was stale (RFC 7616 stale=true).</summary>
    Stale = 4,

    /// <summary>Server: the nonce was not issued by this server or not for this Call-ID.</summary>
    ForeignNonce = 5,

    /// <summary>Server: the nonce count was replayed.</summary>
    Replayed = 6,

    /// <summary>Server: the user is unknown.</summary>
    UnknownUser = 7,

    /// <summary>No supported algorithm was offered or used.</summary>
    UnsupportedAlgorithm = 8,

    /// <summary>Client: no credentials for the challenge's realm.</summary>
    NoCredentials = 9
}

/// <summary>
/// Why a SIP INVITE session ended.
/// </summary>
/// <remarks>The values are part of the telemetry contract; new members only append.</remarks>
public enum SipTelemetrySessionEndCause
{
    /// <summary>The local side sent BYE.</summary>
    LocalBye = 0,

    /// <summary>The peer sent BYE.</summary>
    RemoteBye = 1,

    /// <summary>The local side cancelled the INVITE.</summary>
    LocalCancel = 2,

    /// <summary>The peer cancelled the INVITE.</summary>
    RemoteCancel = 3,

    /// <summary>The INVITE was rejected with a final response (sent or received).</summary>
    Rejected = 4,

    /// <summary>The INVITE was redirected (3xx).</summary>
    Redirected = 5,

    /// <summary>No ACK arrived for the 2xx within 64·T1.</summary>
    AckTimeout = 6,

    /// <summary>The session timer expired without a refresh (RFC 4028).</summary>
    SessionExpired = 7,

    /// <summary>The transport failed with no target left.</summary>
    TransportFailed = 8,

    /// <summary>No final response arrived (Timer B or 408).</summary>
    Timeout = 9,

    /// <summary>Digest authentication failed.</summary>
    AuthenticationFailed = 10,

    /// <summary>An in-dialog request was answered 481 or 408, which ends the dialog (RFC 5057).</summary>
    DialogTerminated = 11,

    /// <summary>The answer in a 2xx could not be used; the session was acknowledged and ended.</summary>
    AnswerNotAcceptable = 12,

    /// <summary>The ACK did not carry the answer to the offer in the 2xx.</summary>
    MissingAnswer = 13,

    /// <summary>No PRACK arrived for a reliable provisional response within 64·T1.</summary>
    PrackTimeout = 14,

    /// <summary>The stack or the session was disposed.</summary>
    Disposed = 15
}

/// <summary>
/// A SIP transaction ended by a timer instead of a response.
/// </summary>
public readonly struct SipTransactionTimeoutSample : IRealtimeMediaSample
{
    public EventKind Kind => EventKind.Diagnostic;
    public long SequenceNumber { get; init; }
    public long TimestampNs { get; init; }
    public required SipTelemetryMethod Method { get; init; }
    public required SipTransactionTimer Timer { get; init; }
    public required int Retransmissions { get; init; }
}

/// <summary>
/// A received SIP message rejected with a stateless response, or dropped (<see cref="StatusCode"/> 0).
/// </summary>
public readonly struct SipMessageRejectedSample : IRealtimeMediaSample
{
    public EventKind Kind => EventKind.Diagnostic;
    public long SequenceNumber { get; init; }
    public long TimestampNs { get; init; }
    public required SipRejectReason Reason { get; init; }
    public required int StatusCode { get; init; }
}

/// <summary>
/// A SIP transport failure.
/// </summary>
public readonly struct SipTransportFailureSample : IRealtimeMediaSample
{
    public EventKind Kind => EventKind.Diagnostic;
    public long SequenceNumber { get; init; }
    public long TimestampNs { get; init; }
    public required SipTelemetryTransport Protocol { get; init; }
    public required SipTransportError Error { get; init; }
}

/// <summary>
/// One digest authentication step.
/// </summary>
public readonly struct SipAuthenticationSample : IRealtimeMediaSample
{
    public EventKind Kind => EventKind.Diagnostic;
    public long SequenceNumber { get; init; }
    public long TimestampNs { get; init; }
    public required SipAuthenticationDirection Direction { get; init; }
    public required SipAuthenticationStatus Status { get; init; }
}

/// <summary>
/// Retransmissions a SIP transaction or session sent for one message.
/// </summary>
public readonly struct SipRetransmissionSample : IRealtimeMediaSample
{
    public EventKind Kind => EventKind.Diagnostic;
    public long SequenceNumber { get; init; }
    public long TimestampNs { get; init; }
    public required SipTelemetryMethod Method { get; init; }
    public required int Count { get; init; }
}

/// <summary>
/// A SIP INVITE session ended.
/// </summary>
public readonly struct SipSessionEndSample : IRealtimeMediaSample
{
    public EventKind Kind => EventKind.Diagnostic;
    public long SequenceNumber { get; init; }
    public long TimestampNs { get; init; }
    public required SipTelemetrySessionEndCause Cause { get; init; }
    public required long DurationMs { get; init; }
}

/// <summary>
/// Cached SIP telemetry emitters.
/// </summary>
public readonly struct SipTelemetryEmitters
{
    public required StructEventEmitter<SipTransactionTimeoutSample> TransactionTimeout { get; init; }
    public required StructEventEmitter<SipMessageRejectedSample> MessageRejected { get; init; }
    public required StructEventEmitter<SipTransportFailureSample> TransportFailure { get; init; }
    public required StructEventEmitter<SipAuthenticationSample> Authentication { get; init; }
    public required StructEventEmitter<SipRetransmissionSample> Retransmission { get; init; }
    public required StructEventEmitter<SipSessionEndSample> SessionEnd { get; init; }
}

/// <summary>
/// Creates cached struct-event routes and emitters for SIP telemetry.
/// </summary>
public static class SipTelemetry
{
    /// <summary>
    /// Creates cached emitters for the SIP telemetry routes, with <see cref="RealtimeMediaTelemetry.RouteOptions"/>.
    /// </summary>
    public static SipTelemetryEmitters CreateEmitters(IStructEventHub hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        StructEventRouteOptions options = RealtimeMediaTelemetry.RouteOptions;
        return new SipTelemetryEmitters
        {
            TransactionTimeout = hub.Route<SipTransactionTimeoutSample>(options).CreateEmitter(),
            MessageRejected = hub.Route<SipMessageRejectedSample>(options).CreateEmitter(),
            TransportFailure = hub.Route<SipTransportFailureSample>(options).CreateEmitter(),
            Authentication = hub.Route<SipAuthenticationSample>(options).CreateEmitter(),
            Retransmission = hub.Route<SipRetransmissionSample>(options).CreateEmitter(),
            SessionEnd = hub.Route<SipSessionEndSample>(options).CreateEmitter()
        };
    }
}
