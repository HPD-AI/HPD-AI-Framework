#nullable enable

using System.Net;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of the message trace: ids 2900-2999 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipTraceLog
{
    [LoggerMessage(EventId = 2900, EventName = "SipMessage", Level = LogLevel.Trace,
        Message = "SIP {Direction} {Protocol} {RemoteEndPoint} (local {LocalEndPoint}, connection {ConnectionId}, error {Error}):\n{SipMessage}")]
    public static partial void Message(
        ILogger logger,
        SipTraceDirection direction,
        SipTransportProtocol protocol,
        IPEndPoint remoteEndPoint,
        IPEndPoint? localEndPoint,
        string? connectionId,
        string? error,
        string sipMessage);

    [LoggerMessage(EventId = 2901, EventName = "SipTraceHandlerFailed", Level = LogLevel.Warning,
        Message = "The SIP trace handler failed; further failures are not reported.")]
    public static partial void HandlerFailed(ILogger logger, Exception exception);
}
