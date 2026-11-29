#nullable enable

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip;

/// <summary>
/// The transport layer as the transaction layer uses it (RFC 3261 section 18). <see cref="SipTransportManager"/> is the
/// socket implementation; tests use an in-memory loop transport with loss, duplication, delay, and reordering.
/// </summary>
/// <remarks>
/// The transport works on bytes. Received messages reach the <see cref="ISipTransportSink"/> as raw bytes with their
/// <see cref="SipTransportSource"/>; the layer above parses them. Outgoing requests are encoded by the caller for the
/// route the transport picks (<see cref="SendRequestAsync{TState}"/>), so the top Via names the transport actually used.
/// </remarks>
internal interface ISipTransport : IAsyncDisposable
{
    /// <summary>Gets the bound listeners.</summary>
    IReadOnlyList<SipListener> Listeners { get; }

    /// <summary>Starts the receive loops; messages go to <paramref name="sink"/>. Called once.</summary>
    void Start(ISipTransportSink sink);

    /// <summary>
    /// Gets the host and port to advertise (Via sent-by, Contact) for traffic over <paramref name="protocol"/> toward
    /// <paramref name="destination"/>: the listener's public host, else its specific bound address, else the local address
    /// the operating system routes toward the destination. Never an unspecified address.
    /// </summary>
    SipAdvertisedAddress GetAdvertisedAddress(SipTransportProtocol protocol, IPAddress destination);

    /// <summary>
    /// Sends a request. For a UDP target, a request whose UDP encoding is at least the size threshold goes over TCP to the
    /// same address and port first and falls back to UDP when TCP fails, unless the target names its transport explicitly
    /// (RFC 3261 section 18.1.1). <paramref name="encoder"/> is called once per route tried, so the
    /// top Via names the transport, host, and port of that route.
    /// </summary>
    /// <returns>The route the request was handed to.</returns>
    /// <exception cref="SipTransportException">No route delivered the request.</exception>
    ValueTask<SipSendRoute> SendRequestAsync<TState>(
        SipSendTarget target,
        TState state,
        SipMessageEncoder<TState> encoder,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sends already encoded bytes (a response to a new destination, a stateless response, an ACK for a 2xx) to
    /// <paramref name="target"/>: a datagram from the target's listener (or one chosen for the destination), or over an open
    /// or new connection. No size switch.
    /// </summary>
    /// <exception cref="SipTransportException">The bytes could not be handed to a socket or connection.</exception>
    ValueTask<SipSendRoute> SendAsync(SipSendTarget target, ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>
    /// Sends bytes back where a message came from: over its connection, or as a datagram from the socket it arrived on to
    /// its source address (RFC 3261 section 18.2.2).
    /// </summary>
    /// <exception cref="SipTransportException">The connection has closed (<see cref="SipTransportError.ConnectionLost"/>) or the send failed.</exception>
    ValueTask SendToSourceAsync(SipTransportSource source, ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>Finds an open connection by its identifier (a registration flow, a dialog's connection).</summary>
    bool TryGetConnection(string connectionId, [NotNullWhen(true)] out SipStreamConnection? connection);

    /// <summary>
    /// Indexes an accepted connection under the sent-by of the top Via of its first request when that Via carries
    /// <c>;alias</c>, so our requests to that address reuse it (RFC 5923). On TLS only when the peer's certificate
    /// identifies <paramref name="sentByHost"/> (RFC 5923 section 5).
    /// </summary>
    /// <returns>True when the alias was added.</returns>
    bool TryAddAlias(SipStreamConnection connection, string sentByHost, int? sentByPort);

    /// <summary>Starts keep-alives for a registration flow (RFC 5626 section 4.4).</summary>
    SipKeepAlive StartKeepAlive(SipKeepAliveOptions options);
}

/// <summary>
/// Receives what the transport delivers upward. Methods run on a receive loop and must not block: the implementation
/// parses, matches transactions under short locks, and posts work to executors or bounded queues.
/// </summary>
internal interface ISipTransportSink
{
    /// <summary>
    /// Delivers one complete message: a whole datagram (keep-alives and STUN removed) or one framed stream message (head
    /// and Content-Length body). <paramref name="message"/> is valid only during the call; copy it to keep it.
    /// </summary>
    void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source);

    /// <summary>
    /// Reports a stream message that could not be framed. <paramref name="head"/> holds the header bytes received (possibly
    /// incomplete for <see cref="SipFramingError.HeadTooLarge"/>), so the sink can answer 400 or 513 through
    /// <see cref="ISipTransport.SendToSourceAsync"/> during the call when the head addresses a response. For every error
    /// but <see cref="SipFramingError.BodyTooLarge"/> the connection then closes after its queued writes drain; a too
    /// large body is discarded and the connection continues.
    /// </summary>
    void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source);

    /// <summary>
    /// Reports that a connection closed, so transactions, dialogs, and registrations pinned to it fail over or recover.
    /// Called once per connection, off the connection's receive loop lock.
    /// </summary>
    void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error);
}

/// <summary>
/// Encodes a message for the route the transport picked: the encoder writes the top Via with
/// <see cref="SipSendRoute.ViaTransport"/>, <see cref="SipSendRoute.SentByHost"/>, <see cref="SipSendRoute.SentByPort"/>,
/// and <c>;alias</c> when <see cref="SipSendRoute.AdvertiseAlias"/>, then the rest of the message.
/// </summary>
internal delegate void SipMessageEncoder<TState>(in SipSendRoute route, TState state, IBufferWriter<byte> destination);

/// <summary>
/// Where a received message came from: transport, listener, local and remote endpoints, and the connection for TCP and TLS.
/// </summary>
internal readonly struct SipTransportSource
{
    /// <summary>Creates a source.</summary>
    public SipTransportSource(
        SipTransportProtocol protocol,
        SipListener listener,
        IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint,
        SipStreamConnection? connection)
    {
        Protocol = protocol;
        Listener = listener;
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
        Connection = connection;
    }

    /// <summary>Gets the transport the message arrived on.</summary>
    public SipTransportProtocol Protocol { get; }

    /// <summary>Gets the listener the message arrived on (for an outbound connection, the listener it advertises).</summary>
    public SipListener Listener { get; }

    /// <summary>Gets the local endpoint the message arrived on.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Gets the remote endpoint: the datagram's source, or the connection's peer (the address <c>received</c> and <c>rport</c> report).</summary>
    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>Gets the connection for TCP and TLS, or null for UDP.</summary>
    public SipStreamConnection? Connection { get; }

    /// <summary>Gets the connection identifier, or null for UDP.</summary>
    public string? ConnectionId => Connection?.Id;

    /// <summary>Gets a value indicating whether the transport is reliable.</summary>
    public bool IsReliable => Protocol != SipTransportProtocol.Udp;
}

/// <summary>
/// A resolved next hop: transport, address, and the names the transport needs (TLS server name, alias lookup).
/// </summary>
internal readonly record struct SipSendTarget
{
    /// <summary>Creates a target.</summary>
    public SipSendTarget(SipTransportProtocol protocol, IPEndPoint endPoint)
    {
        Protocol = protocol;
        EndPoint = endPoint;
    }

    /// <summary>Gets the transport to use.</summary>
    public SipTransportProtocol Protocol { get; init; }

    /// <summary>Gets the destination address and port.</summary>
    public IPEndPoint EndPoint { get; init; }

    /// <summary>
    /// Gets the host of the target URI before resolution (the SIP domain), or null. It is the TLS server name (SNI) and the
    /// identity the server certificate must prove (RFC 5922 section 4), and a key for RFC 5923 aliases.
    /// </summary>
    public string? Host { get; init; }

    /// <summary>Gets a value indicating whether the target URI named its transport (<c>transport=udp</c>): no UDP to TCP switch.</summary>
    public bool TransportExplicit { get; init; }

    /// <summary>Gets the identifier of an open connection to prefer (a flow, a dialog's connection), or null.</summary>
    public string? ConnectionId { get; init; }

    /// <summary>Gets the listener to send datagrams from (responses leave from the socket the request arrived on), or null to choose one.</summary>
    public SipListener? Listener { get; init; }
}

/// <summary>
/// The route a message was sent on: what the top Via must say and where the bytes went.
/// </summary>
internal readonly struct SipSendRoute
{
    /// <summary>Creates a route.</summary>
    public SipSendRoute(
        SipTransportProtocol protocol,
        SipListener listener,
        string sentByHost,
        int sentByPort,
        bool advertiseAlias,
        IPEndPoint remoteEndPoint,
        SipStreamConnection? connection)
    {
        Protocol = protocol;
        Listener = listener;
        SentByHost = sentByHost;
        SentByPort = sentByPort;
        AdvertiseAlias = advertiseAlias;
        RemoteEndPoint = remoteEndPoint;
        Connection = connection;
    }

    /// <summary>Gets the transport used.</summary>
    public SipTransportProtocol Protocol { get; }

    /// <summary>Gets the Via transport token: <c>UDP</c>, <c>TCP</c>, or <c>TLS</c>.</summary>
    public string ViaTransport => SipTransportNames.ViaToken(Protocol);

    /// <summary>Gets the listener whose advertised address the route uses.</summary>
    public SipListener Listener { get; }

    /// <summary>Gets the Via sent-by host: never an unspecified address; IPv6 without brackets.</summary>
    public string SentByHost { get; }

    /// <summary>Gets the Via sent-by port.</summary>
    public int SentByPort { get; }

    /// <summary>Gets a value indicating whether the Via should carry <c>;alias</c> (a connection we opened; RFC 5923).</summary>
    public bool AdvertiseAlias { get; }

    /// <summary>Gets the destination.</summary>
    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>Gets the connection used for TCP and TLS, or null for UDP.</summary>
    public SipStreamConnection? Connection { get; }

    /// <summary>Gets a value indicating whether the route is reliable, so transactions do not retransmit (RFC 3261 section 17).</summary>
    public bool IsReliable => Protocol != SipTransportProtocol.Udp;
}

/// <summary>
/// The host and port advertised in Via and Contact for a listener and destination.
/// </summary>
/// <param name="Host">The host: a name or an IP address (IPv6 without brackets); never unspecified.</param>
/// <param name="Port">The port.</param>
/// <param name="Listener">The listener it belongs to.</param>
internal readonly record struct SipAdvertisedAddress(string Host, int Port, SipListener Listener);

/// <summary>
/// Why a stream message could not be framed.
/// </summary>
internal enum SipFramingError
{
    /// <summary>No error.</summary>
    None = 0,

    /// <summary>The head has no Content-Length, which streams require (RFC 3261 section 18.3). The connection closes.</summary>
    MissingContentLength = 1,

    /// <summary>The Content-Length value is not a non-negative decimal number in range. The connection closes.</summary>
    InvalidContentLength = 2,

    /// <summary>The head has more than one Content-Length (RFC 4475 3.3.9). The connection closes.</summary>
    MultipleContentLength = 3,

    /// <summary>The header block exceeds the message limit without an end. The connection closes.</summary>
    HeadTooLarge = 4,

    /// <summary>The head is valid but head plus body exceed the message limit; the body is discarded, the sink answers 513, the connection continues.</summary>
    BodyTooLarge = 5
}

/// <summary>
/// Why a connection closed.
/// </summary>
internal enum SipConnectionCloseReason
{
    /// <summary>The peer closed the connection.</summary>
    RemoteClosed = 0,

    /// <summary>A read or write failed.</summary>
    Error = 1,

    /// <summary>Unpinned and idle for the idle timeout.</summary>
    Idle = 2,

    /// <summary>An accepted connection sent no complete message within the first-message timeout, or a message did not complete in time.</summary>
    SlowSender = 3,

    /// <summary>Framing was lost.</summary>
    FramingError = 4,

    /// <summary>The peer did not read and the write queue limit was reached.</summary>
    WriteQueueFull = 5,

    /// <summary>A CRLF ping got no pong in time (RFC 5626 section 4.4.1).</summary>
    KeepAliveTimeout = 6,

    /// <summary>The receive buffer limit was reached.</summary>
    ReceiveLimit = 7,

    /// <summary>Closed locally (disposal, explicit close).</summary>
    Local = 8
}

/// <summary>
/// A transport failure: the error class (also used for telemetry) and a message.
/// </summary>
internal sealed class SipTransportException : IOException
{
    /// <summary>Creates the exception.</summary>
    public SipTransportException(SipTransportError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    /// <summary>Gets the error class.</summary>
    public SipTransportError Error { get; }
}

/// <summary>Transport name helpers.</summary>
internal static class SipTransportNames
{
    /// <summary>Gets the Via transport token (RFC 3261 section 20.42).</summary>
    public static string ViaToken(SipTransportProtocol protocol) => protocol switch
    {
        SipTransportProtocol.Udp => "UDP",
        SipTransportProtocol.Tcp => "TCP",
        SipTransportProtocol.Tls => "TLS",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null)
    };

    /// <summary>Gets the default port of a transport (RFC 3261 section 19.1.2): 5060, or 5061 for TLS.</summary>
    public static int DefaultPort(SipTransportProtocol protocol) => protocol == SipTransportProtocol.Tls ? 5061 : 5060;

    /// <summary>Maps the protocol to its telemetry value.</summary>
    public static SipTelemetryTransport ToTelemetry(SipTransportProtocol protocol) => protocol switch
    {
        SipTransportProtocol.Udp => SipTelemetryTransport.Udp,
        SipTransportProtocol.Tcp => SipTelemetryTransport.Tcp,
        _ => SipTelemetryTransport.Tls
    };
}
