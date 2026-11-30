#nullable enable

using System.Net;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>Log events of the transports: ids 2200-2299 (see <see cref="SipLogCategories"/>).</summary>
internal static partial class SipTransportLog
{
    [LoggerMessage(EventId = 2200, EventName = "SipUdpMessageHandlerFailed", Level = LogLevel.Warning,
        Message = "SIP UDP listener {ListenerId}: the message handler failed; the listener keeps receiving.")]
    public static partial void UdpMessageHandlerFailed(ILogger logger, Exception exception, string listenerId);

    [LoggerMessage(EventId = 2201, EventName = "SipTlsInboundHandshakeFailed", Level = LogLevel.Warning,
        Message = "SIP TLS listener {ListenerId}: the handshake with {RemoteEndPoint} failed.")]
    public static partial void TlsInboundHandshakeFailed(ILogger logger, Exception exception, string listenerId, EndPoint? remoteEndPoint);

    [LoggerMessage(EventId = 2202, EventName = "SipTlsCertificateRejected", Level = LogLevel.Warning,
        Message = "SIP TLS: the certificate of {RemoteEndPoint} does not validate for '{TlsHost}'.")]
    public static partial void TlsCertificateRejected(ILogger logger, Exception exception, IPEndPoint remoteEndPoint, string tlsHost);

    [LoggerMessage(EventId = 2203, EventName = "SipTlsOutboundHandshakeFailed", Level = LogLevel.Warning,
        Message = "SIP TLS: the handshake with {RemoteEndPoint} ('{TlsHost}') failed.")]
    public static partial void TlsOutboundHandshakeFailed(ILogger logger, Exception exception, IPEndPoint remoteEndPoint, string tlsHost);
}
