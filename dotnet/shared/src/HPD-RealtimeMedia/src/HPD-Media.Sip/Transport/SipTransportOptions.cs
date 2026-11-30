#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Media.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Media.Sip;

/// <summary>
/// Configures one SIP listener: a UDP socket, or a TCP or TLS listening socket (RFC 3261 section 18).
/// </summary>
/// <remarks>
/// A stack has any number of listeners, IPv4 and IPv6. A wildcard IPv6 listener is not dual-mode: IPv4 needs its own
/// listener, so each listener knows the address it advertises.
/// </remarks>
public sealed record SipListenerOptions
{
    /// <summary>Gets the transport of the listener.</summary>
    public required SipTransportProtocol Protocol { get; init; }

    /// <summary>
    /// Gets the local endpoint to bind. A specific address is advertised as is; a wildcard address (<c>0.0.0.0</c>,
    /// <c>::</c>) advertises the local address the operating system routes toward each destination. Port 0 binds an
    /// ephemeral port.
    /// </summary>
    public IPEndPoint EndPoint { get; init; } = new(IPAddress.Any, 5060);

    /// <summary>
    /// Gets the host advertised in Via and Contact instead of the bound or routed address (a public address or name
    /// in front of a one-to-one NAT), or null. Never an unspecified address.
    /// </summary>
    public string? PublicHost { get; init; }

    /// <summary>Gets the port advertised in Via and Contact instead of the bound port, or null.</summary>
    public int? PublicPort { get; init; }

    /// <summary>Gets the TLS server configuration; required when <see cref="Protocol"/> is <see cref="SipTransportProtocol.Tls"/>.</summary>
    public SipTlsServerOptions? Tls { get; init; }

    /// <summary>The port TLS takes when the other transports are on 5060 (RFC 3261 section 26.2: <c>sips:</c> defaults to 5061).</summary>
    private const int DefaultTlsPort = 5061;

    /// <summary>
    /// Builds one listener per transport on one address: <c>Many(new IPEndPoint(IPAddress.Any, 5060), Udp, Tcp)</c> listens for
    /// UDP and TCP on port 5060. For TLS use the overload that takes the TLS server options.
    /// </summary>
    /// <param name="endPoint">The address and port every listener binds.</param>
    /// <param name="protocols">The transports, each at most once; at least one.</param>
    /// <returns>The listeners, in the order of <paramref name="protocols"/>.</returns>
    /// <exception cref="ArgumentException">No transport, a transport listed twice, an undefined transport, or TLS without TLS server options.</exception>
    public static IReadOnlyList<SipListenerOptions> Many(IPEndPoint endPoint, params SipTransportProtocol[] protocols) =>
        Create(endPoint, null, null, protocols);

    /// <summary>
    /// Builds one listener per transport on one address, TLS included. TLS listens on 5061 when the address's port is 5060
    /// (the default SIP ports), and on the same port otherwise; TCP and TLS cannot share a port, so a port other than 5060
    /// or 0 with both needs the overload that takes the TLS port.
    /// </summary>
    /// <param name="endPoint">The address and port the listeners bind.</param>
    /// <param name="tls">The TLS server options of the TLS listener.</param>
    /// <param name="protocols">The transports, each at most once; at least one.</param>
    /// <returns>The listeners, in the order of <paramref name="protocols"/>.</returns>
    /// <exception cref="ArgumentException">No transport, a transport listed twice, an undefined transport, or TCP and TLS on one port.</exception>
    public static IReadOnlyList<SipListenerOptions> Many(IPEndPoint endPoint, SipTlsServerOptions tls, params SipTransportProtocol[] protocols)
    {
        ArgumentNullException.ThrowIfNull(tls);
        return Create(endPoint, tls, null, protocols);
    }

    /// <summary>Builds one listener per transport on one address, with TLS on <paramref name="tlsPort"/>.</summary>
    /// <param name="endPoint">The address and port the listeners other than TLS bind.</param>
    /// <param name="tls">The TLS server options of the TLS listener.</param>
    /// <param name="tlsPort">The port of the TLS listener, 0 for an ephemeral port.</param>
    /// <param name="protocols">The transports, each at most once; at least one.</param>
    /// <returns>The listeners, in the order of <paramref name="protocols"/>.</returns>
    /// <exception cref="ArgumentException">No transport, a transport listed twice, an undefined transport, or TCP and TLS on one port.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tlsPort"/> is not a port.</exception>
    public static IReadOnlyList<SipListenerOptions> Many(IPEndPoint endPoint, SipTlsServerOptions tls, int tlsPort, params SipTransportProtocol[] protocols)
    {
        ArgumentNullException.ThrowIfNull(tls);
        ArgumentOutOfRangeException.ThrowIfNegative(tlsPort);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tlsPort, IPEndPoint.MaxPort);
        return Create(endPoint, tls, tlsPort, protocols);
    }

    private static SipListenerOptions[] Create(IPEndPoint endPoint, SipTlsServerOptions? tls, int? tlsPort, SipTransportProtocol[] protocols)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        ArgumentNullException.ThrowIfNull(protocols);
        if (protocols.Length == 0)
        {
            throw new ArgumentException("Name at least one transport.", nameof(protocols));
        }

        bool tcp = false;
        bool hasTls = false;
        for (int i = 0; i < protocols.Length; i++)
        {
            SipTransportProtocol protocol = protocols[i];
            if (!Enum.IsDefined(protocol))
            {
                throw new ArgumentException($"Unknown SIP transport protocol {protocol}.", nameof(protocols));
            }

            if (Array.IndexOf(protocols, protocol) != i)
            {
                throw new ArgumentException($"{protocol} is listed twice; one address takes one listener per transport.", nameof(protocols));
            }

            tcp |= protocol == SipTransportProtocol.Tcp;
            hasTls |= protocol == SipTransportProtocol.Tls;
        }

        if (hasTls && tls is null)
        {
            throw new ArgumentException("A TLS listener needs TLS server options; use the overload that takes them.", nameof(protocols));
        }

        if (!hasTls && tls is not null)
        {
            throw new ArgumentException("TLS server options were given but TLS is not one of the transports.", nameof(tls));
        }

        int port = tlsPort ?? (endPoint.Port == 5060 ? DefaultTlsPort : endPoint.Port);
        if (hasTls && tcp && port == endPoint.Port && port != 0)
        {
            throw new ArgumentException(
                $"TCP and TLS cannot both listen on port {port}: pass a TLS port, or use port 5060 so TLS takes 5061.", nameof(protocols));
        }

        var listeners = new SipListenerOptions[protocols.Length];
        for (int i = 0; i < protocols.Length; i++)
        {
            listeners[i] = protocols[i] == SipTransportProtocol.Tls
                ? new SipListenerOptions { Protocol = SipTransportProtocol.Tls, EndPoint = new IPEndPoint(endPoint.Address, port), Tls = tls }
                : new SipListenerOptions { Protocol = protocols[i], EndPoint = endPoint };
        }

        return listeners;
    }

    internal void Validate(string parameterName)
    {
        if (!Enum.IsDefined(Protocol))
        {
            throw new ArgumentException($"Unknown SIP transport protocol {Protocol}.", parameterName);
        }

        ArgumentNullException.ThrowIfNull(EndPoint, $"{parameterName}.{nameof(EndPoint)}");
        if (EndPoint.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException("A SIP listener binds an IPv4 or IPv6 address.", parameterName);
        }

        if (EndPoint.Address.IsIPv4MappedToIPv6)
        {
            throw new ArgumentException("A SIP listener binds an IPv4 address as IPv4, not as an IPv4-mapped IPv6 address.", parameterName);
        }

        if (SipLocalAddresses.IsMulticastOrBroadcast(EndPoint.Address))
        {
            throw new ArgumentException("A SIP listener cannot bind a multicast or broadcast address.", parameterName);
        }

        if (PublicHost is not null)
        {
            if (string.IsNullOrWhiteSpace(PublicHost) || PublicHost.AsSpan().IndexOfAny(" \t\r\n;,<>\"") >= 0)
            {
                throw new ArgumentException("The public host must be a host name or an IP address.", parameterName);
            }

            if (IPAddress.TryParse(PublicHost.AsSpan().Trim("[]"), out IPAddress? publicAddress) &&
                (SipLocalAddresses.IsUnspecified(publicAddress) || SipLocalAddresses.IsMulticastOrBroadcast(publicAddress)))
            {
                throw new ArgumentException("The public host must not be an unspecified, multicast, or broadcast address.", parameterName);
            }
        }

        if (PublicPort is { } port && (port < 1 || port > IPEndPoint.MaxPort))
        {
            throw new ArgumentOutOfRangeException(parameterName, PublicPort, "The public port must be between 1 and 65535.");
        }

        if (Protocol == SipTransportProtocol.Tls)
        {
            if (Tls is null)
            {
                throw new ArgumentException("A TLS listener needs TLS server options.", parameterName);
            }

            Tls.Validate(parameterName);
        }
        else if (Tls is not null)
        {
            throw new ArgumentException("TLS server options apply only to a TLS listener.", parameterName);
        }
    }
}

/// <summary>
/// A bound SIP listener: its transport, the endpoint it listens on, and what it advertises in Via and Contact.
/// </summary>
public sealed class SipListener
{
    internal SipListener(string id, SipListenerOptions options, IPEndPoint boundEndPoint)
    {
        Id = id;
        Options = options;
        Protocol = options.Protocol;
        BoundEndPoint = boundEndPoint;
        PublicHost = options.PublicHost is { } host ? host.Trim('[', ']') : null;
        AdvertisedPort = options.PublicPort ?? boundEndPoint.Port;
        IsWildcard = SipLocalAddresses.IsUnspecified(boundEndPoint.Address);
    }

    /// <summary>Gets an identifier of the listener, unique within its stack (for example <c>udp-0</c>).</summary>
    public string Id { get; }

    /// <summary>Gets the transport of the listener.</summary>
    public SipTransportProtocol Protocol { get; }

    /// <summary>Gets the endpoint the listener is bound to, with the port the operating system assigned for port 0.</summary>
    public IPEndPoint BoundEndPoint { get; }

    /// <summary>Gets the address family of the listener.</summary>
    public AddressFamily AddressFamily => BoundEndPoint.AddressFamily;

    /// <summary>Gets the configured public host (without IPv6 brackets), or null when the bound or routed address is advertised.</summary>
    public string? PublicHost { get; }

    /// <summary>Gets the port advertised in Via and Contact: the configured public port, else the bound port.</summary>
    public int AdvertisedPort { get; }

    /// <summary>Gets a value indicating whether the listener is bound to the wildcard address of its family.</summary>
    public bool IsWildcard { get; }

    /// <summary>Gets the options the listener was created from.</summary>
    public SipListenerOptions Options { get; }

    /// <summary>Gets a value indicating whether the transport is reliable (TCP, TLS), so transactions do not retransmit.</summary>
    public bool IsReliable => Protocol != SipTransportProtocol.Udp;

    internal SipUdpTransport? Udp { get; set; }

    internal SipStreamTransport? Stream { get; set; }

    /// <inheritdoc />
    public override string ToString() => $"{Id} {Protocol} {BoundEndPoint}";
}

/// <summary>
/// When a registration flow sends keep-alives (RFC 5626 section 3.5).
/// </summary>
public enum SipKeepAliveMode
{
    /// <summary>
    /// CRLF pings on registration-pinned TCP and TLS connections; CRLF every 30 s on UDP when the registrar saw a
    /// different source address than the one in our Via (NAT); STUN Binding at the Flow-Timer interval when RFC 5626
    /// outbound is negotiated.
    /// </summary>
    Auto = 0,

    /// <summary>Keep-alives on every flow, behind NAT or not.</summary>
    Always = 1,

    /// <summary>No keep-alives are sent; received pings are still answered.</summary>
    Never = 2
}

/// <summary>
/// The configuration of the transport layer: listeners, TLS client settings, limits, keep-alive intervals, and the clock.
/// </summary>
/// <remarks>
/// The stack builds it from its options; every value is validated once by <see cref="Validate"/>. Defaults follow the
/// stack options and the references cited on each property.
/// </remarks>
internal sealed record SipTransportOptions
{
    /// <summary>Gets the listeners to bind.</summary>
    public required IReadOnlyList<SipListenerOptions> Listeners { get; init; }

    /// <summary>Gets the TLS client settings for connections the transport opens.</summary>
    public SipTlsClientOptions TlsClient { get; init; } = new();

    /// <summary>Gets the largest SIP message accepted on a stream (head plus body); larger bodies are discarded and answered 513.</summary>
    public int MaxMessageBytes { get; init; } = 65_535;

    /// <summary>Gets the maximum number of open TCP and TLS connections.</summary>
    public int MaxConnections { get; init; } = 1_024;

    /// <summary>Gets the maximum number of open connections to or from one remote IP address.</summary>
    public int MaxConnectionsPerRemoteAddress { get; init; } = 32;

    /// <summary>Gets the size limit of a connection's receive buffer (the framer); at least <see cref="MaxMessageBytes"/>.</summary>
    public int MaxConnectionReceiveBytes { get; init; } = 128 * 1024;

    /// <summary>Gets the bytes a connection may have queued for sending; a peer that does not read is disconnected.</summary>
    public int MaxConnectionWriteQueueBytes { get; init; } = 1024 * 1024;

    /// <summary>Gets the listen backlog of TCP and TLS listeners.</summary>
    public int ListenBacklog { get; init; } = 128;

    /// <summary>Gets the encoded size at or above which a request for a UDP target goes over TCP first (RFC 3261 section 18.1.1).</summary>
    public int UdpSizeThreshold { get; init; } = 1300;

    /// <summary>Gets a value indicating whether large requests switch from UDP to TCP.</summary>
    public bool SwitchLargeRequestsToTcp { get; init; } = true;

    /// <summary>Gets a value indicating whether our Via on connections we open carries <c>;alias</c> (RFC 5923).</summary>
    public bool AdvertiseAlias { get; init; } = true;

    /// <summary>Gets the send idleness after which a pinned TCP or TLS connection sends a CRLF ping (RFC 5626 section 4.4.1).</summary>
    public TimeSpan StreamKeepAliveInterval { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>Gets how long a CRLF ping waits for its pong before the connection fails (<c>re/sip/transp.c:315-337</c>).</summary>
    public TimeSpan StreamKeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the interval of CRLF keep-alives on UDP registration flows.</summary>
    public TimeSpan UdpKeepAliveInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets a value indicating whether STUN Binding requests on a SIP UDP port are answered (RFC 5626 section 8).</summary>
    public bool RespondToStunBindingRequests { get; init; } = true;

    /// <summary>Gets the idle time after which an unpinned connection we opened closes (<c>pjinc/sip_config.h:707</c>).</summary>
    public TimeSpan OutboundIdleTimeout { get; init; } = TimeSpan.FromSeconds(33);

    /// <summary>Gets the idle time after which an unpinned accepted connection closes (<c>pjinc/sip_config.h:720</c>).</summary>
    public TimeSpan InboundIdleTimeout { get; init; } = TimeSpan.FromSeconds(600);

    /// <summary>Gets how long an accepted connection has to deliver its first complete SIP message (<c>re/sip/transp.c:35-41, 725</c>).</summary>
    public TimeSpan FirstMessageTimeout { get; init; } = TimeSpan.FromSeconds(32);

    /// <summary>Gets how long a started message may take to arrive in full before the connection closes (slow-sender protection).</summary>
    public TimeSpan MessageCompletionTimeout { get; init; } = TimeSpan.FromSeconds(32);

    /// <summary>Gets how long a TCP connect may take.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets how long closing waits for queued writes to drain.</summary>
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how long a routed local address stays cached per destination prefix.</summary>
    public TimeSpan LocalAddressCacheLifetime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the telemetry emitters for transport failures, or null.</summary>
    public SipTelemetryEmitters? Telemetry { get; init; }

    /// <summary>Gets the clock for every transport timer.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the factory of the transports' loggers.</summary>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>Gets the source of uniform values in [0, 1) for keep-alive jitter (deterministic in tests).</summary>
    public Func<double> JitterSource { get; init; } = Random.Shared.NextDouble;

    /// <summary>Validates every value; throws <see cref="ArgumentException"/> naming the first invalid one.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Listeners);
        ArgumentNullException.ThrowIfNull(TlsClient);
        ArgumentNullException.ThrowIfNull(TimeProvider);
        ArgumentNullException.ThrowIfNull(JitterSource);
        ArgumentNullException.ThrowIfNull(LoggerFactory);
        if (Listeners.Count == 0)
        {
            throw new ArgumentException("At least one SIP listener is required.", nameof(Listeners));
        }

        for (int i = 0; i < Listeners.Count; i++)
        {
            SipListenerOptions? listener = Listeners[i] ?? throw new ArgumentException($"Listener {i} is null.", nameof(Listeners));
            listener.Validate($"{nameof(Listeners)}[{i}]");
        }

        TlsClient.Validate(nameof(TlsClient));
        ThrowIfOutOfRange(MaxMessageBytes, 1_024, 16 * 1024 * 1024, nameof(MaxMessageBytes));
        ThrowIfOutOfRange(MaxConnections, 1, 1_000_000, nameof(MaxConnections));
        ThrowIfOutOfRange(MaxConnectionsPerRemoteAddress, 1, MaxConnections, nameof(MaxConnectionsPerRemoteAddress));
        ThrowIfOutOfRange(MaxConnectionReceiveBytes, MaxMessageBytes, 64 * 1024 * 1024, nameof(MaxConnectionReceiveBytes));
        ThrowIfOutOfRange(MaxConnectionWriteQueueBytes, MaxMessageBytes, 1024 * 1024 * 1024, nameof(MaxConnectionWriteQueueBytes));
        ThrowIfOutOfRange(ListenBacklog, 1, 65_535, nameof(ListenBacklog));
        ThrowIfOutOfRange(UdpSizeThreshold, 1, 65_535, nameof(UdpSizeThreshold));
        ThrowIfNotPositive(StreamKeepAliveInterval, nameof(StreamKeepAliveInterval));
        ThrowIfNotPositive(StreamKeepAliveTimeout, nameof(StreamKeepAliveTimeout));
        ThrowIfNotPositive(UdpKeepAliveInterval, nameof(UdpKeepAliveInterval));
        ThrowIfNotPositive(OutboundIdleTimeout, nameof(OutboundIdleTimeout));
        ThrowIfNotPositive(InboundIdleTimeout, nameof(InboundIdleTimeout));
        ThrowIfNotPositive(FirstMessageTimeout, nameof(FirstMessageTimeout));
        ThrowIfNotPositive(MessageCompletionTimeout, nameof(MessageCompletionTimeout));
        ThrowIfNotPositive(ConnectTimeout, nameof(ConnectTimeout));
        ThrowIfNotPositive(DrainTimeout, nameof(DrainTimeout));
        ThrowIfNotPositive(LocalAddressCacheLifetime, nameof(LocalAddressCacheLifetime));
    }

    private static void ThrowIfOutOfRange(int value, int minimum, int maximum, string name)
    {
        if (value < minimum || value > maximum)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be between {minimum} and {maximum}.");
        }
    }

    private static void ThrowIfNotPositive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be a positive, finite duration.");
        }
    }
}
