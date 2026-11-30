#nullable enable

using System.Net;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of the stack and its rate limiter: ids 2000-2099 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipStackLog
{
    [LoggerMessage(EventId = 2000, EventName = "SipDialogHandlerFailed", Level = LogLevel.Warning,
        Message = "A SIP dialog handler failed.")]
    public static partial void DialogHandlerFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2001, EventName = "SipRequestDispatchFailed", Level = LogLevel.Warning,
        Message = "Dispatching a SIP {Method} request (Call-ID {CallId}) failed; it is answered 500 unless already answered.")]
    public static partial void RequestDispatchFailed(ILogger logger, Exception exception, SipMethod method, string callId);

    [LoggerMessage(EventId = 2002, EventName = "SipRequestHandlerFailed", Level = LogLevel.Warning,
        Message = "The SIP {Method} handler failed (Call-ID {CallId}); the request is answered 500 unless already answered.")]
    public static partial void RequestHandlerFailed(ILogger logger, Exception exception, SipMethod method, string callId);

    [LoggerMessage(EventId = 2003, EventName = "SipResponseBuildFailed", Level = LogLevel.Warning,
        Message = "Building a SIP {StatusCode} response to {Method} (Call-ID {CallId}) failed.")]
    public static partial void ResponseBuildFailed(ILogger logger, Exception exception, int statusCode, SipMethod method, string callId);

    [LoggerMessage(EventId = 2004, EventName = "SipStrayResponseAckFailed", Level = LogLevel.Warning,
        Message = "Acknowledging and ending a stray 2xx response (Call-ID {CallId}) failed.")]
    public static partial void StrayResponseAckFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2005, EventName = "SipResponseUndeliverable", Level = LogLevel.Warning,
        Message = "A response to SIP {Method} (Call-ID {CallId}) could not be delivered ({Failure}).")]
    public static partial void ResponseUndeliverable(ILogger logger, SipMethod method, string callId, SipServerTransactionFailure failure);

    [LoggerMessage(EventId = 2006, EventName = "SipSessionWorkFailed", Level = LogLevel.Warning,
        Message = "Detached work of a SIP INVITE session failed.")]
    public static partial void SessionWorkFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2007, EventName = "SipInviteHandlerFailed", Level = LogLevel.Warning,
        Message = "The SIP INVITE handler failed (Call-ID {CallId}); the INVITE is answered 500 unless already answered.")]
    public static partial void InviteHandlerFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2010, EventName = "SipRateLimitReached", Level = LogLevel.Warning,
        Message = "SIP rate limit reached for {RemoteAddress} ({LimitKind}); further hits from this source are counted silently for one minute.")]
    public static partial void RateLimitReached(ILogger logger, IPAddress remoteAddress, SipLimitKind limitKind);

    [LoggerMessage(EventId = 2030, EventName = "SipStackStarted", Level = LogLevel.Debug,
        Message = "SIP stack started on {Listeners}.")]
    public static partial void StackStarted(ILogger logger, string listeners);

    [LoggerMessage(EventId = 2031, EventName = "SipStackStopping", Level = LogLevel.Debug,
        Message = "SIP stack stopping: {Registrations} registrations, {Sessions} sessions, {InFlightHandlers} handlers in flight.")]
    public static partial void StackStopping(ILogger logger, int registrations, int sessions, int inFlightHandlers);
}
