#nullable enable

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using HPD.Media.Diagnostics;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sip;

/// <summary>
/// The socket transport layer (RFC 3261 section 18): every listener (UDP, TCP, TLS; IPv4 and IPv6), the
/// connection manager, listener selection, the UDP to TCP switch for large requests, advertised addresses, STUN on the
/// UDP ports, and keep-alive flows.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Create"/> binds every listener (so ephemeral ports are known before anything is advertised); <see cref="Start"/>
/// starts the receive and accept loops. TCP and TLS connections can be opened without a listener of that transport;
/// they then advertise a listener of the same address family (its port is the Via sent-by port, and <c>;alias</c> lets
/// the peer reach us over the connection; RFC 5923).
/// </para>
/// <para>
/// Size switch (RFC 3261 section 18.1.1): a request for a UDP target whose UDP encoding is at least
/// <see cref="SipTransportOptions.UdpSizeThreshold"/> bytes goes over TCP to the same address and port first, encoded again
/// with a TCP Via, and over UDP when TCP fails (pjsip's rule, <c>pj/sip_util.c:1425-1470</c>; sipgo fails instead,
/// <c>sg/sip/transport_udp.go:331-333</c>). Not when the target names its transport, nor for responses
/// (<see cref="SendAsync"/>, <see cref="SendToSourceAsync"/>).
/// </para>
/// </remarks>
internal sealed class SipTransportManager : ISipTransport
{
    private readonly List<SipListener> listeners;
    private readonly List<SipUdpTransport> udpTransports;
    private readonly List<SipStreamTransport> streamTransports;
    private readonly SipStreamTransport tcpConnector;
    private readonly SipStreamTransport tlsConnector;
    private readonly ConcurrentDictionary<SipKeepAlive, byte> keepAlives = new();
    private ISipTransportSink? sink;
    private int disposed;

    private SipTransportManager(
        SipTransportOptions options,
        SipTransportCounters counters,
        SipLocalAddresses addresses,
        SipStunBinding stun,
        SipConnectionManager connections,
        List<SipListener> listeners,
        List<SipUdpTransport> udpTransports,
        List<SipStreamTransport> streamTransports)
    {
        Options = options;
        Counters = counters;
        LocalAddresses = addresses;
        Stun = stun;
        Connections = connections;
        this.listeners = listeners;
        this.udpTransports = udpTransports;
        this.streamTransports = streamTransports;
        tcpConnector = SipTcpTransport.CreateConnector(connections, options);
        tlsConnector = SipTlsTransport.CreateConnector(connections, options);
        connections.Connector = SelectConnector;
    }

    /// <summary>Gets the options.</summary>
    public SipTransportOptions Options { get; }

    /// <summary>Gets the transport counters.</summary>
    public SipTransportCounters Counters { get; }

    /// <summary>Gets the advertised-address resolver.</summary>
    public SipLocalAddresses LocalAddresses { get; }

    /// <summary>Gets the STUN handler of the UDP listeners.</summary>
    public SipStunBinding Stun { get; }

    /// <summary>Gets the connection manager.</summary>
    public SipConnectionManager Connections { get; }

    /// <inheritdoc />
    public IReadOnlyList<SipListener> Listeners => listeners;

    /// <summary>Validates <paramref name="options"/> and binds every listener. A bind failure closes what was bound and rethrows.</summary>
    /// <exception cref="SocketException">A listener endpoint could not be bound.</exception>
    public static SipTransportManager Create(SipTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var counters = new SipTransportCounters();
        var addresses = new SipLocalAddresses(options.TimeProvider, options.LocalAddressCacheLifetime);
        var stun = new SipStunBinding(options.RespondToStunBindingRequests, counters);
        var connections = new SipConnectionManager(options, counters);
        ILogger udpLogger = options.LoggerFactory.CreateLogger(SipLogCategories.UdpTransport);
        var listeners = new List<SipListener>();
        var udp = new List<SipUdpTransport>();
        var streams = new List<SipStreamTransport>();
        int udpCount = 0, tcpCount = 0, tlsCount = 0;
        try
        {
            foreach (SipListenerOptions listenerOptions in options.Listeners)
            {
                switch (listenerOptions.Protocol)
                {
                    case SipTransportProtocol.Udp:
                    {
                        SipUdpTransport transport = SipUdpTransport.Bind($"udp-{udpCount++}", listenerOptions, stun, counters, addresses, udpLogger);
                        udp.Add(transport);
                        listeners.Add(transport.Listener);
                        break;
                    }
                    case SipTransportProtocol.Tcp:
                    {
                        SipTcpTransport transport = SipTcpTransport.Bind($"tcp-{tcpCount++}", listenerOptions, connections, options);
                        streams.Add(transport);
                        listeners.Add(transport.Listener!);
                        break;
                    }
                    default:
                    {
                        SipTlsTransport transport = SipTlsTransport.Bind($"tls-{tlsCount++}", listenerOptions, connections, options);
                        streams.Add(transport);
                        listeners.Add(transport.Listener!);
                        break;
                    }
                }
            }
        }
        catch
        {
            foreach (SipUdpTransport transport in udp)
            {
                transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            foreach (SipStreamTransport transport in streams)
            {
                transport.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            throw;
        }

        return new SipTransportManager(options, counters, addresses, stun, connections, listeners, udp, streams);
    }

    /// <inheritdoc />
    public void Start(ISipTransportSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ThrowIfDisposed();
        if (Interlocked.CompareExchange(ref this.sink, sink, null) is not null)
        {
            throw new InvalidOperationException("The SIP transport has already started.");
        }

        Connections.Sink = sink;
        foreach (SipUdpTransport transport in udpTransports)
        {
            transport.Start(sink);
        }

        foreach (SipStreamTransport transport in streamTransports)
        {
            transport.Start();
        }
    }

    /// <summary>
    /// Selects the listener of <paramref name="protocol"/> and <paramref name="family"/> for traffic toward
    /// <paramref name="destination"/>: one bound to the address the operating system routes from, else a wildcard one,
    /// else the first; null when none exists.
    /// </summary>
    public SipListener? SelectListener(SipTransportProtocol protocol, AddressFamily family, IPAddress? destination)
    {
        SipListener? wildcard = null;
        SipListener? first = null;
        SipListener? routed = null;
        IPAddress? source = null;
        foreach (SipListener listener in listeners)
        {
            if (listener.Protocol != protocol || listener.AddressFamily != family)
            {
                continue;
            }

            first ??= listener;
            if (listener.IsWildcard)
            {
                wildcard ??= listener;
                continue;
            }

            source ??= destination is null ? null : LocalAddresses.GetSourceAddress(family, destination);
            if (source is not null && listener.BoundEndPoint.Address.Equals(source))
            {
                routed ??= listener;
            }
        }

        return routed ?? wildcard ?? first;
    }

    /// <inheritdoc />
    public SipAdvertisedAddress GetAdvertisedAddress(SipTransportProtocol protocol, IPAddress destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        IPAddress normalized = SipLocalAddresses.Normalize(destination);
        SipListener listener = AdvertisedListener(protocol, normalized);
        return LocalAddresses.GetAdvertised(listener, normalized);
    }

    /// <inheritdoc />
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<SipSendRoute> SendRequestAsync<TState>(
        SipSendTarget target,
        TState state,
        SipMessageEncoder<TState> encoder,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateTarget(target);
        using var writer = new SipPooledBufferWriter();
        if (target.Protocol != SipTransportProtocol.Udp)
        {
            return await SendOverStreamAsync(target, state, encoder, writer, cancellationToken).ConfigureAwait(false);
        }

        SipUdpTransport udp = SelectUdp(target);
        IPEndPoint remote = SipLocalAddresses.Normalize(target.EndPoint);
        SipSendRoute udpRoute = DatagramRoute(udp.Listener, remote);
        encoder(udpRoute, state, writer);
        if (Options.SwitchLargeRequestsToTcp && !target.TransportExplicit && writer.WrittenCount >= Options.UdpSizeThreshold)
        {
            Interlocked.Increment(ref Counters.TcpSwitches);
            try
            {
                using var tcpWriter = new SipPooledBufferWriter();
                return await SendOverStreamAsync(
                    target with { Protocol = SipTransportProtocol.Tcp, ConnectionId = null, Listener = null },
                    state,
                    encoder,
                    tcpWriter,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (SipTransportException)
            {
                // RFC 3261 section 18.1.1: TCP was only a preference; the request still goes over UDP.
                Interlocked.Increment(ref Counters.TcpSwitchFallbacks);
            }
        }

        udp.Send(writer.WrittenSpan, remote);
        return udpRoute;
    }

    /// <inheritdoc />
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<SipSendRoute> SendAsync(SipSendTarget target, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateTarget(target);
        if (target.Protocol == SipTransportProtocol.Udp)
        {
            SipUdpTransport udp = SelectUdp(target);
            IPEndPoint remote = SipLocalAddresses.Normalize(target.EndPoint);
            udp.Send(message.Span, remote);
            return DatagramRoute(udp.Listener, remote);
        }

        SipStreamConnection connection = await Connections.GetOrConnectAsync(target, cancellationToken).ConfigureAwait(false);
        connection.Send(message.Span);
        return StreamRoute(connection);
    }

    /// <inheritdoc />
    public ValueTask SendToSourceAsync(SipTransportSource source, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        try
        {
            ThrowIfDisposed();
            if (source.Connection is { } connection)
            {
                connection.Send(message.Span);
            }
            else
            {
                SipUdpTransport udp = source.Listener.Udp
                    ?? throw new SipTransportException(SipTransportError.SendFailed, $"Listener {source.Listener.Id} is not a UDP listener.");
                udp.Send(message.Span, source.RemoteEndPoint);
            }

            return ValueTask.CompletedTask;
        }
        catch (Exception exception) when (exception is SipTransportException or ObjectDisposedException)
        {
            return ValueTask.FromException(exception);
        }
    }

    /// <inheritdoc />
    public bool TryGetConnection(string connectionId, [NotNullWhen(true)] out SipStreamConnection? connection) =>
        Connections.TryGet(connectionId, out connection);

    /// <inheritdoc />
    public bool TryAddAlias(SipStreamConnection connection, string sentByHost, int? sentByPort) =>
        Connections.TryAddAlias(connection, sentByHost, sentByPort);

    /// <inheritdoc />
    public SipKeepAlive StartKeepAlive(SipKeepAliveOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ThrowIfDisposed();
        SipKeepAlive keepAlive;
        if (options.Protocol == SipTransportProtocol.Udp)
        {
            SipUdpTransport udp = options.Listener?.Udp ?? SelectUdp(new SipSendTarget(SipTransportProtocol.Udp, options.RemoteEndPoint));
            LocalAddresses.ThrowIfNotSendable(SipLocalAddresses.Normalize(options.RemoteEndPoint));
            keepAlive = options.Kind == SipKeepAliveKind.Stun
                ? new SipUdpStunKeepAlive(options, udp, Stun, options.Interval ?? Options.UdpKeepAliveInterval, Options.TimeProvider, Options.JitterSource)
                : new SipUdpCrlfKeepAlive(options, udp, options.Interval ?? Options.UdpKeepAliveInterval, Options.TimeProvider, Options.JitterSource);
        }
        else
        {
            SipStreamConnection connection = FindFlowConnection(options)
                ?? throw new SipTransportException(SipTransportError.ConnectionLost, $"No open {options.Protocol} connection to {options.RemoteEndPoint} for the keep-alive flow.");
            keepAlive = new SipStreamKeepAlive(options, connection);
        }

        keepAlive.Stopped = Forget;
        keepAlives[keepAlive] = 0;
        if (keepAlive.IsDisposed)
        {
            Forget(keepAlive);
        }

        return keepAlive;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        foreach (SipKeepAlive keepAlive in keepAlives.Keys)
        {
            keepAlive.Dispose();
        }

        keepAlives.Clear();
        foreach (SipStreamTransport transport in streamTransports)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }

        await Connections.CloseAllAsync().ConfigureAwait(false);
        await tcpConnector.DisposeAsync().ConfigureAwait(false);
        await tlsConnector.DisposeAsync().ConfigureAwait(false);
        foreach (SipUdpTransport transport in udpTransports)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<SipSendRoute> SendOverStreamAsync<TState>(
        SipSendTarget target,
        TState state,
        SipMessageEncoder<TState> encoder,
        SipPooledBufferWriter writer,
        CancellationToken cancellationToken)
    {
        SipStreamConnection connection = await Connections.GetOrConnectAsync(target, cancellationToken).ConfigureAwait(false);
        SipSendRoute route = StreamRoute(connection);
        encoder(route, state, writer);
        connection.Send(writer.WrittenSpan);
        return route;
    }

    private SipSendRoute DatagramRoute(SipListener listener, IPEndPoint remote)
    {
        SipAdvertisedAddress advertised = LocalAddresses.GetAdvertised(listener, remote.Address);
        return new SipSendRoute(SipTransportProtocol.Udp, listener, advertised.Host, advertised.Port, advertiseAlias: false, remote, null);
    }

    private SipSendRoute StreamRoute(SipStreamConnection connection)
    {
        SipListener listener = connection.Listener;
        string host;
        if (listener.PublicHost is { } publicHost)
        {
            host = publicHost;
        }
        else if (!listener.IsWildcard || connection.LocalEndPoint.AddressFamily != listener.AddressFamily)
        {
            host = LocalAddresses.GetAdvertised(listener, connection.RemoteEndPoint.Address).Host;
        }
        else
        {
            // A wildcard listener advertises the address the connection actually left from.
            host = LocalAddresses.FormatHost(connection.LocalEndPoint.Address);
        }

        bool alias = Options.AdvertiseAlias && !connection.IsInbound;
        return new SipSendRoute(connection.Protocol, listener, host, listener.AdvertisedPort, alias, connection.RemoteEndPoint, connection);
    }

    private SipUdpTransport SelectUdp(SipSendTarget target)
    {
        if (target.Listener is { } requested)
        {
            return requested.Udp ?? throw new SipTransportException(SipTransportError.SendFailed, $"Listener {requested.Id} is not a UDP listener.");
        }

        IPEndPoint remote = SipLocalAddresses.Normalize(target.EndPoint);
        SipListener? listener = SelectListener(SipTransportProtocol.Udp, remote.AddressFamily, remote.Address);
        return listener?.Udp ?? throw new SipTransportException(
            SipTransportError.SendFailed,
            $"No {remote.AddressFamily} UDP listener can send to {remote}.");
    }

    private SipListener AdvertisedListener(SipTransportProtocol protocol, IPAddress destination)
    {
        return SelectListener(protocol, destination.AddressFamily, destination)
            ?? SelectListener(SipTransportProtocol.Udp, destination.AddressFamily, destination)
            ?? SelectListener(SipTransportProtocol.Tcp, destination.AddressFamily, destination)
            ?? SelectListener(SipTransportProtocol.Tls, destination.AddressFamily, destination)
            ?? throw new SipTransportException(SipTransportError.SendFailed, $"No {destination.AddressFamily} listener is configured for {destination}.");
    }

    private (SipStreamTransport Transport, SipListener Advertised) SelectConnector(SipTransportProtocol protocol, IPEndPoint remote)
    {
        SipListener? own = SelectListener(protocol, remote.AddressFamily, remote.Address);
        if (own?.Stream is { } transport)
        {
            return (transport, own);
        }

        SipListener advertised = AdvertisedListener(protocol, remote.Address);
        return (protocol == SipTransportProtocol.Tls ? tlsConnector : tcpConnector, advertised);
    }

    private SipStreamConnection? FindFlowConnection(SipKeepAliveOptions options)
    {
        if (options.ConnectionId is { } id && Connections.TryGet(id, out SipStreamConnection? byId))
        {
            return byId;
        }

        IPEndPoint remote = SipLocalAddresses.Normalize(options.RemoteEndPoint);
        foreach (SipStreamConnection connection in Connections.Snapshot())
        {
            if (connection.Protocol == options.Protocol && connection.RemoteEndPoint.Equals(remote) && connection.IsOpen)
            {
                return connection;
            }
        }

        return null;
    }

    private void ValidateTarget(SipSendTarget target)
    {
        ArgumentNullException.ThrowIfNull(target.EndPoint);
        if (!Enum.IsDefined(target.Protocol))
        {
            throw new ArgumentException($"Unknown SIP transport protocol {target.Protocol}.", nameof(target));
        }

        LocalAddresses.ThrowIfNotSendable(SipLocalAddresses.Normalize(target.EndPoint));
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private void Forget(SipKeepAlive keepAlive) => keepAlives.TryRemove(keepAlive, out _);
}

/// <summary>
/// Transport statistics, updated with <see cref="Interlocked"/> and readable at any time. The stack surfaces
/// them in its statistics.
/// </summary>
internal sealed class SipTransportCounters
{
    internal long DatagramsReceived;
    internal long DatagramsSent;
    internal long KeepAlivesReceived;
    internal long StunRequestsAnswered;
    internal long StunDropped;
    internal long StreamMessagesReceived;
    internal long FramingErrors;
    internal long PingsSent;
    internal long PingsReceived;
    internal long PongsReceived;
    internal long ConnectionsAccepted;
    internal long ConnectionsOpened;
    internal long ConnectionsClosed;
    internal long ConnectionsRefused;
    internal long ConnectFailures;
    internal long AcceptErrors;
    internal long TlsHandshakeFailures;
    internal long TcpSwitches;
    internal long TcpSwitchFallbacks;
    internal long SendFailures;
    internal long ReceiveErrors;
    internal long SinkErrors;
    internal long AliasesAdded;
    internal long AliasesRefused;

    /// <summary>Gets the datagrams received on UDP listeners (keep-alives and STUN included).</summary>
    public long DatagramsReceivedCount => Interlocked.Read(ref DatagramsReceived);

    /// <summary>Gets the datagrams sent.</summary>
    public long DatagramsSentCount => Interlocked.Read(ref DatagramsSent);

    /// <summary>Gets the UDP keep-alive datagrams dropped (CRLF, NUL, <c>jaK</c>, <c>png</c>).</summary>
    public long KeepAlivesReceivedCount => Interlocked.Read(ref KeepAlivesReceived);

    /// <summary>Gets the STUN Binding requests answered.</summary>
    public long StunRequestsAnsweredCount => Interlocked.Read(ref StunRequestsAnswered);

    /// <summary>Gets the STUN or STUN-like datagrams dropped.</summary>
    public long StunDroppedCount => Interlocked.Read(ref StunDropped);

    /// <summary>Gets the framed messages received on connections.</summary>
    public long StreamMessagesReceivedCount => Interlocked.Read(ref StreamMessagesReceived);

    /// <summary>Gets the framing errors.</summary>
    public long FramingErrorsCount => Interlocked.Read(ref FramingErrors);

    /// <summary>Gets the CRLF pings sent.</summary>
    public long PingsSentCount => Interlocked.Read(ref PingsSent);

    /// <summary>Gets the CRLF pings received (and answered).</summary>
    public long PingsReceivedCount => Interlocked.Read(ref PingsReceived);

    /// <summary>Gets the CRLF pongs received.</summary>
    public long PongsReceivedCount => Interlocked.Read(ref PongsReceived);

    /// <summary>Gets the connections accepted.</summary>
    public long ConnectionsAcceptedCount => Interlocked.Read(ref ConnectionsAccepted);

    /// <summary>Gets the connections opened by us.</summary>
    public long ConnectionsOpenedCount => Interlocked.Read(ref ConnectionsOpened);

    /// <summary>Gets the connections closed.</summary>
    public long ConnectionsClosedCount => Interlocked.Read(ref ConnectionsClosed);

    /// <summary>Gets the connections refused by the limits.</summary>
    public long ConnectionsRefusedCount => Interlocked.Read(ref ConnectionsRefused);

    /// <summary>Gets the failed connects.</summary>
    public long ConnectFailuresCount => Interlocked.Read(ref ConnectFailures);

    /// <summary>Gets the failed TLS handshakes (both directions).</summary>
    public long TlsHandshakeFailuresCount => Interlocked.Read(ref TlsHandshakeFailures);

    /// <summary>Gets the requests switched from UDP to TCP.</summary>
    public long TcpSwitchesCount => Interlocked.Read(ref TcpSwitches);

    /// <summary>Gets the switched requests that fell back to UDP.</summary>
    public long TcpSwitchFallbacksCount => Interlocked.Read(ref TcpSwitchFallbacks);

    /// <summary>Gets the failed sends.</summary>
    public long SendFailuresCount => Interlocked.Read(ref SendFailures);

    /// <summary>Gets the RFC 5923 aliases added.</summary>
    public long AliasesAddedCount => Interlocked.Read(ref AliasesAdded);

    /// <summary>Gets the RFC 5923 aliases refused (TLS identity mismatch).</summary>
    public long AliasesRefusedCount => Interlocked.Read(ref AliasesRefused);
}

/// <summary>
/// An <see cref="IBufferWriter{T}"/> over arrays rented from <see cref="ArrayPool{T}.Shared"/>, for encoding outgoing
/// messages without steady-state allocation of the buffer.
/// </summary>
internal sealed class SipPooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] buffer;
    private int written;

    /// <summary>Creates the writer with an initial capacity.</summary>
    public SipPooledBufferWriter(int initialCapacity = 2048)
    {
        buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
    }

    /// <summary>Gets the bytes written.</summary>
    public ReadOnlySpan<byte> WrittenSpan => buffer.AsSpan(0, written);

    /// <summary>Gets the bytes written.</summary>
    public ReadOnlyMemory<byte> WrittenMemory => buffer.AsMemory(0, written);

    /// <summary>Gets the number of bytes written.</summary>
    public int WrittenCount => written;

    /// <summary>Discards the written bytes.</summary>
    public void Clear() => written = 0;

    /// <inheritdoc />
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (written + count > buffer.Length)
        {
            throw new InvalidOperationException("Advanced past the buffer.");
        }

        written += count;
    }

    /// <inheritdoc />
    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return buffer.AsMemory(written);
    }

    /// <inheritdoc />
    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return buffer.AsSpan(written);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        byte[] current = buffer;
        buffer = [];
        written = 0;
        if (current.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(current);
        }
    }

    private void Ensure(int sizeHint)
    {
        int needed = Math.Max(sizeHint, 1);
        if (buffer.Length - written >= needed)
        {
            return;
        }

        byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(buffer.Length * 2, written + needed));
        Buffer.BlockCopy(buffer, 0, grown, 0, written);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = grown;
    }
}
