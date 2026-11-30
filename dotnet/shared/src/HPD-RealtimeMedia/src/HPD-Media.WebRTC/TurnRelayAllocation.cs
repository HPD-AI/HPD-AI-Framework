#nullable enable

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using HPD.Media.Stun;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC;

/// <summary>
/// Maintains a TURN relay allocation and its authenticated control-plane operations, over UDP, TCP, or TLS to the server.
/// </summary>
/// <remarks>
/// <para>
/// The URL picks the transport to the server: <c>turn:host</c> or <c>turn:host?transport=udp</c> for UDP,
/// <c>turn:host?transport=tcp</c> for TCP, and <c>turns:host</c> for TLS (RFC 7065). The relayed transport between the
/// server and peers is UDP in every case (RFC 5766 section 2.1). Over TCP and TLS each allocation has its own
/// connection, and the connection is the allocation's lifetime: when it is lost the allocation is gone, reported by a
/// <see cref="TurnAllocationEventKind.ConnectionLost"/> event and <see cref="IsExpired"/>.
/// </para>
/// <para>
/// Permissions, channel bindings, refreshes, and long-term credentials work the same on every transport. Over UDP,
/// requests are retransmitted from 250 ms, doubling, until the timeout; over TCP and TLS they are sent once (RFC 8489
/// section 6.2.2) and ChannelData is padded to a multiple of four (RFC 5766 section 11.5).
/// </para>
/// </remarks>
public sealed class TurnRelayAllocation : ITurnRelayAllocation
{
    private static readonly TimeSpan InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(250);

    private readonly TurnServerTransport connection;
    private readonly bool externallyRead;
    private readonly string username;
    private readonly string password;
    private readonly TimeSpan timeout;
    private readonly TurnRefreshPolicy refreshPolicy;
    private readonly object gate = new();
    private readonly SemaphoreSlim controlGate = new(1, 1);
    private readonly Dictionary<IPAddress, IPEndPoint> permissions = new();
    private readonly Dictionary<ushort, IPEndPoint> channels = new();
    private readonly WebRtcAsyncEventQueue<TurnAllocationEvent> events = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Task refreshLoop;
    private readonly Dictionary<IPEndPoint, ushort> assignedChannels = new();
    private string realm;
    private string nonce;
    private byte[] longTermCredentialKey;
    private ushort nextChannel = TurnChannelDataMessage.MinimumChannelNumber;
    private int openChannelPaths;
    private PendingControl? pendingControl;
    private TimeSpan expiresAt;
    private Action<TurnRelayAllocation>? lossObserver;
    private bool lossSignaled;
    private int disposing;
    private bool disposed;

    private TurnRelayAllocation(
        TurnServerTransport connection,
        bool externallyRead,
        IceCandidate candidate,
        TimeSpan lifetime,
        string username,
        string password,
        string realm,
        string nonce,
        byte[] longTermCredentialKey,
        TimeSpan timeout,
        TurnRefreshPolicy refreshPolicy)
    {
        this.connection = connection;
        this.externallyRead = externallyRead;
        Candidate = candidate;
        RelayedEndPoint = candidate.EndPoint ?? new IPEndPoint(IPAddress.None, 0);
        Lifetime = lifetime;
        this.username = username;
        this.password = password;
        this.realm = realm;
        this.nonce = nonce;
        this.longTermCredentialKey = longTermCredentialKey;
        this.timeout = timeout;
        this.refreshPolicy = refreshPolicy;
        expiresAt = clock.Elapsed + lifetime;
        refreshLoop = refreshPolicy.Enabled ? RunRefreshLoopAsync(stopping.Token) : Task.CompletedTask;
        if (connection.IsReliable)
        {
            _ = WatchConnectionAsync();
        }
    }

    /// <inheritdoc />
    public IceCandidate Candidate { get; }

    /// <inheritdoc />
    public IPEndPoint RelayedEndPoint { get; }

    /// <inheritdoc />
    public IceServerTransport Transport => connection.Protocol;

    /// <inheritdoc />
    public TimeSpan Lifetime { get; private set; }

    /// <inheritdoc />
    public bool IsExpired { get; private set; }

    /// <summary>Gets the TURN server endpoint the allocation talks to.</summary>
    internal IPEndPoint ServerEndPoint => connection.ServerEndPoint;

    /// <summary>Gets the connection to the server.</summary>
    internal TurnServerTransport Connection => connection;

    /// <summary>Gets why the relay is gone, once <see cref="IsExpired"/> is true.</summary>
    internal TurnAllocationEventKind? LossKind { get; private set; }

    /// <summary>Gets a diagnostic reason for the loss, without credentials.</summary>
    internal string? LossReason { get; private set; }

    /// <inheritdoc />
    public ValueTask<TurnAllocationEvent?> ReadEventAsync(CancellationToken cancellationToken = default)
    {
        return events.ReadAsync(cancellationToken);
    }

    /// <summary>
    /// Allocates a TURN relay and keeps its socket or connection open for lifecycle operations. The server URL picks UDP,
    /// TCP, or TLS to the server; over TLS the URL's host is the SNI name and the certificate is validated by the
    /// platform, or by <see cref="IceServerOptions.Tls"/>.
    /// </summary>
    /// <param name="server">The TURN server and long-term credentials.</param>
    /// <param name="localEndPoint">The local address to bind; port 0 picks one.</param>
    /// <param name="timeout">The per-request timeout, also the TCP and TLS connect timeout, 3 seconds by default.</param>
    /// <param name="refreshPolicy">When the allocation refreshes itself; <see cref="TurnRefreshPolicy"/> defaults when null.</param>
    /// <param name="cancellationToken">A token that cancels the allocation.</param>
    /// <returns>The allocation, or null when the URL is not a TURN URL, credentials are missing, or the server refused or did not answer.</returns>
    /// <exception cref="SocketException">The server's name did not resolve, or the TCP connection failed.</exception>
    /// <exception cref="AuthenticationException">The TLS handshake failed, for example on an untrusted certificate.</exception>
    public static async ValueTask<TurnRelayAllocation?> AllocateAsync(
        IceServerOptions server,
        IPEndPoint localEndPoint,
        TimeSpan? timeout = null,
        TurnRefreshPolicy? refreshPolicy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(localEndPoint);
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(3);
        if (!HasUsableCredentials(server) ||
            !IceServerUri.TryParse(server.Uri, out IceServerUri? uri, out _) ||
            !uri.IsTurn)
        {
            return null;
        }

        IPAddress[] addresses = uri.TryGetAddress(out IPAddress? literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(uri.Host, cancellationToken).ConfigureAwait(false);
        IPAddress? address = SelectCompatibleAddress(addresses, localEndPoint.AddressFamily);
        if (address is null)
        {
            return null;
        }

        var serverEndPoint = new IPEndPoint(address, uri.Port);
        TurnServerTransport transport;
        if (uri.Transport == IceServerTransport.Udp)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(NormalizeBindAddress(localEndPoint.Address, address.AddressFamily), 0));
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            transport = new UdpTurnServerTransport(socket, serverEndPoint, ownsSocket: true);
        }
        else
        {
            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connecting.CancelAfter(effectiveTimeout);
            try
            {
                transport = await TurnStreamConnection.ConnectAsync(
                    serverEndPoint,
                    uri.Transport,
                    uri.Host,
                    server.Tls,
                    NormalizeBindAddress(localEndPoint.Address, address.AddressFamily),
                    connecting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        return await AllocateOnTransportAsync(server, transport, externallyRead: false, effectiveTimeout, refreshPolicy, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Allocates over <paramref name="transport"/>, which the allocation owns from here on (it is disposed when the
    /// allocation fails or is disposed; a shared UDP socket inside it stays open). With <paramref name="externallyRead"/>
    /// the allocation never reads the transport after the Allocate exchange: whoever reads it, such as an ICE agent,
    /// hands TURN control responses to <see cref="DeliverControl"/>. With <paramref name="exchange"/>, each Allocate request
    /// goes through it instead of a send and receive on the transport (an ICE factory's gathering, which runs several
    /// server transactions on one UDP socket at once).
    /// </summary>
    internal static async ValueTask<TurnRelayAllocation?> AllocateOnTransportAsync(
        IceServerOptions server,
        TurnServerTransport transport,
        bool externallyRead,
        TimeSpan effectiveTimeout,
        TurnRefreshPolicy? refreshPolicy,
        CancellationToken cancellationToken,
        TurnAllocateExchange? exchange = null)
    {
        TurnServerTransport? owned = transport;
        try
        {
            if (!HasUsableCredentials(server))
            {
                return null;
            }

            byte[] transactionId = new byte[StunMessage.TransactionIdLength];
            byte[] request = new byte[576];
            byte[] response = new byte[576];
            string? realm = server.Realm;
            string? nonce = server.Nonce;
            byte[]? key = !string.IsNullOrEmpty(realm) && !string.IsNullOrEmpty(nonce)
                ? StunMessage.CreateLongTermCredentialKey(server.Username!, realm, server.Credential!)
                : null;

            StunBindingMessage.CreateTransactionId(transactionId);
            TurnAllocationStatus writeStatus = key is null
                ? TurnAllocationMessage.TryWriteUdpAllocateRequest(request, transactionId, out int requestLength)
                : TurnAllocationMessage.TryWriteAuthenticatedUdpAllocateRequest(
                    request,
                    transactionId,
                    server.Username!,
                    realm!,
                    nonce!,
                    key,
                    out requestLength);
            if (writeStatus != TurnAllocationStatus.Success)
            {
                return null;
            }

            int receivedBytes = await ExchangeAllocateAsync(transport, exchange, request.AsMemory(0, requestLength), response, effectiveTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (receivedBytes <= 0)
            {
                return null;
            }

            TurnAllocationStatus successStatus = TurnAllocationMessage.TryParseAllocateSuccessResponse(
                response.AsSpan(0, receivedBytes),
                transactionId,
                out IPEndPoint relayedEndPoint,
                out TimeSpan lifetime);
            if (successStatus == TurnAllocationStatus.Success &&
                key is not null &&
                !TurnAllocationMessage.TryVerifyMessageIntegrity(response.AsSpan(0, receivedBytes), key))
            {
                // RFC 8489 section 9.2.4: an authenticated request's success must verify with the same key.
                return null;
            }

            if (successStatus != TurnAllocationStatus.Success)
            {
                TurnAllocationStatus challengeStatus = TurnAllocationMessage.TryParseChallengeResponse(
                    response.AsSpan(0, receivedBytes),
                    transactionId,
                    out TurnAllocationChallenge challenge);
                if (challengeStatus is not (TurnAllocationStatus.Unauthorized or TurnAllocationStatus.StaleNonce))
                {
                    return null;
                }

                realm = challenge.Realm;
                nonce = challenge.Nonce;
                key = StunMessage.CreateLongTermCredentialKey(server.Username!, realm, server.Credential!);
                StunBindingMessage.CreateTransactionId(transactionId);
                writeStatus = TurnAllocationMessage.TryWriteAuthenticatedUdpAllocateRequest(
                    request,
                    transactionId,
                    server.Username!,
                    realm,
                    nonce,
                    key,
                    out requestLength);
                if (writeStatus != TurnAllocationStatus.Success)
                {
                    return null;
                }

                receivedBytes = await ExchangeAllocateAsync(transport, exchange, request.AsMemory(0, requestLength), response, effectiveTimeout, cancellationToken)
                    .ConfigureAwait(false);
                if (receivedBytes <= 0 ||
                    TurnAllocationMessage.TryParseAllocateSuccessResponse(
                        response.AsSpan(0, receivedBytes),
                        transactionId,
                        out relayedEndPoint,
                        out lifetime) != TurnAllocationStatus.Success ||
                    !TurnAllocationMessage.TryVerifyMessageIntegrity(response.AsSpan(0, receivedBytes), key))
                {
                    return null;
                }
            }

            if (string.IsNullOrEmpty(realm) || string.IsNullOrEmpty(nonce) || key is null)
            {
                return null;
            }

            var allocation = new TurnRelayAllocation(
                transport,
                externallyRead,
                CreateCandidate(relayedEndPoint, lifetime, transport.Protocol),
                lifetime,
                server.Username!,
                server.Credential!,
                realm,
                nonce,
                key,
                effectiveTimeout,
                refreshPolicy ?? new TurnRefreshPolicy());
            owned = null;
            return allocation;
        }
        catch (Exception ex) when (ex is IOException)
        {
            // The TCP or TLS connection closed during the exchange.
            return null;
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Gets the candidate priority of a relay (RFC 8445 section 5.1.2.1): type preference 0 for relayed, and a local
    /// preference by transport to the server, UDP over TCP over TLS (section 5.1.2.2), so UDP relays are tried first.
    /// </summary>
    internal static uint RelayPriority(IceServerTransport transport)
    {
        uint localPreference = transport switch
        {
            IceServerTransport.Udp => 65535u,
            IceServerTransport.Tcp => 32767u,
            _ => 16383u
        };
        return (localPreference << 8) | 255u;
    }

    private static IceCandidate CreateCandidate(IPEndPoint relayedEndPoint, TimeSpan lifetime, IceServerTransport transport)
    {
        string protocol = transport switch
        {
            IceServerTransport.Udp => "udp",
            IceServerTransport.Tcp => "tcp",
            _ => "tls"
        };

        // The candidate line's transport is the relayed transport, always UDP; relay-protocol names the transport to the
        // server, as browsers report it. The related address would reveal the host behind the relay, which relay-only
        // exists to hide; browsers advertise 0.0.0.0 0 for relay candidates in that mode, and so does HPD. A foundation
        // differs by server transport (RFC 8445 section 5.1.1.3).
        return new IceCandidate
        {
            Foundation = "relay" + protocol,
            ComponentId = 1,
            Transport = "UDP",
            Priority = RelayPriority(transport),
            EndPoint = relayedEndPoint,
            CandidateType = IceCandidateType.Relay,
            ExtensionAttributes = new[]
            {
                new IceCandidateAttribute { Name = "raddr", Value = "0.0.0.0" },
                new IceCandidateAttribute { Name = "rport", Value = "0" },
                new IceCandidateAttribute { Name = "relay-protocol", Value = protocol },
                new IceCandidateAttribute { Name = "turn-lifetime", Value = ((uint)lifetime.TotalSeconds).ToString(CultureInfo.InvariantCulture) }
            }
        };
    }

    /// <inheritdoc />
    public async ValueTask<bool> CreatePermissionAsync(IPEndPoint peerEndPoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        bool created = await SendControlRequestAsync(
            (Span<byte> destination, ReadOnlySpan<byte> transactionId, in Credentials credentials, out int bytesWritten) =>
                TurnAllocationMessage.TryWriteAuthenticatedCreatePermissionRequest(
                    destination,
                    transactionId,
                    peerEndPoint,
                    credentials.Username,
                    credentials.Realm,
                    credentials.Nonce,
                    credentials.Key,
                    out bytesWritten),
            TurnAllocationMessage.TryParseCreatePermissionSuccessResponse,
            cancellationToken).ConfigureAwait(false);
        if (created)
        {
            lock (gate)
            {
                permissions[peerEndPoint.Address] = peerEndPoint;
            }
        }

        return created;
    }

    /// <inheritdoc />
    public async ValueTask<bool> BindChannelAsync(
        ushort channelNumber,
        IPEndPoint peerEndPoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        bool bound = await SendControlRequestAsync(
            (Span<byte> destination, ReadOnlySpan<byte> transactionId, in Credentials credentials, out int bytesWritten) =>
                TurnAllocationMessage.TryWriteAuthenticatedChannelBindRequest(
                    destination,
                    transactionId,
                    channelNumber,
                    peerEndPoint,
                    credentials.Username,
                    credentials.Realm,
                    credentials.Nonce,
                    credentials.Key,
                    out bytesWritten),
            TurnAllocationMessage.TryParseChannelBindSuccessResponse,
            cancellationToken).ConfigureAwait(false);
        if (bound)
        {
            lock (gate)
            {
                channels[channelNumber] = peerEndPoint;
            }
        }

        return bound;
    }

    /// <inheritdoc />
    /// <remarks>
    /// While the returned path is open, TURN control responses arrive through it, so the path must
    /// keep being read for background refreshes to succeed. Over TCP and TLS the path reports
    /// <see cref="PathState.Failed"/> and completes its receives once the connection is lost.
    /// </remarks>
    public async ValueTask<IDatagramPath?> OpenChannelDataPathAsync(
        ushort channelNumber,
        IPEndPoint peerEndPoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peerEndPoint);
        if (disposed ||
            !await CreatePermissionAsync(peerEndPoint, cancellationToken).ConfigureAwait(false) ||
            !await BindChannelAsync(channelNumber, peerEndPoint, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Interlocked.Increment(ref openChannelPaths);
        return new TurnChannelDataDatagramPath(
            connection.CreatePath(),
            channelNumber,
            maximumPayloadLength: 1500,
            DispatchControlResponse,
            () => Interlocked.Decrement(ref openChannelPaths));
    }

    /// <inheritdoc />
    public async ValueTask<bool> RefreshAsync(TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        TimeSpan? granted = null;
        bool refreshed = await SendControlRequestAsync(
            (Span<byte> destination, ReadOnlySpan<byte> transactionId, in Credentials credentials, out int bytesWritten) =>
                TurnAllocationMessage.TryWriteAuthenticatedRefreshRequest(
                    destination,
                    transactionId,
                    lifetime,
                    credentials.Username,
                    credentials.Realm,
                    credentials.Nonce,
                    credentials.Key,
                    out bytesWritten),
            (ReadOnlySpan<byte> packet, ReadOnlySpan<byte> transactionId) =>
                TurnAllocationMessage.TryParseRefreshSuccessResponse(packet, transactionId, out granted),
            cancellationToken).ConfigureAwait(false);
        if (refreshed)
        {
            // RFC 8656 section 7.3: the server decides the lifetime; the requested one is only a hint.
            TimeSpan effective = granted ?? lifetime;
            Lifetime = effective;
            lock (gate)
            {
                expiresAt = clock.Elapsed + effective;
            }
        }

        return refreshed;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposing, 1) != 0)
        {
            return;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await refreshLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            if (!IsExpired && !connection.IsLost)
            {
                // When someone else reads the transport it may already be gone, so the delete is sent but not
                // waited on for long; the server expires the allocation anyway.
                using var source = new CancellationTokenSource(externallyRead ? TimeSpan.FromMilliseconds(250) : timeout);
                _ = await RefreshAsync(TimeSpan.Zero, source.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            disposed = true;
            events.Complete();
            await connection.DisposeAsync().ConfigureAwait(false);
            stopping.Dispose();
        }
    }

    /// <summary>
    /// Calls <paramref name="observer"/> once when the relay is gone: its refreshes failed until it expired, or its TCP
    /// or TLS connection was lost. Called at once when that already happened.
    /// </summary>
    internal void ObserveLoss(Action<TurnRelayAllocation> observer)
    {
        lock (gate)
        {
            if (!lossSignaled)
            {
                lossObserver = observer;
                return;
            }
        }

        observer(this);
    }

    /// <summary>
    /// Gets the channel number for a peer, stable for the allocation's life, so a reconnect binds the
    /// same channel to the same peer (a refresh) rather than a second one.
    /// </summary>
    internal bool TryGetChannelFor(IPEndPoint peer, out ushort channel)
    {
        lock (gate)
        {
            if (assignedChannels.TryGetValue(peer, out channel))
            {
                return true;
            }

            if (nextChannel > TurnChannelDataMessage.MaximumChannelNumber)
            {
                return false;
            }

            channel = nextChannel++;
            assignedChannels[peer] = channel;
            return true;
        }
    }

    /// <summary>Hands the allocation a TURN control response that someone else read from its transport.</summary>
    internal void DeliverControl(ReadOnlySpan<byte> message) => DispatchControlResponse(message);

    /// <summary>Wraps a path to the server in ChannelData for one bound channel, routing control responses back here.</summary>
    internal IDatagramPath CreateSharedChannelPath(IDatagramPath serverPath, ushort channel) =>
        new TurnChannelDataDatagramPath(serverPath, channel, maximumPayloadLength: 1500, DispatchControlResponse, onDisposed: null);

    private static bool HasUsableCredentials(IceServerOptions server) =>
        !string.IsNullOrEmpty(server.Username) &&
        !string.IsNullOrEmpty(server.Credential) &&
        StunSaslPrep.TryPrepare(server.Credential, out _);

    private async Task WatchConnectionAsync()
    {
        await connection.Lost.ConfigureAwait(false);
        if (Volatile.Read(ref disposing) != 0)
        {
            return;
        }

        PendingControl? pending;
        lock (gate)
        {
            pending = pendingControl;
        }

        // A request waiting for its answer fails now instead of at its timeout.
        pending?.Completion.TrySetResult(0);
        string reason = (connection as TurnStreamConnection)?.LossReason ?? "The connection to the TURN server was lost.";
        SignalLoss(TurnAllocationEventKind.ConnectionLost, reason);
        try
        {
            stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void SignalLoss(TurnAllocationEventKind kind, string reason)
    {
        Action<TurnRelayAllocation>? observer;
        lock (gate)
        {
            if (lossSignaled)
            {
                return;
            }

            lossSignaled = true;
            LossKind = kind;
            LossReason = reason;
            IsExpired = true;
            observer = lossObserver;
        }

        events.Enqueue(new TurnAllocationEvent { Kind = kind, Message = reason });
        observer?.Invoke(this);
    }

    private async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
    {
        TimeSpan nextAllocationRefresh = ScheduleAllocationRefresh(clock.Elapsed);
        TimeSpan nextBindingRefresh = clock.Elapsed + refreshPolicy.BindingRefreshInterval;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan next = nextAllocationRefresh < nextBindingRefresh ? nextAllocationRefresh : nextBindingRefresh;
                TimeSpan delay = next - clock.Elapsed;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                if (clock.Elapsed >= nextAllocationRefresh)
                {
                    TimeSpan requested = Lifetime > TimeSpan.Zero ? Lifetime : TimeSpan.FromMinutes(10);
                    if (await RefreshAsync(requested, cancellationToken).ConfigureAwait(false))
                    {
                        events.Enqueue(new TurnAllocationEvent { Kind = TurnAllocationEventKind.AllocationRefreshed });
                        nextAllocationRefresh = ScheduleAllocationRefresh(clock.Elapsed);
                    }
                    else if (HasExpired())
                    {
                        SignalLoss(TurnAllocationEventKind.Expired, "The TURN allocation lifetime passed without a successful refresh.");
                        return;
                    }
                    else
                    {
                        events.Enqueue(new TurnAllocationEvent
                        {
                            Kind = TurnAllocationEventKind.RefreshFailed,
                            Message = "The TURN allocation refresh failed and will be retried."
                        });
                        nextAllocationRefresh = clock.Elapsed + refreshPolicy.RetryInterval;
                    }
                }

                if (clock.Elapsed >= nextBindingRefresh)
                {
                    if (await RefreshBindingsAsync(cancellationToken).ConfigureAwait(false))
                    {
                        events.Enqueue(new TurnAllocationEvent { Kind = TurnAllocationEventKind.BindingsRefreshed });
                        nextBindingRefresh = clock.Elapsed + refreshPolicy.BindingRefreshInterval;
                    }
                    else
                    {
                        events.Enqueue(new TurnAllocationEvent
                        {
                            Kind = TurnAllocationEventKind.RefreshFailed,
                            Message = "A TURN permission or channel binding refresh failed and will be retried."
                        });
                        nextBindingRefresh = clock.Elapsed + refreshPolicy.RetryInterval;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private TimeSpan ScheduleAllocationRefresh(TimeSpan now)
    {
        TimeSpan beforeExpiry = Lifetime - refreshPolicy.AllocationRefreshMargin;
        TimeSpan half = Lifetime / 2;
        return now + (beforeExpiry > half ? beforeExpiry : half);
    }

    private bool HasExpired()
    {
        lock (gate)
        {
            return clock.Elapsed >= expiresAt;
        }
    }

    private async ValueTask<bool> RefreshBindingsAsync(CancellationToken cancellationToken)
    {
        KeyValuePair<ushort, IPEndPoint>[] channelSnapshot;
        List<IPEndPoint> permissionSnapshot = [];
        lock (gate)
        {
            channelSnapshot = [.. channels];
            HashSet<IPAddress> covered = [];
            foreach (KeyValuePair<ushort, IPEndPoint> channel in channelSnapshot)
            {
                covered.Add(channel.Value.Address);
            }

            foreach (KeyValuePair<IPAddress, IPEndPoint> permission in permissions)
            {
                if (!covered.Contains(permission.Key))
                {
                    permissionSnapshot.Add(permission.Value);
                }
            }
        }

        bool succeeded = true;

        // RFC 8656 section 12: re-binding a channel refreshes the binding and its peer's permission.
        foreach (KeyValuePair<ushort, IPEndPoint> channel in channelSnapshot)
        {
            succeeded &= await BindChannelAsync(channel.Key, channel.Value, cancellationToken).ConfigureAwait(false);
        }

        foreach (IPEndPoint peer in permissionSnapshot)
        {
            succeeded &= await CreatePermissionAsync(peer, cancellationToken).ConfigureAwait(false);
        }

        return succeeded;
    }

    private readonly struct Credentials
    {
        public required string Username { get; init; }

        public required string Realm { get; init; }

        public required string Nonce { get; init; }

        public required byte[] Key { get; init; }
    }

    private delegate TurnAllocationStatus TryWriteTurnRequest(
        Span<byte> destination,
        ReadOnlySpan<byte> transactionId,
        in Credentials credentials,
        out int bytesWritten);

    private delegate TurnAllocationStatus TryParseTurnSuccess(
        ReadOnlySpan<byte> packet,
        ReadOnlySpan<byte> transactionId);

    private async ValueTask<bool> SendControlRequestAsync(
        TryWriteTurnRequest writeRequest,
        TryParseTurnSuccess parseSuccess,
        CancellationToken cancellationToken)
    {
        if (disposed || connection.IsLost)
        {
            return false;
        }

        await controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] transactionId = new byte[StunMessage.TransactionIdLength];
            byte[] request = new byte[576];
            byte[] response = new byte[576];

            // One retry: a 401 or 438 carries the realm and nonce the server wants (RFC 8489 9.2.4).
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Credentials credentials;
                lock (gate)
                {
                    credentials = new Credentials
                    {
                        Username = username,
                        Realm = realm,
                        Nonce = nonce,
                        Key = longTermCredentialKey
                    };
                }

                StunBindingMessage.CreateTransactionId(transactionId);
                if (writeRequest(request, transactionId, credentials, out int requestLength) != TurnAllocationStatus.Success)
                {
                    return false;
                }

                int receivedBytes = await ExchangeAsync(
                    request.AsMemory(0, requestLength),
                    transactionId,
                    response,
                    cancellationToken).ConfigureAwait(false);
                if (receivedBytes <= 0)
                {
                    return false;
                }

                ReadOnlySpan<byte> packet = response.AsSpan(0, receivedBytes);
                if (parseSuccess(packet, transactionId) == TurnAllocationStatus.Success)
                {
                    // RFC 8489 section 9.2.4: a success response to an authenticated request must carry a
                    // MESSAGE-INTEGRITY made with the same key, or it is discarded.
                    return TurnAllocationMessage.TryVerifyMessageIntegrity(packet, credentials.Key);
                }

                if (TurnAllocationMessage.TryParseChallengeResponse(packet, transactionId, out TurnAllocationChallenge challenge) is
                    not (TurnAllocationStatus.Unauthorized or TurnAllocationStatus.StaleNonce))
                {
                    return false;
                }

                lock (gate)
                {
                    if (!string.Equals(realm, challenge.Realm, StringComparison.Ordinal))
                    {
                        realm = challenge.Realm;
                        longTermCredentialKey = StunMessage.CreateLongTermCredentialKey(username, realm, password);
                    }

                    nonce = challenge.Nonce;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            return false;
        }
        finally
        {
            controlGate.Release();
        }
    }

    /// <summary>
    /// Sends a control request until a response with the same transaction id arrives or the timeout passes, retransmitting
    /// over UDP only. While someone else reads the transport (a ChannelData path, or an ICE agent), responses arrive
    /// through <see cref="DispatchControlResponse"/>; otherwise the allocation reads the transport itself.
    /// </summary>
    private async ValueTask<int> ExchangeAsync(
        ReadOnlyMemory<byte> request,
        byte[] transactionId,
        byte[] response,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var pending = new PendingControl(transactionId, response);
        lock (gate)
        {
            pendingControl = pending;
        }

        try
        {
            if (connection.IsLost)
            {
                return 0;
            }

            Task<int> received = externallyRead || Volatile.Read(ref openChannelPaths) > 0
                ? pending.Completion.Task
                : ReceiveDirectAsync(pending, timeoutSource.Token);
            TimeSpan retransmission = InitialRetransmissionTimeout;
            while (true)
            {
                await connection.SendAsync(request, timeoutSource.Token).ConfigureAwait(false);
                if (connection.IsReliable)
                {
                    return await received.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
                }

                Task finished = await Task.WhenAny(received, Task.Delay(retransmission, timeoutSource.Token)).ConfigureAwait(false);
                if (finished == received)
                {
                    return await received.ConfigureAwait(false);
                }

                timeoutSource.Token.ThrowIfCancellationRequested();
                retransmission *= 2;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(pendingControl, pending))
                {
                    pendingControl = null;
                }
            }
        }
    }

    private async Task<int> ReceiveDirectAsync(PendingControl pending, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        while (true)
        {
            int received = await connection.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (received <= 0)
            {
                return 0;
            }

            if (pending.TryComplete(buffer.AsSpan(0, received)))
            {
                return await pending.Completion.Task.ConfigureAwait(false);
            }
        }
    }

    private void DispatchControlResponse(ReadOnlySpan<byte> message)
    {
        PendingControl? pending;
        lock (gate)
        {
            pending = pendingControl;
        }

        pending?.TryComplete(message);
    }

    private sealed class PendingControl(byte[] transactionId, byte[] response)
    {
        public TaskCompletionSource<int> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryComplete(ReadOnlySpan<byte> message)
        {
            if (message.Length < StunMessage.HeaderLength ||
                message.Length > response.Length ||
                !message.Slice(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId) ||
                Completion.Task.IsCompleted)
            {
                return false;
            }

            message.CopyTo(response);
            return Completion.TrySetResult(message.Length);
        }
    }

    /// <summary>
    /// Sends one Allocate request and waits for the response that answers it: through <paramref name="exchange"/> when
    /// given, otherwise on the transport, retransmitting over UDP from 250 ms, doubling, until <paramref name="timeout"/>.
    /// Other messages that arrive first, such as a late answer to a STUN Binding request on a shared socket, are skipped.
    /// </summary>
    internal static async ValueTask<int> ExchangeAllocateAsync(
        TurnServerTransport transport,
        TurnAllocateExchange? exchange,
        ReadOnlyMemory<byte> request,
        byte[] response,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (exchange is not null)
        {
            return await exchange(transport.ServerEndPoint, request, response, cancellationToken).ConfigureAwait(false);
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        byte[] transactionId = request.Slice(8, StunMessage.TransactionIdLength).ToArray();
        Task<int> receiving = ReceiveMatchingAsync(transport, transactionId, response, timeoutSource.Token);
        try
        {
            TimeSpan retransmission = InitialRetransmissionTimeout;
            while (true)
            {
                await transport.SendAsync(request, timeoutSource.Token).ConfigureAwait(false);
                if (transport.IsReliable)
                {
                    return await receiving.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
                }

                Task finished = await Task.WhenAny(receiving, Task.Delay(retransmission, timeoutSource.Token)).ConfigureAwait(false);
                if (finished == receiving)
                {
                    return await receiving.ConfigureAwait(false);
                }

                timeoutSource.Token.ThrowIfCancellationRequested();
                retransmission *= 2;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            await timeoutSource.CancelAsync().ConfigureAwait(false);
            try
            {
                await receiving.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static async Task<int> ReceiveMatchingAsync(
        TurnServerTransport transport,
        byte[] transactionId,
        byte[] response,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            int received = await transport.ReceiveAsync(response, cancellationToken).ConfigureAwait(false);
            if (received <= 0)
            {
                return 0;
            }

            if (received >= StunMessage.HeaderLength &&
                response.AsSpan(8, StunMessage.TransactionIdLength).SequenceEqual(transactionId))
            {
                return received;
            }
        }
    }

    private static IPAddress? SelectCompatibleAddress(IPAddress[] addresses, AddressFamily addressFamily)
    {
        for (int i = 0; i < addresses.Length; i++)
        {
            if (addresses[i].AddressFamily == addressFamily)
            {
                return addresses[i];
            }
        }

        return addresses.Length == 0 ? null : addresses[0];
    }

    private static IPAddress NormalizeBindAddress(IPAddress address, AddressFamily addressFamily)
    {
        if (addressFamily == AddressFamily.InterNetworkV6)
        {
            return address.AddressFamily == AddressFamily.InterNetworkV6 && !address.Equals(IPAddress.IPv6Loopback)
                ? address
                : IPAddress.IPv6Any;
        }

        return address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Loopback)
            ? address
            : IPAddress.Any;
    }
}
