#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Stun;
using HPD.Media.WebRTC;

namespace HPD.Media.Tests.Shared;

/// <summary>
/// A small TURN server that really relays, for tests: long-term credentials with a 401 challenge,
/// signed success responses, one UDP relay socket per allocation, permissions, ChannelBind, Refresh
/// (zero deletes), and ChannelData both ways. Like coturn it sends ChannelData without padding and
/// drops peer traffic that has no permission. It records every peer address its relays see.
/// </summary>
internal sealed class RelayingTurnServer : IAsyncDisposable
{
    public const string Username = "relay-user";
    public const string Password = "relay-pass";
    private const string Realm = "relay.test";
    private const string Nonce = "relay-nonce";

    private readonly Socket socket;
    private readonly byte[] key = StunMessage.CreateLongTermCredentialKey(Username, Realm, Password);
    private readonly ConcurrentDictionary<IPEndPoint, Allocation> allocations = new();
    private readonly ConcurrentQueue<IPEndPoint> peerSources = new();
    private readonly ConcurrentQueue<IPEndPoint> relayedEver = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;

    public RelayingTurnServer()
    {
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        loop = Task.Run(() => RunAsync(stop.Token));
    }

    public IPEndPoint EndPoint => (IPEndPoint)socket.LocalEndPoint!;

    public IceServerOptions Options => new()
    {
        Uri = new Uri($"turn:127.0.0.1:{EndPoint.Port}"),
        Username = Username,
        Credential = Password
    };

    /// <summary>Gets every source address that sent to a relayed address.</summary>
    public IPEndPoint[] PeerSources => [.. peerSources];

    /// <summary>Gets every relayed address handed out, including those of deleted allocations.</summary>
    public IPEndPoint[] RelayedEndPoints => [.. relayedEver];

    public int ChannelDataRelayed;

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        socket.Dispose();
        foreach (Allocation allocation in allocations.Values)
        {
            allocation.Dispose();
        }

        try
        {
            await loop;
        }
        catch (Exception)
        {
        }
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

            int written = HandleRequest(client, packet.Span, transactionId, response);
            if (written > 0)
            {
                await socket.SendToAsync(response.AsMemory(0, written), SocketFlags.None, client, cancellationToken);
            }
        }
    }

    private int HandleRequest(IPEndPoint client, ReadOnlySpan<byte> packet, byte[] transactionId, byte[] response)
    {
        if (packet.Length < 20)
        {
            return 0;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
        bool authenticated = TurnAllocationMessage.TryVerifyMessageIntegrity(packet, key);
        int written;
        switch (type)
        {
            case 0x0003 when TurnAllocationMessage.TryParseUdpAllocateRequest(packet, transactionId) == TurnAllocationStatus.Success:
                if (!authenticated)
                {
                    _ = TurnAllocationMessage.TryWriteChallengeResponse(response, transactionId, TurnRequestKind.Allocate, 401, Realm, Nonce, out written);
                    return written;
                }

                Allocation allocation = allocations.GetOrAdd(client, endpoint => new Allocation(this, endpoint));
                _ = TurnAllocationMessage.TryWriteAllocateSuccessResponse(response, transactionId, allocation.Relayed, TimeSpan.FromSeconds(600), out written);
                return Sign(response, written);

            case 0x0008 when authenticated &&
                TurnAllocationMessage.TryParseCreatePermissionRequest(packet, transactionId, out IPEndPoint permitted) == TurnAllocationStatus.Success &&
                allocations.TryGetValue(client, out Allocation? forPermission):
                forPermission.Permit(permitted.Address);
                _ = TurnAllocationMessage.TryWriteCreatePermissionSuccessResponse(response, transactionId, out written);
                return Sign(response, written);

            case 0x0009 when authenticated &&
                TurnAllocationMessage.TryParseChannelBindRequest(packet, transactionId, out ushort channel, out IPEndPoint peer) == TurnAllocationStatus.Success &&
                allocations.TryGetValue(client, out Allocation? forChannel):
                forChannel.Bind(channel, peer);
                _ = TurnAllocationMessage.TryWriteChannelBindSuccessResponse(response, transactionId, out written);
                return Sign(response, written);

            case 0x0004 when authenticated &&
                TurnAllocationMessage.TryParseRefreshRequest(packet, transactionId, out TimeSpan lifetime) == TurnAllocationStatus.Success:
                if (lifetime == TimeSpan.Zero && allocations.TryRemove(client, out Allocation? deleted))
                {
                    deleted.Dispose();
                }

                _ = TurnAllocationMessage.TryWriteRefreshSuccessResponse(response, transactionId, lifetime, out written);
                return Sign(response, written);

            default:
                return 0;
        }
    }

    private int Sign(byte[] response, int written)
    {
        return TurnAllocationMessage.TryAppendMessageIntegrity(response, ref written, key) == TurnAllocationStatus.Success ? written : 0;
    }

    private void RelayChannelDataFromClient(IPEndPoint client, ReadOnlySpan<byte> packet)
    {
        if (allocations.TryGetValue(client, out Allocation? allocation) &&
            TurnChannelDataMessage.TryParse(packet, out TurnChannelDataView view) == TurnChannelDataStatus.Success &&
            allocation.TryGetPeer(view.ChannelNumber, out IPEndPoint? peer))
        {
            Interlocked.Increment(ref ChannelDataRelayed);
            _ = allocation.Relay.SendTo(view.Payload, SocketFlags.None, peer!);
        }
    }

    private sealed class Allocation : IDisposable
    {
        private readonly RelayingTurnServer server;
        private readonly IPEndPoint client;
        private readonly ConcurrentDictionary<IPAddress, bool> permissions = new();
        private readonly ConcurrentDictionary<ushort, IPEndPoint> channels = new();
        private readonly ConcurrentDictionary<IPEndPoint, ushort> channelsByPeer = new();
        private readonly CancellationTokenSource stop = new();

        public Allocation(RelayingTurnServer server, IPEndPoint client)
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
            byte[] framed = new byte[2052];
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

                // ChannelData without the optional padding, as coturn sends it over UDP.
                BinaryPrimitives.WriteUInt16BigEndian(framed, channel);
                BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(2), (ushort)result.ReceivedBytes);
                buffer.AsSpan(0, result.ReceivedBytes).CopyTo(framed.AsSpan(4));
                try
                {
                    _ = await server.socket.SendToAsync(framed.AsMemory(0, 4 + result.ReceivedBytes), SocketFlags.None, client, cancellationToken);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }
    }
}
