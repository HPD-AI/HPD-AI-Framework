#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Media.Stun;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// TURN allocation lifecycle against a fake server that behaves like coturn: it challenges,
/// rotates nonces, verifies integrity with the current realm key, and can go silent.
/// </summary>
public sealed class TurnAllocationRefreshTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly IPEndPoint PeerA = new(IPAddress.Parse("198.51.100.10"), 1000);
    private static readonly IPEndPoint PeerB = new(IPAddress.Parse("198.51.100.20"), 2000);

    [Theory]
    [InlineData(TurnRequestKind.CreatePermission)]
    [InlineData(TurnRequestKind.ChannelBind)]
    [InlineData(TurnRequestKind.Refresh)]
    public async Task ControlRequest_RetriesOnceWithTheNonceFromAStaleNonceError(TurnRequestKind kind)
    {
        await using var server = new FakeTurnServer();
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy { Enabled = false });
        server.RejectNextWithStaleNonce(kind);

        bool succeeded = kind switch
        {
            TurnRequestKind.CreatePermission => await allocation.CreatePermissionAsync(PeerA),
            TurnRequestKind.ChannelBind => await allocation.BindChannelAsync(0x4001, PeerA),
            _ => await allocation.RefreshAsync(TimeSpan.FromSeconds(600))
        };

        Assert.True(succeeded);
        FakeTurnServer.Request[] requests = server.RequestsOf(kind);
        Assert.Equal(2, requests.Length);
        Assert.Equal("nonce-1", requests[0].Nonce);
        Assert.Equal("nonce-2", requests[1].Nonce);
    }

    [Fact]
    public async Task ControlRequests_AcceptSuccessResponsesThatCarryAttributesAndAValidIntegrity()
    {
        // coturn adds SOFTWARE, MESSAGE-INTEGRITY, and FINGERPRINT to these responses.
        await using var server = new FakeTurnServer();
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy { Enabled = false });

        Assert.True(await allocation.CreatePermissionAsync(PeerA));
        Assert.True(await allocation.BindChannelAsync(0x4001, PeerB));
        Assert.True(await allocation.RefreshAsync(TimeSpan.FromSeconds(600)));
    }

    [Theory]
    [InlineData(ResponseSigning.ForgedControl)]
    [InlineData(ResponseSigning.UnsignedControl)]
    public async Task ControlRequest_RejectsASuccessResponseWithoutAValidIntegrity(ResponseSigning signing)
    {
        // RFC 8489 section 9.2.4: the success of an authenticated request must verify with its key.
        await using var server = new FakeTurnServer { Signing = signing };
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy { Enabled = false });

        Assert.False(await allocation.CreatePermissionAsync(PeerA));
        Assert.False(await allocation.BindChannelAsync(0x4001, PeerB));
        Assert.False(await allocation.RefreshAsync(TimeSpan.FromSeconds(600)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Allocate_RejectsAnUnsignedSuccessResponse(bool presetCredentials)
    {
        // Without preset credentials the server challenges first and the retry is checked; with
        // them the first Allocate is already authenticated and its success is checked.
        await using var server = new FakeTurnServer { Signing = ResponseSigning.UnsignedAll };
        TurnRelayAllocation? allocation = await TurnRelayAllocation.AllocateAsync(
            new IceServerOptions
            {
                Uri = new Uri($"turn:127.0.0.1:{server.EndPoint.Port}"),
                Username = FakeTurnServer.Username,
                Credential = FakeTurnServer.Password,
                Realm = presetCredentials ? "example.org" : null,
                Nonce = presetCredentials ? "nonce-1" : null
            },
            new IPEndPoint(IPAddress.Loopback, 0),
            TimeSpan.FromSeconds(2),
            new TurnRefreshPolicy { Enabled = false });
        Assert.Null(allocation);
    }

    [Fact]
    public async Task Refresh_UsesTheLifetimeTheServerGrantsInsteadOfTheRequestedOne()
    {
        await using var server = new FakeTurnServer { GrantedRefreshSeconds = 120 };
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy { Enabled = false });

        Assert.True(await allocation.RefreshAsync(TimeSpan.FromSeconds(600)));
        Assert.Equal(TimeSpan.FromSeconds(120), allocation.Lifetime);
    }

    [Fact]
    public async Task ControlRequest_RecomputesTheKeyWhenAnUnauthorizedErrorChangesTheRealm()
    {
        await using var server = new FakeTurnServer();
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy { Enabled = false });
        server.RotateRealm("other.example.org");

        Assert.True(await allocation.CreatePermissionAsync(PeerA));

        // The second attempt verified against the new realm's key, or the server would have refused it.
        Assert.Equal(2, server.RequestsOf(TurnRequestKind.CreatePermission).Length);
    }

    [Fact]
    public async Task ControlRequest_GivesUpAfterOneRetry()
    {
        await using var server = new FakeTurnServer();
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy { Enabled = false });
        server.RejectNextWithStaleNonce(TurnRequestKind.CreatePermission, times: 2);

        Assert.False(await allocation.CreatePermissionAsync(PeerA));
        Assert.Equal(2, server.RequestsOf(TurnRequestKind.CreatePermission).Length);
    }

    [Fact]
    public async Task RefreshLoop_RefreshesTheAllocationBeforeItExpires()
    {
        await using var server = new FakeTurnServer { LifetimeSeconds = 1 };
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy
        {
            AllocationRefreshMargin = TimeSpan.FromMilliseconds(700),
            BindingRefreshInterval = TimeSpan.FromHours(1)
        });

        Assert.Equal(TurnAllocationEventKind.AllocationRefreshed, await ReadEvent(allocation));
        Assert.Equal(TurnAllocationEventKind.AllocationRefreshed, await ReadEvent(allocation));

        FakeTurnServer.Request[] refreshes = server.RequestsOf(TurnRequestKind.Refresh);
        Assert.True(refreshes.Length >= 2);
        Assert.All(refreshes, refresh => Assert.Equal(TimeSpan.FromSeconds(1), refresh.Lifetime));
        Assert.False(allocation.IsExpired);
    }

    [Fact]
    public async Task RefreshLoop_RebindsChannelsAndRefreshesPermissionsNotCoveredByAChannel()
    {
        await using var server = new FakeTurnServer();
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy
        {
            BindingRefreshInterval = TimeSpan.FromMilliseconds(150)
        });
        Assert.True(await allocation.CreatePermissionAsync(PeerA));
        Assert.True(await allocation.CreatePermissionAsync(PeerB));
        Assert.True(await allocation.BindChannelAsync(0x4001, PeerB));

        Assert.Equal(TurnAllocationEventKind.BindingsRefreshed, await ReadEvent(allocation));
        Assert.Equal(TurnAllocationEventKind.BindingsRefreshed, await ReadEvent(allocation));

        Assert.True(server.RequestsOf(TurnRequestKind.ChannelBind).Count(request => PeerB.Equals(request.Peer)) >= 3);
        Assert.True(server.RequestsOf(TurnRequestKind.CreatePermission).Count(request => PeerA.Equals(request.Peer)) >= 3);

        // PeerB's permission rides on its channel binding, so it is never refreshed on its own.
        Assert.Equal(1, server.RequestsOf(TurnRequestKind.CreatePermission).Count(request => PeerB.Equals(request.Peer)));
    }

    [Fact]
    public async Task RefreshLoop_KeepsWorkingThroughAnOpenChannelDataPath()
    {
        await using var server = new FakeTurnServer();
        await using TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy
        {
            BindingRefreshInterval = TimeSpan.FromMilliseconds(150)
        });
        await using IDatagramPath? path = await allocation.OpenChannelDataPathAsync(0x4002, PeerA);
        Assert.NotNull(path);
        byte[] buffer = new byte[1500];
        ValueTask<DatagramReceiveResult> reading = path.ReceiveAsync(buffer);

        // The path is the only reader; refresh responses must be handed from it to the allocation.
        Assert.Equal(TurnAllocationEventKind.BindingsRefreshed, await ReadEvent(allocation));
        Assert.Equal(TurnAllocationEventKind.BindingsRefreshed, await ReadEvent(allocation));

        byte[] media = [0x80, 0x60, 0x00, 0x11];
        await path.SendAsync(media);
        DatagramReceiveResult echoed = await reading.AsTask().WaitAsync(TestTimeout);
        Assert.Equal(media, buffer.AsSpan(0, echoed.BytesWritten).ToArray());
    }

    [Fact]
    public async Task RefreshLoop_ReportsFailureThenExpiryWhenTheServerStopsAnswering()
    {
        // The first refresh fails after half a second, long before the allocation ends: a busy machine must not turn the order round.
        await using var server = new FakeTurnServer { LifetimeSeconds = 3 };
        await using TurnRelayAllocation allocation = await AllocateAsync(
            server,
            new TurnRefreshPolicy
            {
                AllocationRefreshMargin = TimeSpan.FromMilliseconds(2700),
                BindingRefreshInterval = TimeSpan.FromHours(1),
                RetryInterval = TimeSpan.FromMilliseconds(100)
            },
            requestTimeout: TimeSpan.FromMilliseconds(200));
        server.Responding = false;

        Assert.Equal(TurnAllocationEventKind.RefreshFailed, await ReadEvent(allocation));
        TurnAllocationEventKind kind;
        do
        {
            kind = await ReadEvent(allocation);
        }
        while (kind == TurnAllocationEventKind.RefreshFailed);

        Assert.Equal(TurnAllocationEventKind.Expired, kind);
        Assert.True(allocation.IsExpired);
    }

    [Fact]
    public async Task Dispose_StopsTheRefreshLoopAndDeletesTheAllocation()
    {
        await using var server = new FakeTurnServer();
        TurnRelayAllocation allocation = await AllocateAsync(server, new TurnRefreshPolicy
        {
            BindingRefreshInterval = TimeSpan.FromMilliseconds(50)
        });
        Assert.True(await allocation.CreatePermissionAsync(PeerA));
        _ = await ReadEvent(allocation);

        await allocation.DisposeAsync().AsTask().WaitAsync(TestTimeout);

        Assert.Null(await allocation.ReadEventAsync());
        FakeTurnServer.Request last = server.AllRequests[^1];
        Assert.Equal(TurnRequestKind.Refresh, last.Kind);
        Assert.Equal(TimeSpan.Zero, last.Lifetime);
    }

    private static async Task<TurnRelayAllocation> AllocateAsync(
        FakeTurnServer server,
        TurnRefreshPolicy policy,
        TimeSpan? requestTimeout = null)
    {
        TurnRelayAllocation? allocation = await TurnRelayAllocation.AllocateAsync(
            new IceServerOptions
            {
                Uri = new Uri($"turn:127.0.0.1:{server.EndPoint.Port}"),
                Username = FakeTurnServer.Username,
                Credential = FakeTurnServer.Password
            },
            new IPEndPoint(IPAddress.Loopback, 0),
            requestTimeout ?? TimeSpan.FromSeconds(2),
            policy);
        Assert.NotNull(allocation);
        return allocation;
    }

    private static async Task<TurnAllocationEventKind> ReadEvent(TurnRelayAllocation allocation)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        TurnAllocationEvent? allocationEvent = await allocation.ReadEventAsync(timeout.Token);
        Assert.NotNull(allocationEvent);
        return allocationEvent.Value.Kind;
    }

    public enum ResponseSigning
    {
        /// <summary>Every success carries SOFTWARE and a valid MESSAGE-INTEGRITY, as coturn's do.</summary>
        Valid,

        /// <summary>Control successes carry a MESSAGE-INTEGRITY made with the wrong key.</summary>
        ForgedControl,

        /// <summary>Control successes carry no MESSAGE-INTEGRITY.</summary>
        UnsignedControl,

        /// <summary>No success, Allocate included, carries MESSAGE-INTEGRITY.</summary>
        UnsignedAll
    }

    private sealed class FakeTurnServer : IAsyncDisposable
    {
        public const string Username = "user";
        public const string Password = "pass";
        private const ushort NonceAttribute = 0x0015;

        private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentQueue<Request> requests = new();
        private readonly ConcurrentDictionary<TurnRequestKind, int> staleNonceRejections = new();
        private readonly Task loop;
        private volatile string realm = "example.org";
        private volatile string nonce = "nonce-1";
        private volatile string? pendingRealm;
        private int nonceCounter = 1;

        public FakeTurnServer()
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            loop = Task.Run(() => RunAsync(stop.Token));
        }

        public IPEndPoint EndPoint => (IPEndPoint)socket.LocalEndPoint!;

        public uint LifetimeSeconds { get; init; } = 600;

        /// <summary>Gets how success responses are signed; real servers add SOFTWARE and MESSAGE-INTEGRITY.</summary>
        public ResponseSigning Signing { get; init; }

        /// <summary>Gets the lifetime Refresh responses grant; the allocation lifetime when null.</summary>
        public uint? GrantedRefreshSeconds { get; init; }

        public volatile bool Responding = true;

        public Request[] AllRequests => [.. requests];

        public Request[] RequestsOf(TurnRequestKind kind) => [.. requests.Where(request => request.Kind == kind)];

        public void RejectNextWithStaleNonce(TurnRequestKind kind, int times = 1)
        {
            staleNonceRejections[kind] = times;
        }

        public void RotateRealm(string newRealm)
        {
            pendingRealm = newRealm;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            socket.Dispose();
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
            byte[] response = new byte[256];
            byte[] transactionId = new byte[StunMessage.TransactionIdLength];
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

                ReadOnlySpan<byte> packet = buffer.AsSpan(0, result.ReceivedBytes);
                EndPoint client = result.RemoteEndPoint;
                if (TurnChannelDataMessage.TryParse(packet, out TurnChannelDataView channelData) == TurnChannelDataStatus.Success)
                {
                    byte[] echo = new byte[TurnChannelDataMessage.GetEncodedLength(channelData.Payload.Length)];
                    _ = TurnChannelDataMessage.TryWrite(channelData.ChannelNumber, channelData.Payload, echo, out int echoLength);
                    await socket.SendToAsync(echo.AsMemory(0, echoLength), SocketFlags.None, client);
                    continue;
                }

                if (!Responding || packet.Length < 20)
                {
                    continue;
                }

                TurnRequestKind kind;
                IPEndPoint? peer = null;
                ushort? channel = null;
                TimeSpan? lifetime = null;
                ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
                switch (type)
                {
                    case 0x0003 when TurnAllocationMessage.TryParseUdpAllocateRequest(packet, transactionId) == TurnAllocationStatus.Success:
                        kind = TurnRequestKind.Allocate;
                        break;
                    case 0x0004 when TurnAllocationMessage.TryParseRefreshRequest(packet, transactionId, out TimeSpan parsedLifetime) == TurnAllocationStatus.Success:
                        kind = TurnRequestKind.Refresh;
                        lifetime = parsedLifetime;
                        break;
                    case 0x0008 when TurnAllocationMessage.TryParseCreatePermissionRequest(packet, transactionId, out IPEndPoint parsedPeer) == TurnAllocationStatus.Success:
                        kind = TurnRequestKind.CreatePermission;
                        peer = parsedPeer;
                        break;
                    case 0x0009 when TurnAllocationMessage.TryParseChannelBindRequest(packet, transactionId, out ushort parsedChannel, out IPEndPoint bindPeer) == TurnAllocationStatus.Success:
                        kind = TurnRequestKind.ChannelBind;
                        peer = bindPeer;
                        channel = parsedChannel;
                        break;
                    default:
                        continue;
                }

                string? requestNonce = ReadNonce(packet);
                requests.Enqueue(new Request(kind, requestNonce, peer, channel, lifetime));
                int written = WriteResponse(kind, packet, transactionId, requestNonce, response);
                if (written > 0)
                {
                    await socket.SendToAsync(response.AsMemory(0, written), SocketFlags.None, client);
                }
            }
        }

        private int WriteResponse(
            TurnRequestKind kind,
            ReadOnlySpan<byte> packet,
            byte[] transactionId,
            string? requestNonce,
            byte[] response)
        {
            int written;
            if (requestNonce is null)
            {
                // First, unauthenticated Allocate.
                _ = TurnAllocationMessage.TryWriteChallengeResponse(response, transactionId, kind, 401, realm, nonce, out written);
                return written;
            }

            if (pendingRealm is { } newRealm)
            {
                pendingRealm = null;
                realm = newRealm;
                _ = TurnAllocationMessage.TryWriteChallengeResponse(response, transactionId, kind, 401, realm, nonce, out written);
                return written;
            }

            if (staleNonceRejections.TryGetValue(kind, out int remaining) && remaining > 0)
            {
                staleNonceRejections[kind] = remaining - 1;
                nonce = "nonce-" + Interlocked.Increment(ref nonceCounter);
                _ = TurnAllocationMessage.TryWriteChallengeResponse(response, transactionId, kind, 438, realm, nonce, out written);
                return written;
            }

            byte[] key = StunMessage.CreateLongTermCredentialKey(Username, realm, Password);
            if (requestNonce != nonce || !TurnAllocationMessage.TryVerifyMessageIntegrity(packet, key))
            {
                _ = TurnAllocationMessage.TryWriteChallengeResponse(response, transactionId, kind, 438, realm, nonce, out written);
                return written;
            }

            TurnAllocationStatus status = kind switch
            {
                TurnRequestKind.Allocate => TurnAllocationMessage.TryWriteAllocateSuccessResponse(
                    response,
                    transactionId,
                    new IPEndPoint(IPAddress.Parse("203.0.113.90"), 62000),
                    TimeSpan.FromSeconds(LifetimeSeconds),
                    out written),
                TurnRequestKind.Refresh => TurnAllocationMessage.TryWriteRefreshSuccessResponse(
                    response,
                    transactionId,
                    TimeSpan.FromSeconds(GrantedRefreshSeconds ?? LifetimeSeconds),
                    out written),
                TurnRequestKind.CreatePermission => TurnAllocationMessage.TryWriteCreatePermissionSuccessResponse(response, transactionId, out written),
                _ => TurnAllocationMessage.TryWriteChannelBindSuccessResponse(response, transactionId, out written)
            };
            if (status != TurnAllocationStatus.Success)
            {
                return 0;
            }

            bool control = kind != TurnRequestKind.Allocate;
            bool sign = Signing switch
            {
                ResponseSigning.UnsignedAll => false,
                ResponseSigning.UnsignedControl => !control,
                _ => true
            };
            if (sign)
            {
                byte[] signingKey = Signing == ResponseSigning.ForgedControl && control
                    ? StunMessage.CreateLongTermCredentialKey(Username, realm, Password + "-forged")
                    : key;
                written = AppendSoftwareAndIntegrity(response, written, signingKey);
            }

            return written;
        }

        /// <summary>Appends SOFTWARE and MESSAGE-INTEGRITY the way RFC 8489 section 14.5 defines them.</summary>
        private static int AppendSoftwareAndIntegrity(byte[] message, int length, byte[] key)
        {
            byte[] software = Encoding.ASCII.GetBytes("fake-coturn");
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(length), 0x8022);
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(length + 2), (ushort)software.Length);
            software.CopyTo(message, length + 4);
            length += 4 + ((software.Length + 3) & ~3);

            int integrityOffset = length;
            length += 24;
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)(length - 20));
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(integrityOffset), 0x0008);
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(integrityOffset + 2), 20);
            System.Security.Cryptography.HMACSHA1.HashData(key, message.AsSpan(0, integrityOffset)).CopyTo(message, integrityOffset + 4);
            return length;
        }

        private static string? ReadNonce(ReadOnlySpan<byte> packet)
        {
            ReadOnlySpan<byte> attributes = packet[20..];
            while (attributes.Length >= 4)
            {
                ushort type = BinaryPrimitives.ReadUInt16BigEndian(attributes);
                int length = BinaryPrimitives.ReadUInt16BigEndian(attributes[2..]);
                int padded = (length + 3) & ~3;
                if (4 + padded > attributes.Length)
                {
                    return null;
                }

                if (type == NonceAttribute)
                {
                    return Encoding.UTF8.GetString(attributes.Slice(4, length));
                }

                attributes = attributes[(4 + padded)..];
            }

            return null;
        }

        public readonly record struct Request(
            TurnRequestKind Kind,
            string? Nonce,
            IPEndPoint? Peer,
            ushort? Channel,
            TimeSpan? Lifetime);
    }
}
