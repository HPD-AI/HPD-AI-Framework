#nullable enable

using HPD.Media.Diagnostics;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of the transaction layer: ids 2300-2399 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipTransactionLog
{
    [LoggerMessage(EventId = 2300, EventName = "SipReceivedMessageDropped", Level = LogLevel.Error,
        Message = "A received SIP message was dropped because handling it failed.")]
    public static partial void ReceivedMessageDropped(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2301, EventName = "SipUnmatchedResponseHandlerFailed", Level = LogLevel.Warning,
        Message = "The SIP transaction user failed on an unmatched {StatusCode} response (Call-ID {CallId}).")]
    public static partial void UnmatchedResponseHandlerFailed(ILogger logger, Exception exception, int statusCode, string callId);

    [LoggerMessage(EventId = 2302, EventName = "SipByeWatcherFailed", Level = LogLevel.Warning,
        Message = "A SIP BYE watcher failed (Call-ID {CallId}).")]
    public static partial void ByeWatcherFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2303, EventName = "SipRequestUserFailed", Level = LogLevel.Warning,
        Message = "The SIP transaction user failed on a {Method} request (Call-ID {CallId}).")]
    public static partial void RequestUserFailed(ILogger logger, Exception exception, SipMethod method, string callId);

    [LoggerMessage(EventId = 2304, EventName = "SipAckUserFailed", Level = LogLevel.Warning,
        Message = "The SIP transaction user failed on an ACK (Call-ID {CallId}).")]
    public static partial void AckUserFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2305, EventName = "SipCancelCallbackFailed", Level = LogLevel.Warning,
        Message = "A callback of a cancelled SIP INVITE failed (Call-ID {CallId}).")]
    public static partial void CancelCallbackFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2306, EventName = "SipServerFailureUserFailed", Level = LogLevel.Warning,
        Message = "The SIP transaction user failed on a {Method} server transaction failure ({Failure}, Call-ID {CallId}).")]
    public static partial void ServerFailureUserFailed(ILogger logger, Exception exception, SipMethod method, SipServerTransactionFailure failure, string callId);

    [LoggerMessage(EventId = 2310, EventName = "SipTransactionTimedOut", Level = LogLevel.Debug,
        Message = "SIP {Method} transaction timed out (timer {Timer}, {Retransmissions} retransmissions, Call-ID {CallId}).")]
    public static partial void TransactionTimedOut(ILogger logger, SipMethod method, SipTransactionTimer timer, int retransmissions, string callId);
}
