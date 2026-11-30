#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of reliable provisional responses (RFC 3262): ids 2600-2649 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipReliableProvisionalsLog
{
    [LoggerMessage(EventId = 2600, EventName = "SipReliableProvisionalInvalidRSeq", Level = LogLevel.Warning,
        Message = "SIP session {CallId}: a reliable {StatusCode} without a valid RSeq is ignored.")]
    public static partial void InvalidRSeq(ILogger logger, string callId, int statusCode);

    [LoggerMessage(EventId = 2601, EventName = "SipReliableProvisionalMissingToTag", Level = LogLevel.Warning,
        Message = "SIP session {CallId}: a reliable {StatusCode} without a To tag is ignored.")]
    public static partial void MissingToTag(ILogger logger, string callId, int statusCode);

    [LoggerMessage(EventId = 2602, EventName = "SipReliableProvisionalOutOfOrder", Level = LogLevel.Warning,
        Message = "SIP session {CallId}: a reliable {StatusCode} out of order is ignored (expected RSeq {ExpectedRSeq}, got {RSeq}).")]
    public static partial void OutOfOrder(ILogger logger, string callId, int statusCode, uint expectedRSeq, uint rSeq);

    [LoggerMessage(EventId = 2603, EventName = "SipReliableProvisionalQueuedSendFailed", Level = LogLevel.Warning,
        Message = "SIP session {CallId}: a queued reliable provisional response could not be sent.")]
    public static partial void QueuedSendFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2604, EventName = "SipReliableProvisionalRetransmitFailed", Level = LogLevel.Warning,
        Message = "SIP session {CallId}: retransmitting a reliable provisional response failed.")]
    public static partial void RetransmitFailed(ILogger logger, Exception exception, string callId);

    [LoggerMessage(EventId = 2605, EventName = "SipReliableProvisionalNotAcknowledged", Level = LogLevel.Warning,
        Message = "SIP session {DialogId}: no PRACK for a reliable {StatusCode}.")]
    public static partial void NotAcknowledged(ILogger logger, Exception exception, SipDialogId dialogId, int statusCode);

    [LoggerMessage(EventId = 2606, EventName = "SipPrackRejected", Level = LogLevel.Warning,
        Message = "SIP session {DialogId}: the PRACK for RSeq {RSeq} got {StatusCode}.")]
    public static partial void PrackRejected(ILogger logger, SipDialogId dialogId, uint rSeq, int statusCode);

    [LoggerMessage(EventId = 2607, EventName = "SipReliableProvisionalEndFailed", Level = LogLevel.Warning,
        Message = "SIP session: ending after a reliable provisional response failure failed.")]
    public static partial void EndFailed(ILogger logger, Exception exception);
}
