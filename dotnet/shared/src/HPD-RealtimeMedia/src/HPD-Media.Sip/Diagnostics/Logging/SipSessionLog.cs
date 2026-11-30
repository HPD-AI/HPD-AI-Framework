#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of INVITE sessions: ids 2500-2599 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipSessionLog
{
    [LoggerMessage(EventId = 2500, EventName = "SipSessionFault", Level = LogLevel.Error,
        Message = "A SIP INVITE session failed.")]
    public static partial void SessionFault(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2501, EventName = "SipSessionDirectResponseFailed", Level = LogLevel.Warning,
        Message = "Sending a SIP {StatusCode} response to an INVITE (Call-ID {CallId}) failed.")]
    public static partial void DirectResponseFailed(ILogger logger, Exception exception, int statusCode, string callId);

    [LoggerMessage(EventId = 2502, EventName = "SipSessionEventAfterEnd", Level = LogLevel.Warning,
        Message = "SIP INVITE session {CallId}: a {EventType} event was written after the session ended.")]
    public static partial void EventAfterEnd(ILogger logger, string callId, string eventType);

    [LoggerMessage(EventId = 2503, EventName = "SipSessionUnusableBody", Level = LogLevel.Warning,
        Message = "SIP INVITE session {CallId}: an unusable body ({ContentType}) in a {StatusCode} response is ignored.")]
    public static partial void UnusableBody(ILogger logger, string callId, SipMediaType? contentType, int statusCode);

    [LoggerMessage(EventId = 2504, EventName = "SipSessionAnswerRejected", Level = LogLevel.Warning,
        Message = "SIP INVITE session {CallId}: the description handler rejected the answer from fork {RemoteTag}: {Reason}")]
    public static partial void AnswerRejected(ILogger logger, string callId, string? remoteTag, string? reason);

    [LoggerMessage(EventId = 2505, EventName = "SipSessionAuthenticationFailed", Level = LogLevel.Warning,
        Message = "SIP INVITE session {CallId}: digest authentication for realm \"{Realm}\" failed ({Reason}, last status {StatusCode}).")]
    public static partial void AuthenticationFailed(ILogger logger, string callId, string realm, SipAuthenticationFailureReason reason, int statusCode);

    [LoggerMessage(EventId = 2506, EventName = "SipSessionByeFailed", Level = LogLevel.Warning,
        Message = "SIP INVITE session {CallId}: the BYE failed.")]
    public static partial void ByeFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2510, EventName = "SipSessionInviteChallenged", Level = LogLevel.Debug,
        Message = "SIP INVITE session {CallId}: the INVITE got {StatusCode}; retrying with digest credentials.")]
    public static partial void InviteChallenged(ILogger logger, string callId, int statusCode);

    [LoggerMessage(EventId = 2511, EventName = "SipSessionInviteRetryScheduled", Level = LogLevel.Debug,
        Message = "SIP INVITE session {CallId}: the INVITE is sent again in {Delay}.")]
    public static partial void InviteRetryScheduled(ILogger logger, string callId, TimeSpan delay);
}
