#nullable enable

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip;

/// <summary>
/// A stream transport (TCP, TLS; a WebSocket transport would be one more): an optional listening socket with its accept
/// loop, and outbound connects. Connections are handed to the <see cref="SipConnectionManager"/>.
/// </summary>
internal abstract class SipStreamTransport : IAsyncDisposable
{
    private readonly Socket? listenSocket;
    private readonly CancellationTokenSource lifetime = new();
    private Task acceptLoop = Task.CompletedTask;
    private int disposed;

    /// <summary>Creates the transport.</summary>
    /// <param name="protocol">TCP or TLS.</param>
    /// <param name="listener">The listener, or null for a transport that only connects out.</param>
    /// <param name="listenSocket">The bound listening socket, or null.</param>
    /// <param name="connections">The connection manager.</param>
    /// <param name="options">Transport options.</param>
    protected SipStreamTransport(
        SipTransportProtocol protocol,
        SipListener? listener,
        Socket? listenSocket,
        SipConnectionManager connections,
        SipTransportOptions options)
    {
        Protocol = protocol;
        Listener = listener;
        this.listenSocket = listenSocket;
        Connections = connections;
        Options = options;
        if (listener is not null)
        {
            listener.Stream = this;
        }
    }

    /// <summary>Gets the transport.</summary>
    public SipTransportProtocol Protocol { get; }

    /// <summary>Gets the listener, or null for a connect-only transport.</summary>
    public SipListener? Listener { get; }

    /// <summary>Gets the connection manager.</summary>
    protected SipConnectionManager Connections { get; }

    /// <summary>Gets the transport options.</summary>
    protected SipTransportOptions Options { get; }

    /// <summary>Gets a token cancelled at disposal.</summary>
    protected CancellationToken Lifetime => lifetime.Token;

    /// <summary>Binds and listens a stream socket for <paramref name="options"/>.</summary>
    protected static Socket BindListener(SipListenerOptions options, int backlog, out IPEndPoint bound)
    {
        var socket = new Socket(options.EndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (options.EndPoint.AddressFamily == AddressFamily.InterNetworkV6)
            {
                socket.DualMode = false;
            }

            socket.Bind(options.EndPoint);
            socket.Listen(backlog);
            bound = (IPEndPoint)socket.LocalEndPoint!;
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Starts accepting connections when the transport has a listener.</summary>
    public void Start()
    {
        if (listenSocket is not null)
        {
            acceptLoop = AcceptLoopAsync(listenSocket);
        }
    }

    /// <summary>
    /// Opens a connection to <paramref name="target"/>: connects (bound to the listener's specific address, ephemeral port), authenticates for TLS, and returns the connection unstarted and unregistered.
    /// </summary>
    /// <param name="target">The destination.</param>
    /// <param name="advertised">The listener the connection advertises in Via and Contact.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <exception cref="SipTransportException">The connect or the handshake failed.</exception>
    public async Task<SipStreamConnection> ConnectAsync(SipSendTarget target, SipListener advertised, CancellationToken cancellationToken)
    {
        IPEndPoint remote = SipLocalAddresses.Normalize(target.EndPoint);
        var socket = new Socket(remote.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (Listener is { IsWildcard: false } bound && bound.AddressFamily == remote.AddressFamily)
            {
                socket.Bind(new IPEndPoint(bound.BoundEndPoint.Address, 0));
            }

            using (var connectTimeout = new CancellationTokenSource(Options.ConnectTimeout, Options.TimeProvider))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectTimeout.Token, lifetime.Token))
            {
                try
                {
                    await socket.ConnectAsync(remote, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new SipTransportException(SipTransportError.ConnectFailed, $"{Protocol} connect to {remote} timed out.");
                }
                catch (SocketException exception)
                {
                    throw new SipTransportException(SipTransportError.ConnectFailed, $"{Protocol} connect to {remote} failed: {exception.SocketErrorCode}.", exception);
                }
            }

            var local = (IPEndPoint)socket.LocalEndPoint!;
            (Stream stream, X509Certificate2? certificate, string? tlsHost) = await AuthenticateOutboundAsync(socket, target, cancellationToken).ConfigureAwait(false);
            return new SipStreamConnection(
                Connections,
                Options,
                Protocol,
                advertised,
                stream,
                socket,
                SipLocalAddresses.Normalize(local),
                remote,
                isInbound: false,
                tlsHost,
                certificate);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Wraps an accepted socket: the plain stream for TCP, a server-authenticated <see cref="System.Net.Security.SslStream"/> for TLS.</summary>
    protected abstract ValueTask<(Stream Stream, X509Certificate2? PeerCertificate)> AuthenticateInboundAsync(Socket socket, CancellationToken cancellationToken);

    /// <summary>Wraps a connected socket: the plain stream for TCP, a client-authenticated <see cref="System.Net.Security.SslStream"/> for TLS.</summary>
    /// <exception cref="SipTransportException">The handshake failed or the certificate was rejected.</exception>
    protected abstract ValueTask<(Stream Stream, X509Certificate2? PeerCertificate, string? TlsHost)> AuthenticateOutboundAsync(
        Socket socket,
        SipSendTarget target,
        CancellationToken cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        lifetime.Cancel();
        listenSocket?.Dispose();
        try
        {
            await acceptLoop.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        lifetime.Dispose();
    }

    private async Task AcceptLoopAsync(Socket listening)
    {
        await Task.Yield();
        CancellationToken token = lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await listening.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (!token.IsCancellationRequested)
            {
                Interlocked.Increment(ref Connections.Counters.AcceptErrors);
                continue;
            }

            _ = HandleAcceptedAsync(accepted, token);
        }
    }

    private async Task HandleAcceptedAsync(Socket accepted, CancellationToken token)
    {
        IPEndPoint? remote = accepted.RemoteEndPoint is IPEndPoint endPoint ? SipLocalAddresses.Normalize(endPoint) : null;
        if (remote is null || !Connections.TryReserve(remote.Address))
        {
            Interlocked.Increment(ref Connections.Counters.ConnectionsRefused);
            Connections.EmitFailure(Protocol, SipTransportError.ConnectionLimit);
            accepted.Dispose();
            return;
        }

        bool handedOver = false;
        try
        {
            accepted.NoDelay = true;
            var local = SipLocalAddresses.Normalize((IPEndPoint)accepted.LocalEndPoint!);
            (Stream stream, X509Certificate2? certificate) = await AuthenticateInboundAsync(accepted, token).ConfigureAwait(false);
            var connection = new SipStreamConnection(
                Connections,
                Options,
                Protocol,
                Listener!,
                stream,
                accepted,
                local,
                remote,
                isInbound: true,
                tlsHost: null,
                certificate);
            handedOver = true;
            Connections.AddAccepted(connection);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException or System.Security.Authentication.AuthenticationException or SipTransportException)
        {
            if (Protocol == SipTransportProtocol.Tls && !token.IsCancellationRequested)
            {
                Interlocked.Increment(ref Connections.Counters.TlsHandshakeFailures);
                Connections.EmitFailure(Protocol, SipTransportError.TlsHandshakeFailed);
            }
        }
        finally
        {
            if (!handedOver)
            {
                Connections.Release(remote.Address);
                accepted.Dispose();
            }
        }
    }
}

/// <summary>
/// SIP over TCP (RFC 3261 section 18.3): accepted and opened connections carry Content-Length framed messages.
/// </summary>
internal sealed class SipTcpTransport : SipStreamTransport
{
    private SipTcpTransport(SipListener? listener, Socket? listenSocket, SipConnectionManager connections, SipTransportOptions options)
        : base(SipTransportProtocol.Tcp, listener, listenSocket, connections, options)
    {
    }

    /// <summary>Binds a TCP listener for <paramref name="listenerOptions"/>.</summary>
    /// <exception cref="SocketException">The endpoint could not be bound.</exception>
    public static SipTcpTransport Bind(string id, SipListenerOptions listenerOptions, SipConnectionManager connections, SipTransportOptions options)
    {
        Socket socket = BindListener(listenerOptions, options.ListenBacklog, out IPEndPoint bound);
        return new SipTcpTransport(new SipListener(id, listenerOptions, bound), socket, connections, options);
    }

    /// <summary>Creates a TCP transport that only opens connections (no TCP listener configured).</summary>
    public static SipTcpTransport CreateConnector(SipConnectionManager connections, SipTransportOptions options) =>
        new(null, null, connections, options);

    /// <inheritdoc />
    protected override ValueTask<(Stream Stream, X509Certificate2? PeerCertificate)> AuthenticateInboundAsync(Socket socket, CancellationToken cancellationToken) =>
        ValueTask.FromResult<(Stream, X509Certificate2?)>((new NetworkStream(socket, ownsSocket: true), null));

    /// <inheritdoc />
    protected override ValueTask<(Stream Stream, X509Certificate2? PeerCertificate, string? TlsHost)> AuthenticateOutboundAsync(
        Socket socket,
        SipSendTarget target,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<(Stream, X509Certificate2?, string?)>((new NetworkStream(socket, ownsSocket: true), null, null));
}
