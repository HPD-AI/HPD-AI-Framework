#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of REFER (RFC 3515): ids 2700-2749 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipReferLog
{
    [LoggerMessage(EventId = 2700, EventName = "SipReferNotifyNotSipfrag", Level = LogLevel.Warning,
        Message = "SIP REFER {DialogId} id={SubscriptionId}: the NOTIFY body is not a sipfrag status line.")]
    public static partial void NotifyNotSipfrag(ILogger logger, SipDialogId dialogId, uint subscriptionId);

    [LoggerMessage(EventId = 2701, EventName = "SipReferNotifyFailed", Level = LogLevel.Warning,
        Message = "SIP REFER {DialogId} id={SubscriptionId}: the NOTIFY failed; the subscription ends.")]
    public static partial void NotifyFailed(ILogger logger, Exception exception, SipDialogId dialogId, uint subscriptionId);

    [LoggerMessage(EventId = 2702, EventName = "SipReferNotifyRejected", Level = LogLevel.Warning,
        Message = "SIP REFER {DialogId} id={SubscriptionId}: the NOTIFY got {StatusCode}; the subscription ends (RFC 6665 section 4.2.2).")]
    public static partial void NotifyRejected(ILogger logger, SipDialogId dialogId, uint subscriptionId, int statusCode);
}
