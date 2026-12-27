#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Stun;
using HPD.Media.WebRTC;

namespace HPD.Media.Tests.Shared;

/// <summary>
/// A small TURN server that really relays, for tests: long-term credentials with a 401 challenge,
/// signed success responses, one UDP relay socket per allocation, permissions, ChannelBind, Refresh
/// (zero deletes), and ChannelData both ways. Like coturn it sends ChannelData without padding over
/// UDP and drops peer traffic that has no permission. It records every peer address its relays see.
/// With <c>streams: true</c> it also listens for TURN over TCP and over TLS (RFC 5766 section 2.1), with a
/// self-signed certificate for <c>localhost</c> made in the test: one allocation per connection, messages
/// delimited on the stream, ChannelData padded to four bytes, and the allocation deleted when its
/// connection closes. Like a real server it answers a second Allocate on a 5-tuple that has an allocation with 437
/// (Allocation Mismatch). It can answer successful Allocates late (once <c>allocationGate</c> completes), as a far or busy server does,
/// and its accepted credentials can change (<see cref="AcceptCredentials"/>, <see cref="RevokeCredentials"/>), as
/// short-lived TURN credentials do.
/// </summary>
internal sealed class RelayingTurnServer : IAsyncDisposable
{
    public const string Username = "relay-user";
    public const string Password = "relay-pass";
    private const string Realm = "relay.test";
    private const string Nonce = "relay-nonce";

    private readonly Socket socket;
    private readonly TcpListener? tcp;
    private readonly TcpListener? tls;
    private readonly ConcurrentDictionary<string, byte[]> keys = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> allocatedUsernames = new();
    private readonly Task allocationGate;
    private readonly ConcurrentDictionary<object, Allocation> allocations = new();
    private readonly ConcurrentDictionary<StreamClient, bool> streamClients = new();
    private readonly ConcurrentQueue<IPEndPoint> peerSources = new();
    private readonly ConcurrentQueue<IPEndPoint> relayedEver = new();
    private readonly ConcurrentQueue<string> tlsServerNames = new();
    private readonly CancellationTokenSource stop = new();
    private readonly List<Task> loops = [];

    public RelayingTurnServer(bool streams = false, Task? allocationGate = null)
    {
        this.allocationGate = allocationGate ?? Task.CompletedTask;
        AcceptCredentials(Username, Password);
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        loops.Add(Task.Run(() => RunAsync(stop.Token)));
        if (streams)
        {
            Certificate = CreateCertificate();
            tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            tls = new TcpListener(IPAddress.Loopback, 0);
            tls.Start();
            loops.Add(Task.Run(() => AcceptAsync(tcp, secure: false, stop.Token)));
            loops.Add(Task.Run(() => AcceptAsync(tls, secure: true, stop.Token)));
        }
    }

    public IPEndPoint EndPoint => (IPEndPoint)socket.LocalEndPoint!;

    /// <summary>Gets the TCP listener's endpoint, with <c>streams: true</c>.</summary>
    public IPEndPoint TcpEndPoint => (IPEndPoint)tcp!.LocalEndpoint;

    /// <summary>Gets the TLS listener's endpoint, with <c>streams: true</c>.</summary>
    public IPEndPoint TlsEndPoint => (IPEndPoint)tls!.LocalEndpoint;

    /// <summary>Gets the self-signed certificate of the TLS listener (subject and SAN <c>localhost</c>).</summary>
    public X509Certificate2? Certificate { get; }

    public IceServerOptions Options => new()
    {
        Uri = new Uri($"turn:127.0.0.1:{EndPoint.Port}"),
        Username = Username,
        Credential = Password
    };

    /// <summary>Gets <c>turn:127.0.0.1:port?transport=tcp</c> for the TCP listener.</summary>
    public IceServerOptions TcpOptions => new()
    {
        Uri = new Uri($"turn:127.0.0.1:{TcpEndPoint.Port}?transport=tcp"),
        Username = Username,
        Credential = Password
    };

    /// <summary>Gets <c>turns:localhost:port?transport=tcp</c> for the TLS listener, trusting the test certificate only.</summary>
    public IceServerOptions TlsOptions => new()
    {
        Uri = new Uri($"turns:localhost:{TlsEndPoint.Port}?transport=tcp"),
        Username = Username,
        Credential = Password,
        Tls = new TurnTlsOptions { RemoteCertificateValidation = TrustsTestCertificate }
    };

    /// <summary>Gets every source address that sent to a relayed address.</summary>
    public IPEndPoint[] PeerSources => [.. peerSources];

    /// <summary>Gets every relayed address handed out, including those of deleted allocations.</summary>
    public IPEndPoint[] RelayedEndPoints => [.. relayedEver];

    /// <summary>Gets the SNI names TLS clients sent.</summary>
    public string[] TlsServerNames => [.. tlsServerNames];

    /// <summary>Gets the username of every successful Allocate, in order.</summary>
    public string[] AllocatedUsernames => [.. allocatedUsernames];

    /// <summary>Accepts requests signed with these credentials from now on (as well as those accepted already).</summary>
    public void AcceptCredentials(string username, string password) =>
        keys[username] = StunMessage.CreateLongTermCredentialKey(username, Realm, password);

    /// <summary>Stops accepting a username's credentials: its requests get 401, as when short-lived credentials expire.</summary>
    public void RevokeCredentials(string username) => keys.TryRemove(username, out _);

    /// <summary>Gets <see cref="Options"/> with other credentials.</summary>
    public IceServerOptions OptionsWith(string username, string password) => new()
    {
        Uri = Options.Uri,
        Username = username,
        Credential = password
    };

    /// <summary>Gets <see cref="TcpOptions"/> with other credentials.</summary>
    public IceServerOptions TcpOptionsWith(string username, string password) => new()
    {
        Uri = TcpOptions.Uri,
        Username = username,
        Credential = password
    };

    /// <summary>Gets the number of live allocations.</summary>
    public int AllocationCount => allocations.Count;

    /// <summary>Gets the number of Refresh requests with a lifetime of zero (deletes) received.</summary>
    public int Deletes;

    /// <summary>Gets the number of Refresh requests with a non-zero lifetime received.</summary>
    public int Refreshes;

    public int ChannelDataRelayed;

    /// <summary>Gets the number of open TCP and TLS client connections.</summary>
    public int StreamConnectionCount => streamClients.Count;

    /// <summary>Closes every TCP and TLS client connection, as a server restart or a dropped network would.</summary>
    public void DropStreamConnections()
    {
        foreach (StreamClient client in streamClients.Keys)
        {
            client.Abort();
        }
    }

    public bool TrustsTestCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        certificate is not null &&
        Certificate is not null &&
        certificate.GetCertHashString() == Certificate.GetCertHashString() &&
        (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None;

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        socket.Dispose();
        tcp?.Stop();
        tls?.Stop();
        DropStreamConnections();
        foreach (Allocation allocation in allocations.Values)
        {
            allocation.Dispose();
        }

        try
        {
            await Task.WhenAll(loops);
        }
        catch (Exception)
        {
        }

        Certificate?.Dispose();
    }

    private static X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));

        // Exported and reloaded so the private key is usable by SslStream on every platform.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), password: null);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        byte[] response = new byte[512];
        byte[] transactionId = new byte[12];
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
            }
            catch (Exception)
            {
                return;
            }

            var client = (IPEndPoint)result.RemoteEndPoint;
            ReadOnlyMemory<byte> packet = buffer.AsMemory(0, result.ReceivedBytes);
            if ((packet.Span[0] & 0xC0) == 0x40)
            {
                RelayChannelDataFromClient(client, packet.Span);
                continue;
            }

            int written = HandleRequest(client, new UdpClientSink(this, client), packet.Span, transactionId, response, out bool allocated);
            if (written > 0 && allocated && !allocationGate.IsCompleted)
            {
                byte[] late = response.AsSpan(0, written).ToArray();
                _ = Task.Run(async () =>
                {
                    await allocationGate.WaitAsync(cancellationToken);
                    await socket.SendToAsync(late, SocketFlags.None, client, cancellationToken);
                }, CancellationToken.None).ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            }
            else if (written > 0)
            {
                await socket.SendToAsync(response.AsMemory(0, written), SocketFlags.None, client, cancellationToken);
            }
        }
    }

    private async Task AcceptAsync(TcpListener listener, bool secure, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await listener.AcceptSocketAsync(cancellationToken);
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => ServeStreamAsync(accepted, secure, cancellationToken), CancellationToken.None);
        }
    }

    private async Task ServeStreamAsync(Socket accepted, bool secure, CancellationToken cancellationToken)
    {
        accepted.NoDelay = true;
        Stream stream = new NetworkStream(accepted, ownsSocket: true);
        try
        {
            if (secure)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = ssl;
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate }, cancellationToken);
                tlsServerNames.Enqueue(ssl.TargetHostName);
            }
        }
        catch (Exception)
        {
            await stream.DisposeAsync();
            return;
        }

        var client = new StreamClient(accepted, stream);
        streamClients[client] = true;
        byte[] buffer = new byte[TurnStreamFraming.MaxFrameLength];
        byte[] response = new byte[512];
        byte[] transactionId = new byte[12];
        int buffered = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(buffered), cancellationToken);
                if (read == 0)
                {
                    return;
                }

                buffered += read;
                int consumed = 0;
                while (TurnStreamFraming.TryGetFrameLength(buffer.AsSpan(consumed, buffered - consumed), out int length) == TurnStreamFrameStatus.Success &&
                    buffered - consumed >= length)
                {
                    ReadOnlySpan<byte> frame = buffer.AsSpan(consumed, length);
                    if ((frame[0] & 0xC0) == 0x40)
                    {
                        RelayChannelDataFromClient(client, frame);
                    }
                    else
                    {
                        int written = HandleRequest(client, client, frame, transactionId, response, out bool allocated);
                        if (written > 0 && allocated && !allocationGate.IsCompleted)
                        {
                            await allocationGate.WaitAsync(cancellationToken);
                        }

                        if (written > 0)
                        {
                            await client.SendAsync(response.AsMemory(0, written));
                        }
                    }

                    consumed += length;
                }

                buffer.AsSpan(consumed, buffered - consumed).CopyTo(buffer);
                buffered -= consumed;
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            streamClients.TryRemove(client, out _);
            client.Abort();

            // The allocation lives as long as its connection.
            if (allocations.TryRemove(client, out Allocation? allocation))
            {
                allocation.Dispose();
            }
        }
    }

    private int HandleRequest(object client, IClientSink sink, ReadOnlySpan<byte> packet, byte[] transactionId, byte[] response, out bool allocated)
    {
        allocated = false;
        if (packet.Length < 20)
        {
            return 0;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
        string? username = null;
        byte[]? key = null;
        foreach ((string name, byte[] candidate) in keys)
        {
            if (TurnAllocationMessage.TryVerifyMessageIntegrity(packet, candidate))
            {
                (username, key) = (name, candidate);
                break;
            }
        }

        bool authenticated = key is not null;
        int written;
        switch (type)
        {
            case 0x0003 when TurnAllocationMessage.TryParseUdpAllocateRequest(packet, transactionId) == TurnAllocationStatus.Success:
                if (!authenticated)
                {
                    _ = TurnAllocationMessage.TryWriteChallengeResponse(response, transactionId, TurnRequestKind.Allocate, 401, Realm, Nonce, out written);
                    return written;
                }

                string transaction = Convert.ToHexString(transactionId);
                if (allocations.TryGetValue(client, out Allocation? existing) &&
                    !string.Equals(existing.Transaction, transaction, StringComparison.Ordinal))
                {
                    // RFC 8656 section 7.2: one allocation per 5-tuple; a retransmission of its Allocate is answered again.
                    return WriteAllocationMismatch(response, transactionId);
                }

                Allocation allocation = allocations.GetOrAdd(client, _ =>
                {
                    allocatedUsernames.Enqueue(username!);
                    return new Allocation(this, sink) { Transaction = transaction };
                });
                allocated = true;
                _ = TurnAllocationMessage.TryWriteAllocateSuccessResponse(response, transactionId, allocation.Relayed, TimeSpan.FromSeconds(600), out written);
                return Sign(response, written, key!);

            case 0x0008 when authenticated &&
                TurnAllocationMessage.TryParseCreatePermissionRequest(packet, transactionId, out IPEndPoint permitted) == TurnAllocationStatus.Success &&
                allocations.TryGetValue(client, out Allocation? forPermission):
                forPermission.Permit(permitted.Address);
                _ = TurnAllocationMessage.TryWriteCreatePermissionSuccessResponse(response, transactionId, out written);
                return Sign(response, written, key!);

            case 0x0009 when authenticated &&
                TurnAllocationMessage.TryParseChannelBindRequest(packet, transactionId, out ushort channel, out IPEndPoint peer) == TurnAllocationStatus.Success &&
                allocations.TryGetValue(client, out Allocation? forChannel):
                forChannel.Bind(channel, peer);
                _ = TurnAllocationMessage.TryWriteChannelBindSuccessResponse(response, transactionId, out written);
                return Sign(response, written, key!);

            case 0x0004 when authenticated &&
                TurnAllocationMessage.TryParseRefreshRequest(packet, transactionId, out TimeSpan lifetime) == TurnAllocationStatus.Success:
                if (lifetime == TimeSpan.Zero)
                {
                    Interlocked.Increment(ref Deletes);
                    if (allocations.TryRemove(client, out Allocation? deleted))
                    {
                        deleted.Dispose();
                    }
                }
                else
                {
                    Interlocked.Increment(ref Refreshes);
                }

                _ = TurnAllocationMessage.TryWriteRefreshSuccessResponse(response, transactionId, lifetime, out written);
                return Sign(response, written, key!);

            default:
                return 0;
        }
    }

    private static int Sign(byte[] response, int written, byte[] key)
    {
        return TurnAllocationMessage.TryAppendMessageIntegrity(response, ref written, key) == TurnAllocationStatus.Success ? written : 0;
    }

    /// <summary>A 437 (Allocation Mismatch) error response to an Allocate (RFC 8489 section 14.8 ERROR-CODE).</summary>
    private static int WriteAllocationMismatch(byte[] response, byte[] transactionId)
    {
        ReadOnlySpan<byte> reason = "Allocation Mismatch"u8;
        int valueLength = 4 + reason.Length;
        int padded = (valueLength + 3) & ~3;
        response.AsSpan(0, 24 + padded).Clear();
        BinaryPrimitives.WriteUInt16BigEndian(response, 0x0113);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), (ushort)(4 + padded));
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4), StunMessage.MagicCookie);
        transactionId.AsSpan(0, 12).CopyTo(response.AsSpan(8));
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(20), 0x0009);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(22), (ushort)valueLength);
        response[26] = 4;
        response[27] = 37;
        reason.CopyTo(response.AsSpan(28));
        return 24 + padded;
    }

    private void RelayChannelDataFromClient(object client, ReadOnlySpan<byte> packet)
    {
        if (allocations.TryGetValue(client, out Allocation? allocation) &&
            TurnChannelDataMessage.TryParse(packet, out TurnChannelDataView view) == TurnChannelDataStatus.Success &&
            allocation.TryGetPeer(view.ChannelNumber, out IPEndPoint? peer))
        {
            Interlocked.Increment(ref ChannelDataRelayed);
            _ = allocation.Relay.SendTo(view.Payload, SocketFlags.None, peer!);
        }
    }

    /// <summary>Where the server sends a client its ChannelData: a UDP datagram, or a frame on the client's stream.</summary>
    private interface IClientSink
    {
        ValueTask SendChannelDataAsync(ushort channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
    }

    private sealed class UdpClientSink(RelayingTurnServer server, IPEndPoint client) : IClientSink
    {
        private readonly byte[] framed = new byte[2052];

        public async ValueTask SendChannelDataAsync(ushort channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            // ChannelData without the optional padding, as coturn sends it over UDP.
            BinaryPrimitives.WriteUInt16BigEndian(framed, channel);
            BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(2), (ushort)payload.Length);
            payload.CopyTo(framed.AsMemory(4));
            _ = await server.socket.SendToAsync(framed.AsMemory(0, 4 + payload.Length), SocketFlags.None, client, cancellationToken);
        }
    }

    private sealed class StreamClient(Socket socket, Stream stream) : IClientSink
    {
        private readonly SemaphoreSlim sendGate = new(1, 1);

        public async ValueTask SendAsync(ReadOnlyMemory<byte> message)
        {
            await sendGate.WaitAsync();
            try
            {
                await stream.WriteAsync(message);
                await stream.FlushAsync();
            }
            finally
            {
                sendGate.Release();
            }
        }

        public async ValueTask SendChannelDataAsync(ushort channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            // Over a stream ChannelData is padded to a multiple of four (RFC 5766 section 11.5).
            byte[] framed = new byte[TurnChannelDataMessage.GetEncodedLength(payload.Length)];
            _ = TurnChannelDataMessage.TryWrite(channel, payload.Span, framed, out int length);
            await SendAsync(framed.AsMemory(0, length));
        }

        public void Abort()
        {
            try
            {
                socket.LingerState = new LingerOption(true, 0);
                socket.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    private sealed class Allocation : IDisposable
    {
        private readonly RelayingTurnServer server;
        private readonly IClientSink client;
        private readonly ConcurrentDictionary<IPAddress, bool> permissions = new();
        private readonly ConcurrentDictionary<ushort, IPEndPoint> channels = new();
        private readonly ConcurrentDictionary<IPEndPoint, ushort> channelsByPeer = new();
        private readonly CancellationTokenSource stop = new();

        public Allocation(RelayingTurnServer server, IClientSink client)
        {
            this.server = server;
            this.client = client;
            Relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            Relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Relayed = (IPEndPoint)Relay.LocalEndPoint!;
            server.relayedEver.Enqueue(Relayed);
            _ = Task.Run(() => RelayFromPeersAsync(stop.Token));
        }

        public Socket Relay { get; }

        /// <summary>Gets the transaction id (hex) of the Allocate that created the allocation.</summary>
        public string Transaction { get; init; } = string.Empty;

        public IPEndPoint Relayed { get; }

        public void Permit(IPAddress address) => permissions[address] = true;

        public void Bind(ushort channel, IPEndPoint peer)
        {
            Permit(peer.Address);
            channels[channel] = peer;
            channelsByPeer[peer] = channel;
        }

        public bool TryGetPeer(ushort channel, out IPEndPoint? peer) => channels.TryGetValue(channel, out peer);

        public void Dispose()
        {
            stop.Cancel();
            Relay.Dispose();
        }

        private async Task RelayFromPeersAsync(CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[2048];
            while (!cancellationToken.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await Relay.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
                }
                catch (Exception)
                {
                    return;
                }

                var peer = (IPEndPoint)result.RemoteEndPoint;
                server.peerSources.Enqueue(peer);
                if (!permissions.ContainsKey(peer.Address) || !channelsByPeer.TryGetValue(peer, out ushort channel))
                {
                    continue;
                }

                try
                {
                    await client.SendChannelDataAsync(channel, buffer.AsMemory(0, result.ReceivedBytes), cancellationToken);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }
    }
}
