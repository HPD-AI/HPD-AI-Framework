#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of the dialog layer, dialogs, and serial executors: ids 2400-2499 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipDialogLog
{
    [LoggerMessage(EventId = 2400, EventName = "SipDialogResponseSendFailed", Level = LogLevel.Warning,
        Message = "Sending a SIP {StatusCode} response to {Method} (Call-ID {CallId}) failed.")]
    public static partial void ResponseSendFailed(ILogger logger, Exception exception, int statusCode, SipMethod method, string callId);

    [LoggerMessage(EventId = 2401, EventName = "SipForkOverDialogLimit", Level = LogLevel.Warning,
        Message = "SIP dialog set {CallId}: the dialog limit is reached; a forked {StatusCode} response is ignored.")]
    public static partial void ForkOverDialogLimit(ILogger logger, string callId, int statusCode);

    [LoggerMessage(EventId = 2402, EventName = "SipDialogSetMalformedRecordRoute", Level = LogLevel.Warning,
        Message = "SIP dialog set {CallId}: a malformed Record-Route in a {StatusCode} response is ignored.")]
    public static partial void DialogSetMalformedRecordRoute(ILogger logger, string callId, int statusCode);

    [LoggerMessage(EventId = 2410, EventName = "SipDialogMalformedRecordRoute", Level = LogLevel.Warning,
        Message = "SIP dialog {DialogId}: a malformed Record-Route in a {StatusCode} response is ignored.")]
    public static partial void DialogMalformedRecordRoute(ILogger logger, SipDialogId dialogId, int statusCode);

    [LoggerMessage(EventId = 2411, EventName = "SipAbandonedResponseFailed", Level = LogLevel.Warning,
        Message = "SIP dialog {DialogId}: applying the response of an abandoned request failed.")]
    public static partial void AbandonedResponseFailed(ILogger logger, Exception exception, SipDialogId dialogId);

    [LoggerMessage(EventId = 2412, EventName = "SipInsecureTargetRefreshIgnored", Level = LogLevel.Warning,
        Message = "SIP dialog {DialogId}: a non-SIPS Contact in a target refresh of a secure dialog is ignored.")]
    public static partial void InsecureTargetRefreshIgnored(ILogger logger, SipDialogId dialogId);

    [LoggerMessage(EventId = 2420, EventName = "SipExecutorWorkItemFailed", Level = LogLevel.Error,
        Message = "A SIP serial executor work item failed; the executor goes on with the next item.")]
    public static partial void ExecutorWorkItemFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2421, EventName = "SipExecutorExceptionHandlerFailed", Level = LogLevel.Error,
        Message = "The exception handler of a SIP serial executor failed.")]
    public static partial void ExecutorExceptionHandlerFailed(ILogger logger, Exception exception);
}
