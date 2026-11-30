#nullable enable

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Diagnostics;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>
/// SIP over TLS (RFC 3261 section 26.2) with <see cref="SslStream"/>.
/// </summary>
/// <remarks>
/// <para>
/// Client: the SNI host name is the SIP domain of the target (RFC 5922 section 4; libre
/// <c>re/tls/openssl/tls.c:1264</c>; pjsip <c>pj/sip_transport_tls.c:1440-1465</c>), not the resolved address. The default
/// validation requires a chain to a trusted root (or to the configured chain policy's trust store) and an identity match
/// per <see cref="SipTlsIdentity"/>; wildcards are accepted unless <see cref="SipTlsClientOptions.RequireRfc5922Identity"/>
/// (pjsip only logs them, <c>pj/sip_transport_tls.c:2259-2326</c>). Revocation is not checked by default, client certificates
/// are offered when configured, and a custom validation callback replaces the default.
/// </para>
/// <para>
/// Server: a certificate (sent with its chain) or an SNI selection callback; client certificates requested only when
/// required (mutual TLS trunks), validated by a callback or against the chain policy. Protocol versions are left to the
/// operating system (TLS 1.2 and 1.3) unless configured. Handshakes are bounded by their timeouts; a handshake failure or
/// a rejected certificate is counted, emitted as telemetry, and logged as a warning.
/// </para>
/// </remarks>
internal sealed class SipTlsTransport : SipStreamTransport
{
    private readonly SslStreamCertificateContext? serverContext;
    private readonly ILogger logger;

    private SipTlsTransport(SipListener? listener, Socket? listenSocket, SipConnectionManager connections, SipTransportOptions options)
        : base(SipTransportProtocol.Tls, listener, listenSocket, connections, options)
    {
        logger = options.LoggerFactory.CreateLogger(SipLogCategories.TlsTransport);
        if (listener?.Options.Tls is { Certificate: { } certificate })
        {
            serverContext = SslStreamCertificateContext.Create(certificate, additionalCertificates: null, offline: true);
        }
    }

    /// <summary>Binds a TLS listener for <paramref name="listenerOptions"/>.</summary>
    /// <exception cref="SocketException">The endpoint could not be bound.</exception>
    public static SipTlsTransport Bind(string id, SipListenerOptions listenerOptions, SipConnectionManager connections, SipTransportOptions options)
    {
        Socket socket = BindListener(listenerOptions, options.ListenBacklog, out IPEndPoint bound);
        try
        {
            return new SipTlsTransport(new SipListener(id, listenerOptions, bound), socket, connections, options);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Creates a TLS transport that only opens connections (no TLS listener configured).</summary>
    public static SipTlsTransport CreateConnector(SipConnectionManager connections, SipTransportOptions options) =>
        new(null, null, connections, options);

    /// <inheritdoc />
    protected override async ValueTask<(Stream Stream, X509Certificate2? PeerCertificate)> AuthenticateInboundAsync(Socket socket, CancellationToken cancellationToken)
    {
        SipTlsServerOptions tls = Listener!.Options.Tls!;
        var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
        try
        {
            var authentication = new SslServerAuthenticationOptions
            {
                ClientCertificateRequired = tls.RequireClientCertificate,
                EnabledSslProtocols = tls.Protocols,
                RemoteCertificateValidationCallback = tls.ClientCertificateValidation ?? DefaultClientValidation(tls.RequireClientCertificate)
            };

            if (serverContext is not null)
            {
                authentication.ServerCertificateContext = serverContext;
            }
            else
            {
                authentication.ServerCertificateSelectionCallback = tls.CertificateSelection;
            }

            if (tls.ChainPolicy is { } policy)
            {
                authentication.CertificateChainPolicy = policy.Clone();
            }
            else
            {
                authentication.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;
            }

            using var timeout = new CancellationTokenSource(tls.HandshakeTimeout, Options.TimeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            await ssl.AuthenticateAsServerAsync(authentication, linked.Token).ConfigureAwait(false);
            X509Certificate2? peer = ssl.RemoteCertificate is { } remote ? SipTlsIdentity.AsCertificate2(remote) : null;
            return (ssl, peer);
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException or OperationCanceledException or SocketException)
        {
            SipTransportLog.TlsInboundHandshakeFailed(logger, exception, Listener!.Id, socket.RemoteEndPoint);
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    protected override async ValueTask<(Stream Stream, X509Certificate2? PeerCertificate, string? TlsHost)> AuthenticateOutboundAsync(
        Socket socket,
        SipSendTarget target,
        CancellationToken cancellationToken)
    {
        SipTlsClientOptions tls = Options.TlsClient;
        string identity = target.Host is { Length: > 0 } host ? host.Trim('[', ']') : target.EndPoint.Address.ToString();
        bool rejected = false;
        RemoteCertificateValidationCallback validation = (sender, certificate, chain, errors) =>
        {
            bool accepted = tls.ServerCertificateValidation is { } custom
                ? custom(sender, certificate, chain, errors)
                : SipTlsIdentity.ValidateServer(certificate, errors, identity, tls.RequireRfc5922Identity);
            rejected = !accepted;
            return accepted;
        };

        var authentication = new SslClientAuthenticationOptions
        {
            TargetHost = identity,
            ClientCertificates = tls.ClientCertificates,
            EnabledSslProtocols = tls.Protocols,
            RemoteCertificateValidationCallback = validation
        };

        if (tls.ChainPolicy is { } policy)
        {
            X509ChainPolicy clone = policy.Clone();
            clone.RevocationMode = tls.Revocation;
            authentication.CertificateChainPolicy = clone;
        }
        else
        {
            authentication.CertificateRevocationCheckMode = tls.Revocation;
        }

        var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
        try
        {
            using var timeout = new CancellationTokenSource(tls.HandshakeTimeout, Options.TimeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, Lifetime);
            await ssl.AuthenticateAsClientAsync(authentication, linked.Token).ConfigureAwait(false);
            X509Certificate2? peer = ssl.RemoteCertificate is { } remote ? SipTlsIdentity.AsCertificate2(remote) : null;
            return (ssl, peer, identity);
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException or OperationCanceledException or SocketException)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            SipTransportError error = rejected ? SipTransportError.TlsCertificateRejected : SipTransportError.TlsHandshakeFailed;
            Interlocked.Increment(ref Connections.Counters.TlsHandshakeFailures);
            Connections.EmitFailure(Protocol, error);
            if (rejected)
            {
                SipTransportLog.TlsCertificateRejected(logger, exception, target.EndPoint, identity);
            }
            else
            {
                SipTransportLog.TlsOutboundHandshakeFailed(logger, exception, target.EndPoint, identity);
            }

            throw new SipTransportException(
                error,
                rejected ? $"The TLS certificate of {target.EndPoint} was rejected for '{identity}'." : $"The TLS handshake with {target.EndPoint} failed.",
                exception);
        }
    }

    private static RemoteCertificateValidationCallback? DefaultClientValidation(bool required)
    {
        if (!required)
        {
            return null;
        }

        // A client certificate is required: it must be present and chain to a trusted root (or the policy's store). Name
        // checks do not apply to clients; RFC 5923 aliases check the identity separately.
        return static (_, certificate, _, errors) =>
            certificate is not null &&
            (errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateChainErrors)) == 0;
    }
}
