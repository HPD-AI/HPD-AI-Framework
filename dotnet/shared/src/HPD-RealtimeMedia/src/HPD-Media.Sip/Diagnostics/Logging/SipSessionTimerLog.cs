#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of session timers (RFC 4028): ids 2650-2699 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipSessionTimerLog
{
    [LoggerMessage(EventId = 2650, EventName = "SipSessionTimerMissingMinSE", Level = LogLevel.Warning,
        Message = "SIP session {CallId}: a 422 without Min-SE; the request is not retried (RFC 4028 section 6).")]
    public static partial void MissingMinSE(ILogger logger, string callId);

    [LoggerMessage(EventId = 2651, EventName = "SipSessionTimerMalformedSessionExpires", Level = LogLevel.Warning,
        Message = "SIP session {CallId}: a malformed Session-Expires in a {StatusCode} response is ignored.")]
    public static partial void MalformedSessionExpires(ILogger logger, string callId, int statusCode);

    [LoggerMessage(EventId = 2652, EventName = "SipSessionExpired", Level = LogLevel.Warning,
        Message = "SIP session {DialogId}: the session timer expired ({Negotiation}); ending the session.")]
    public static partial void SessionExpired(ILogger logger, SipDialogId? dialogId, string negotiation);

    [LoggerMessage(EventId = 2653, EventName = "SipSessionTimerEndFailed", Level = LogLevel.Warning,
        Message = "SIP session: ending an expired session failed.")]
    public static partial void EndFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2654, EventName = "SipSessionRefreshRejected", Level = LogLevel.Warning,
        Message = "SIP session {DialogId}: the session refresh was rejected with {StatusCode}; the session ends at its expiration unless refreshed.")]
    public static partial void RefreshRejected(ILogger logger, SipDialogId? dialogId, int statusCode);
}
