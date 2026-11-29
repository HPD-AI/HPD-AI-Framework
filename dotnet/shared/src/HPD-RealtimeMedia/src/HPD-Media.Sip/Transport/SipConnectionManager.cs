#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Net;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip;

/// <summary>
/// Owns the TCP and TLS connections: reuse by destination, one shared connect attempt per
/// destination, RFC 5923 aliases, connection limits, and the close notifications the layers above act on.
/// </summary>
/// <remarks>
/// <para>
/// Connections are keyed by (protocol, remote endpoint, TLS server name); a request reuses an open connection to its
/// destination (<c>pj/sip_transport.c:2658-2668</c>; <c>re/sip/transp.c:225-249, 783-803</c>;
/// <c>sg/sip/transport_layer.go:395-460</c>), and concurrent sends to an unconnected destination share one connect attempt
/// (SIPSorcery opens two, <c>ss/core/SIP/Channels/SIPTCPChannel.cs:511-513</c>). The attempt runs under the manager's
/// lifetime, so one caller's cancellation does not fail the others.
/// </para>
/// <para>
/// An accepted connection whose first request's top Via carries <c>;alias</c> is also indexed under that Via's sent-by,
/// so our requests to that address go over it (RFC 5923); on TLS only when the peer's certificate (mutual TLS) identifies
/// the sent-by host (RFC 5923 section 5). pjsip only writes <c>;alias</c> and never honors it
/// (<c>pj/sip_util.c:1316-1338</c>). A TLS connection is reused for a target only when it was validated for the target's
/// name or its certificate identifies it.
/// </para>
/// <para>
/// Limits: <see cref="SipTransportOptions.MaxConnections"/> in total and
/// <see cref="SipTransportOptions.MaxConnectionsPerRemoteAddress"/> per remote IP address, counted from the moment an
/// accept or connect starts. An accept over a limit is closed at once; a connect over a limit fails with
/// <see cref="SipTransportError.ConnectionLimit"/>.
/// </para>
/// </remarks>
internal sealed class SipConnectionManager : ISipConnectionOwner
{
    private readonly SipTransportOptions options;
    private readonly object gate = new();
    private readonly Dictionary<string, SipStreamConnection> byId = new(StringComparer.Ordinal);
    private readonly Dictionary<ConnectionKey, SipStreamConnection> byKey = [];
    private readonly Dictionary<EndPointAliasKey, SipStreamConnection> aliasByEndPoint = [];
    private readonly Dictionary<NameAliasKey, SipStreamConnection> aliasByName = new(NameAliasKey.Comparer);
    private readonly Dictionary<ConnectionKey, Task<SipStreamConnection>> pending = [];
    private readonly Dictionary<IPAddress, int> perAddress = [];
    private readonly CancellationTokenSource lifetime = new();
    private int total;
    private bool closing;

    /// <summary>Creates the manager.</summary>
    public SipConnectionManager(SipTransportOptions options, SipTransportCounters counters)
    {
        this.options = options;
        Counters = counters;
    }

    /// <summary>Gets the transport counters.</summary>
    public SipTransportCounters Counters { get; }

    /// <summary>Gets or sets the sink that receives framed messages and close notifications.</summary>
    public ISipTransportSink? Sink { get; set; }

    /// <summary>Gets or sets the transport used to open connections of a protocol, with the listener they advertise.</summary>
    public Func<SipTransportProtocol, IPEndPoint, (SipStreamTransport Transport, SipListener Advertised)>? Connector { get; set; }

    /// <summary>Gets the number of open connections.</summary>
    public int Count
    {
        get
        {
            lock (gate)
            {
                return byId.Count;
            }
        }
    }

    /// <summary>Gets a snapshot of the open connections.</summary>
    public IReadOnlyList<SipStreamConnection> Snapshot()
    {
        lock (gate)
        {
            return [.. byId.Values];
        }
    }

    /// <summary>Finds an open connection by identifier.</summary>
    public bool TryGet(string connectionId, [NotNullWhen(true)] out SipStreamConnection? connection)
    {
        lock (gate)
        {
            if (byId.TryGetValue(connectionId, out connection) && connection.IsOpen)
            {
                return true;
            }
        }

        connection = null;
        return false;
    }

    /// <summary>
    /// Returns an open connection for <paramref name="target"/>: the preferred connection, one keyed by its destination, an
    /// RFC 5923 alias, a connect already in flight, or a new connection.
    /// </summary>
    /// <exception cref="SipTransportException">Connecting failed or a limit was reached.</exception>
    public async ValueTask<SipStreamConnection> GetOrConnectAsync(SipSendTarget target, CancellationToken cancellationToken)
    {
        if (target.Protocol == SipTransportProtocol.Udp)
        {
            throw new ArgumentException("UDP has no connections.", nameof(target));
        }

        if (target.ConnectionId is { } preferredId && TryGet(preferredId, out SipStreamConnection? preferred) && preferred.Protocol == target.Protocol)
        {
            return preferred;
        }

        IPEndPoint remote = SipLocalAddresses.Normalize(target.EndPoint);
        var key = new ConnectionKey(target.Protocol, remote, TlsName(target));
        Task<SipStreamConnection> attempt;
        lock (gate)
        {
            if (closing)
            {
                throw new SipTransportException(SipTransportError.ConnectFailed, "The SIP transport is closing.");
            }

            if (TryFindLocked(target, key, remote, out SipStreamConnection? existing))
            {
                return existing;
            }

            if (!pending.TryGetValue(key, out attempt!))
            {
                if (!TryReserveLocked(remote.Address))
                {
                    Interlocked.Increment(ref Counters.ConnectionsRefused);
                    EmitFailure(target.Protocol, SipTransportError.ConnectionLimit);
                    throw new SipTransportException(SipTransportError.ConnectionLimit, $"The connection limit is reached; no new {target.Protocol} connection to {remote}.");
                }

                attempt = ConnectCoreAsync(target with { EndPoint = remote }, key);
                pending[key] = attempt;
            }
        }

        return await attempt.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Indexes <paramref name="connection"/> under an RFC 5923 alias (the sent-by of its first request's top Via). Once per
    /// connection, accepted connections only; on TLS only when the peer certificate identifies <paramref name="host"/>.
    /// </summary>
    public bool TryAddAlias(SipStreamConnection connection, string host, int? port)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (!connection.IsInbound || !connection.IsOpen)
        {
            return false;
        }

        string normalized = host.Trim().Trim('[', ']').TrimEnd('.');
        int aliasPort = port ?? SipTransportNames.DefaultPort(connection.Protocol);
        if (aliasPort is < 1 or > IPEndPoint.MaxPort || normalized.Length == 0)
        {
            return false;
        }

        if (connection.Protocol == SipTransportProtocol.Tls && !connection.CertificateIdentifies(normalized, options.TlsClient.RequireRfc5922Identity))
        {
            Interlocked.Increment(ref Counters.AliasesRefused);
            return false;
        }

        lock (gate)
        {
            if (!byId.ContainsKey(connection.Id) || connection.ManagerState is AliasState)
            {
                return false;
            }

            if (IPAddress.TryParse(normalized, out IPAddress? address))
            {
                var aliasKey = new EndPointAliasKey(connection.Protocol, new IPEndPoint(SipLocalAddresses.Normalize(address), aliasPort));
                aliasByEndPoint[aliasKey] = connection;
                connection.ManagerState = new AliasState(aliasKey, null);
            }
            else
            {
                var aliasKey = new NameAliasKey(connection.Protocol, normalized, aliasPort);
                aliasByName[aliasKey] = connection;
                connection.ManagerState = new AliasState(null, aliasKey);
            }

            Interlocked.Increment(ref Counters.AliasesAdded);
            return true;
        }
    }

    /// <summary>Reserves a connection slot for <paramref name="address"/>; false when a limit is reached.</summary>
    public bool TryReserve(IPAddress address)
    {
        lock (gate)
        {
            return !closing && TryReserveLocked(SipLocalAddresses.Normalize(address));
        }
    }

    /// <summary>Releases a slot reserved by <see cref="TryReserve"/> that did not become a connection.</summary>
    public void Release(IPAddress address)
    {
        lock (gate)
        {
            ReleaseLocked(SipLocalAddresses.Normalize(address));
        }
    }

    /// <summary>Registers and starts an accepted connection (its slot was reserved).</summary>
    public void AddAccepted(SipStreamConnection connection)
    {
        bool rejected;
        lock (gate)
        {
            rejected = closing;
            if (!rejected)
            {
                byId[connection.Id] = connection;
                byKey[new ConnectionKey(connection.Protocol, connection.RemoteEndPoint, null)] = connection;
            }
        }

        if (rejected)
        {
            Release(connection.RemoteEndPoint.Address);
            _ = connection.CloseAsync(drain: false);
            return;
        }

        Interlocked.Increment(ref Counters.ConnectionsAccepted);
        connection.Start();
    }

    /// <summary>Closes every connection, draining queued writes up to the drain timeout.</summary>
    public async ValueTask CloseAllAsync()
    {
        SipStreamConnection[] open;
        Task<SipStreamConnection>[] attempts;
        lock (gate)
        {
            closing = true;
            open = [.. byId.Values];
            attempts = [.. pending.Values];
        }

        lifetime.Cancel();
        foreach (Task<SipStreamConnection> attempt in attempts)
        {
            try
            {
                SipStreamConnection late = await attempt.ConfigureAwait(false);
                open = [.. open, late];
            }
            catch (Exception exception) when (exception is SipTransportException or OperationCanceledException)
            {
            }
        }

        await Task.WhenAll(open.Select(connection => connection.CloseAsync(drain: true))).ConfigureAwait(false);
        lifetime.Dispose();
    }

    /// <summary>Emits a transport failure sample when telemetry is configured.</summary>
    public void EmitFailure(SipTransportProtocol protocol, SipTransportError error)
    {
        if (options.Telemetry is { } telemetry)
        {
            _ = telemetry.TransportFailure.Emit(new SipTransportFailureSample
            {
                Protocol = SipTransportNames.ToTelemetry(protocol),
                Error = error
            });
        }
    }

    /// <inheritdoc />
    void ISipConnectionOwner.OnMessage(SipStreamConnection connection, ReadOnlySpan<byte> message)
    {
        Interlocked.Increment(ref Counters.StreamMessagesReceived);
        Sink?.OnMessage(message, connection.Source);
    }

    /// <inheritdoc />
    void ISipConnectionOwner.OnFramingError(SipStreamConnection connection, SipFramingError error, ReadOnlySpan<byte> head)
    {
        Interlocked.Increment(ref Counters.FramingErrors);
        if (error != SipFramingError.BodyTooLarge)
        {
            EmitFailure(connection.Protocol, SipTransportError.FramingError);
        }

        Sink?.OnFramingError(error, head, connection.Source);
    }

    /// <inheritdoc />
    void ISipConnectionOwner.OnKeepAliveTraffic(SipStreamConnection connection, SipKeepAliveTraffic traffic)
    {
        switch (traffic)
        {
            case SipKeepAliveTraffic.PingSent:
                Interlocked.Increment(ref Counters.PingsSent);
                break;
            case SipKeepAliveTraffic.PingReceived:
                Interlocked.Increment(ref Counters.PingsReceived);
                break;
            case SipKeepAliveTraffic.PongReceived:
                Interlocked.Increment(ref Counters.PongsReceived);
                break;
        }
    }

    /// <inheritdoc />
    void ISipConnectionOwner.OnClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
    {
        bool removed;
        lock (gate)
        {
            removed = byId.Remove(connection.Id);
            if (removed)
            {
                RemoveIfMapped(byKey, new ConnectionKey(connection.Protocol, connection.RemoteEndPoint, connection.IsInbound ? null : TlsName(connection)), connection);
                if (connection.ManagerState is AliasState alias)
                {
                    if (alias.EndPoint is { } endPointKey)
                    {
                        RemoveIfMapped(aliasByEndPoint, endPointKey, connection);
                    }

                    if (alias.Name is { } nameKey)
                    {
                        RemoveIfMapped(aliasByName, nameKey, connection);
                    }
                }

                ReleaseLocked(connection.RemoteEndPoint.Address);
            }
        }

        if (!removed)
        {
            return;
        }

        Interlocked.Increment(ref Counters.ConnectionsClosed);
        switch (reason)
        {
            case SipConnectionCloseReason.Error or SipConnectionCloseReason.RemoteClosed when error is not null:
                EmitFailure(connection.Protocol, SipTransportError.ConnectionLost);
                break;
            case SipConnectionCloseReason.WriteQueueFull:
                EmitFailure(connection.Protocol, SipTransportError.WriteQueueFull);
                break;
            case SipConnectionCloseReason.KeepAliveTimeout:
                EmitFailure(connection.Protocol, SipTransportError.KeepAliveTimeout);
                break;
        }

        Sink?.OnConnectionClosed(connection, reason, error);
    }

    private async Task<SipStreamConnection> ConnectCoreAsync(SipSendTarget target, ConnectionKey key)
    {
        await Task.Yield();
        bool registered = false;
        try
        {
            (SipStreamTransport transport, SipListener advertised) = Connector?.Invoke(target.Protocol, target.EndPoint)
                ?? throw new SipTransportException(SipTransportError.ConnectFailed, $"No {target.Protocol} transport is available.");
            SipStreamConnection connection;
            try
            {
                connection = await transport.ConnectAsync(target, advertised, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception)
            {
                throw new SipTransportException(SipTransportError.ConnectFailed, "The SIP transport is closing.", exception);
            }

            bool rejected;
            lock (gate)
            {
                pending.Remove(key);
                rejected = closing;
                if (!rejected)
                {
                    byId[connection.Id] = connection;
                    byKey[key] = connection;
                    registered = true;
                }
            }

            if (rejected)
            {
                _ = connection.CloseAsync(drain: false);
                throw new SipTransportException(SipTransportError.ConnectFailed, "The SIP transport is closing.");
            }

            Interlocked.Increment(ref Counters.ConnectionsOpened);
            connection.Start();
            return connection;
        }
        catch (SipTransportException exception)
        {
            if (exception.Error == SipTransportError.ConnectFailed)
            {
                Interlocked.Increment(ref Counters.ConnectFailures);
                EmitFailure(target.Protocol, SipTransportError.ConnectFailed);
            }

            throw;
        }
        finally
        {
            if (!registered)
            {
                lock (gate)
                {
                    pending.Remove(key);
                    ReleaseLocked(target.EndPoint.Address);
                }
            }
        }
    }

    private bool TryFindLocked(SipSendTarget target, ConnectionKey key, IPEndPoint remote, [NotNullWhen(true)] out SipStreamConnection? connection)
    {
        string? identity = key.TlsName;
        bool strict = options.TlsClient.RequireRfc5922Identity;
        if (byKey.TryGetValue(key, out connection) && connection.IsOpen && Usable(connection, identity, strict))
        {
            return true;
        }

        if (target.Host is { Length: > 0 } host &&
            aliasByName.TryGetValue(new NameAliasKey(target.Protocol, host, remote.Port), out connection) &&
            connection.IsOpen && Usable(connection, identity, strict))
        {
            return true;
        }

        if (aliasByEndPoint.TryGetValue(new EndPointAliasKey(target.Protocol, remote), out connection) &&
            connection.IsOpen && Usable(connection, identity, strict))
        {
            return true;
        }

        connection = null;
        return false;
    }

    // A TLS connection serves a target only when it proves the target's identity.
    private static bool Usable(SipStreamConnection connection, string? identity, bool strict) =>
        connection.Protocol != SipTransportProtocol.Tls || identity is null || connection.CertificateIdentifies(identity, strict);

    private bool TryReserveLocked(IPAddress address)
    {
        perAddress.TryGetValue(address, out int count);
        if (total >= options.MaxConnections || count >= options.MaxConnectionsPerRemoteAddress)
        {
            return false;
        }

        total++;
        perAddress[address] = count + 1;
        return true;
    }

    private void ReleaseLocked(IPAddress address)
    {
        address = SipLocalAddresses.Normalize(address);
        if (perAddress.TryGetValue(address, out int count))
        {
            if (count <= 1)
            {
                perAddress.Remove(address);
            }
            else
            {
                perAddress[address] = count - 1;
            }

            total--;
        }
    }

    private static string? TlsName(SipSendTarget target) =>
        target.Protocol != SipTransportProtocol.Tls
            ? null
            : target.Host is { Length: > 0 } host ? host.Trim('[', ']') : SipLocalAddresses.Normalize(target.EndPoint.Address).ToString();

    private static string? TlsName(SipStreamConnection connection) =>
        connection.Protocol == SipTransportProtocol.Tls ? connection.TlsHost : null;

    private static void RemoveIfMapped<TKey>(Dictionary<TKey, SipStreamConnection> map, TKey key, SipStreamConnection connection)
        where TKey : notnull
    {
        if (map.TryGetValue(key, out SipStreamConnection? mapped) && ReferenceEquals(mapped, connection))
        {
            map.Remove(key);
        }
    }

    private sealed record AliasState(EndPointAliasKey? EndPoint, NameAliasKey? Name);

    private readonly record struct ConnectionKey(SipTransportProtocol Protocol, IPEndPoint EndPoint, string? TlsName)
    {
        public bool Equals(ConnectionKey other) =>
            Protocol == other.Protocol && EndPoint.Equals(other.EndPoint) &&
            string.Equals(TlsName, other.TlsName, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(Protocol, EndPoint, TlsName is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(TlsName));
    }

    private readonly record struct EndPointAliasKey(SipTransportProtocol Protocol, IPEndPoint EndPoint);

    private readonly record struct NameAliasKey(SipTransportProtocol Protocol, string Host, int Port)
    {
        public static IEqualityComparer<NameAliasKey> Comparer { get; } = new NameComparer();

        private sealed class NameComparer : IEqualityComparer<NameAliasKey>
        {
            public bool Equals(NameAliasKey x, NameAliasKey y) =>
                x.Protocol == y.Protocol && x.Port == y.Port && string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode(NameAliasKey key) =>
                HashCode.Combine(key.Protocol, key.Port, StringComparer.OrdinalIgnoreCase.GetHashCode(key.Host));
        }
    }
}
