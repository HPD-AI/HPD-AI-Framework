#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Media.Stun;

namespace HPD.Media.Sip.Tests.Transport;

public sealed class SipUdpTransportTests
{
    [Fact]
    public async Task ExchangesDatagramsOverLoopback()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var sink = new RecordingSink();
        manager.Start(sink);
        SipListener listener = Assert.Single(manager.Listeners);
        Assert.NotEqual(0, listener.BoundEndPoint.Port);

        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);
        string request = TransportTest.Request();
        await peer.SendToAsync(TransportTest.Bytes(request), listener.BoundEndPoint);

        RecordingSink.Received received = await sink.NextMessageAsync();
        Assert.Equal(request, received.Text);
        Assert.Equal(SipTransportProtocol.Udp, received.Source.Protocol);
        Assert.Equal(peer.LocalEndPoint, received.Source.RemoteEndPoint);
        Assert.Equal(listener.BoundEndPoint, received.Source.LocalEndPoint);
        Assert.Same(listener, received.Source.Listener);
        Assert.Null(received.Source.Connection);
        Assert.False(received.Source.IsReliable);

        await manager.SendToSourceAsync(received.Source, TransportTest.Bytes("SIP/2.0 200 OK\r\n\r\n"), default);
        byte[] reply = new byte[1024];
        using var cts = new CancellationTokenSource(5000);
        SocketReceiveFromResult result = await peer.ReceiveFromAsync(reply, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Equal("SIP/2.0 200 OK\r\n\r\n", Encoding.UTF8.GetString(reply, 0, result.ReceivedBytes));
        Assert.Equal(listener.BoundEndPoint, result.RemoteEndPoint);
    }

    [Theory]
    [InlineData("\r\n\r\n")]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\0\0\0\0")]
    [InlineData("\r\n\0")]
    [InlineData("jaK\0")]
    [InlineData("png")]
    public async Task DropsKeepAliveDatagrams(string keepAlive)
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var sink = new RecordingSink();
        manager.Start(sink);
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);
        await peer.SendToAsync(TransportTest.Bytes(keepAlive), manager.Listeners[0].BoundEndPoint);
        string request = TransportTest.Request();
        await peer.SendToAsync(TransportTest.Bytes(request), manager.Listeners[0].BoundEndPoint);

        RecordingSink.Received received = await sink.NextMessageAsync();
        Assert.Equal(request, received.Text);
        Assert.Equal(1, manager.Counters.KeepAlivesReceivedCount);
        Assert.Single(sink.Messages);
    }

    [Fact]
    public void ClassifiesKeepAlives()
    {
        Assert.True(SipUdpTransport.IsKeepAlive("\r\n\r\n"u8));
        Assert.True(SipUdpTransport.IsKeepAlive("jaK\0"u8));
        Assert.False(SipUdpTransport.IsKeepAlive("\r\n\r\n\r"u8));
        Assert.False(SipUdpTransport.IsKeepAlive("jaK"u8));
        Assert.False(SipUdpTransport.IsKeepAlive("abcd"u8));
        Assert.False(SipUdpTransport.IsKeepAlive(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public async Task AnswersStunBindingRequestsWithTheSourceAddress()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var sink = new RecordingSink();
        manager.Start(sink);
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);

        byte[] transactionId = new byte[12];
        StunBindingMessage.CreateTransactionId(transactionId);
        byte[] request = new byte[64];
        Assert.True(StunBindingMessage.TryWriteBindingRequest(request, transactionId, out int length));
        await peer.SendToAsync(request.AsMemory(0, length), manager.Listeners[0].BoundEndPoint);

        byte[] response = await ReceiveAsync(peer);
        Assert.True(StunBindingMessage.TryParseBindingSuccessResponse(response, transactionId, out IPEndPoint mapped));
        Assert.Equal(peer.LocalEndPoint, mapped);
        Assert.True(StunMessage.TryReadHeader(response, out StunMessageHeader header));
        Assert.Equal(StunMessageClass.SuccessResponse, header.Class);
        Assert.Equal(1, manager.Counters.StunRequestsAnsweredCount);
        Assert.Empty(sink.Messages);
    }

    [Fact]
    public async Task EchoesFingerprintWhenTheRequestCarriesOne()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        manager.Start(new RecordingSink());
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);

        var id = StunTransactionId.CreateRandom();
        byte[] request = new byte[64];
        var writer = new StunMessageWriter(request);
        Assert.True(writer.TryWriteHeader(StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.Request), id));
        Assert.True(writer.TryWriteFingerprint());
        await peer.SendToAsync(request.AsMemory(0, writer.Length), manager.Listeners[0].BoundEndPoint);

        byte[] response = await ReceiveAsync(peer);
        int offset = response.Length - StunMessage.FingerprintAttributeLength;
        Assert.Equal(StunAttributeType.Fingerprint, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(offset)));
        Assert.Equal(StunMessage.ComputeFingerprint(response.AsSpan(0, offset)), BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(offset + 4)));
        byte[] idBytes = new byte[12];
        id.Write(idBytes);
        Assert.True(StunBindingMessage.TryParseBindingSuccessResponse(response, idBytes, out IPEndPoint mapped));
        Assert.Equal(peer.LocalEndPoint, mapped);
    }

    [Fact]
    public async Task AnswersUnknownComprehensionRequiredAttributesWith420()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        manager.Start(new RecordingSink());
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);

        var id = StunTransactionId.CreateRandom();
        byte[] request = new byte[64];
        var writer = new StunMessageWriter(request);
        Assert.True(writer.TryWriteHeader(StunMessage.GetMessageType(StunMessage.BindingMethod, StunMessageClass.Request), id));
        Assert.True(writer.TryWriteUInt32Attribute(0x7F01, 1));
        await peer.SendToAsync(request.AsMemory(0, writer.Length), manager.Listeners[0].BoundEndPoint);

        byte[] response = await ReceiveAsync(peer);
        Assert.True(StunMessage.TryReadHeader(response, out StunMessageHeader header));
        Assert.Equal(StunMessageClass.ErrorResponse, header.Class);
        ReadOnlySpan<byte> attributes = response.AsSpan(StunMessage.HeaderLength);
        int errorCode = 0;
        ushort unknown = 0;
        while (attributes.Length > 0 && StunMessage.TryReadAttribute(ref attributes, out ushort type, out ReadOnlySpan<byte> value))
        {
            if (type == StunAttributeType.ErrorCode)
            {
                Assert.True(StunMessage.TryReadErrorCode(value, out errorCode, out _));
            }
            else if (type == StunAttributeType.UnknownAttributes)
            {
                unknown = BinaryPrimitives.ReadUInt16BigEndian(value);
            }
        }

        Assert.Equal(420, errorCode);
        Assert.Equal(0x7F01, unknown);
    }

    [Fact]
    public async Task DoesNotAnswerStunWhenDisabled()
    {
        SipTransportOptions options = TransportTest.Options(TransportTest.Udp()) with { RespondToStunBindingRequests = false };
        await using SipTransportManager manager = SipTransportManager.Create(options);
        manager.Start(new RecordingSink());
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);
        byte[] id = new byte[12];
        StunBindingMessage.CreateTransactionId(id);
        byte[] request = new byte[64];
        Assert.True(StunBindingMessage.TryWriteBindingRequest(request, id, out int length));
        await peer.SendToAsync(request.AsMemory(0, length), manager.Listeners[0].BoundEndPoint);
        await TransportTest.WaitUntilAsync(() => manager.Counters.StunDroppedCount == 1, what: "STUN dropped");
        Assert.Equal(0, manager.Counters.StunRequestsAnsweredCount);
    }

    [Fact]
    public async Task DropsMalformedStunAndNeverHandsItToTheSink()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var sink = new RecordingSink();
        manager.Start(sink);
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);
        await peer.SendToAsync(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x21, 0x12 }, manager.Listeners[0].BoundEndPoint);
        await peer.SendToAsync(new byte[] { 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, manager.Listeners[0].BoundEndPoint);
        await TransportTest.WaitUntilAsync(() => manager.Counters.StunDroppedCount == 2, what: "STUN dropped");
        Assert.Empty(sink.Messages);
    }

    [Fact]
    public async Task NeverSendsToUnspecifiedMulticastBroadcastOrPortZero()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp(IPAddress.Any)));
        manager.Start(new RecordingSink());
        foreach (IPEndPoint target in new[]
        {
            new IPEndPoint(IPAddress.Any, 5060),
            new IPEndPoint(IPAddress.Broadcast, 5060),
            new IPEndPoint(IPAddress.Parse("224.0.0.1"), 5060),
            new IPEndPoint(IPAddress.Loopback, 0)
        })
        {
            SipTransportException exception = await Assert.ThrowsAsync<SipTransportException>(
                async () => await manager.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, target), TransportTest.Bytes("x"), default));
            Assert.Equal(Diagnostics.SipTransportError.SendFailed, exception.Error);
        }
    }

    [Fact]
    public async Task RequestsOverUdpAdvertiseTheListener()
    {
        await using SipTransportManager peerManager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var peerSink = new RecordingSink();
        peerManager.Start(peerSink);
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp(IPAddress.Any)));
        manager.Start(new RecordingSink());

        var target = new SipSendTarget(SipTransportProtocol.Udp, peerManager.Listeners[0].BoundEndPoint);
        SipSendRoute route = await manager.SendRequestAsync(target, TransportTest.Tail(), TransportTest.ViaEncoder, default);
        Assert.Equal(SipTransportProtocol.Udp, route.Protocol);
        Assert.Equal("UDP", route.ViaTransport);
        Assert.Equal("127.0.0.1", route.SentByHost);   // the wildcard listener advertises the routed address, never 0.0.0.0
        Assert.Equal(manager.Listeners[0].BoundEndPoint.Port, route.SentByPort);
        Assert.False(route.AdvertiseAlias);
        Assert.False(route.IsReliable);

        RecordingSink.Received received = await peerSink.NextMessageAsync();
        Assert.Contains($"Via: SIP/2.0/UDP 127.0.0.1:{route.SentByPort};", received.Text);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, manager.Listeners[0].BoundEndPoint.Port), received.Source.RemoteEndPoint);
    }

    [Fact]
    public async Task SwitchesLargeRequestsToTcpOnTheSamePort()
    {
        (SipTransportManager peer, int port) = CreateUdpAndTcpPeer();
        await using SipTransportManager peerManager = peer;
        var peerSink = new RecordingSink();
        peerManager.Start(peerSink);
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp(), TransportTest.Tcp()));
        manager.Start(new RecordingSink());

        var transports = new List<string>();
        SipMessageEncoder<string> encoder = (in SipSendRoute route, string tail, System.Buffers.IBufferWriter<byte> destination) =>
        {
            transports.Add(route.ViaTransport);
            TransportTest.ViaEncoder(route, tail, destination);
        };

        var target = new SipSendTarget(SipTransportProtocol.Udp, new IPEndPoint(IPAddress.Loopback, port));
        SipSendRoute sent = await manager.SendRequestAsync(target, TransportTest.Tail(bodyBytes: 1400), encoder, default);
        Assert.Equal(SipTransportProtocol.Tcp, sent.Protocol);
        Assert.True(sent.IsReliable);
        Assert.True(sent.AdvertiseAlias);
        Assert.NotNull(sent.Connection);
        Assert.Equal(["UDP", "TCP"], transports);

        RecordingSink.Received received = await peerSink.NextMessageAsync();
        Assert.Equal(SipTransportProtocol.Tcp, received.Source.Protocol);
        Assert.Contains("Via: SIP/2.0/TCP ", received.Text);
        Assert.Contains(";alias", received.Text);
        Assert.Equal(1, manager.Counters.TcpSwitchesCount);
        Assert.Equal(0, manager.Counters.TcpSwitchFallbacksCount);

        // Small requests stay on UDP.
        SipSendRoute small = await manager.SendRequestAsync(target, TransportTest.Tail(), TransportTest.ViaEncoder, default);
        Assert.Equal(SipTransportProtocol.Udp, small.Protocol);
    }

    [Fact]
    public async Task FallsBackToUdpWhenTcpCannotConnect()
    {
        await using SipTransportManager peerManager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var peerSink = new RecordingSink();
        peerManager.Start(peerSink);
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        manager.Start(new RecordingSink());

        var transports = new List<string>();
        SipMessageEncoder<string> encoder = (in SipSendRoute route, string tail, System.Buffers.IBufferWriter<byte> destination) =>
        {
            transports.Add(route.ViaTransport);
            TransportTest.ViaEncoder(route, tail, destination);
        };

        var target = new SipSendTarget(SipTransportProtocol.Udp, peerManager.Listeners[0].BoundEndPoint);
        SipSendRoute sent = await manager.SendRequestAsync(target, TransportTest.Tail(bodyBytes: 1400), encoder, default);
        Assert.Equal(SipTransportProtocol.Udp, sent.Protocol);
        Assert.Equal(["UDP"], transports);   // the TCP encoding happens only once a connection exists
        RecordingSink.Received received = await peerSink.NextMessageAsync();
        Assert.Contains("Via: SIP/2.0/UDP ", received.Text);
        Assert.Equal(1, manager.Counters.TcpSwitchFallbacksCount);
    }

    [Fact]
    public async Task KeepsUdpWhenTheTargetNamesItsTransportOrSwitchingIsOff()
    {
        await using SipTransportManager peerManager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var peerSink = new RecordingSink();
        peerManager.Start(peerSink);
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        manager.Start(new RecordingSink());
        var target = new SipSendTarget(SipTransportProtocol.Udp, peerManager.Listeners[0].BoundEndPoint) { TransportExplicit = true };
        SipSendRoute sent = await manager.SendRequestAsync(target, TransportTest.Tail(bodyBytes: 1400), TransportTest.ViaEncoder, default);
        Assert.Equal(SipTransportProtocol.Udp, sent.Protocol);
        Assert.Equal(0, manager.Counters.TcpSwitchesCount);

        await using SipTransportManager noSwitch = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { SwitchLargeRequestsToTcp = false });
        noSwitch.Start(new RecordingSink());
        SipSendRoute sent2 = await noSwitch.SendRequestAsync(target with { TransportExplicit = false }, TransportTest.Tail(bodyBytes: 1400), TransportTest.ViaEncoder, default);
        Assert.Equal(SipTransportProtocol.Udp, sent2.Protocol);
        Assert.Equal(0, noSwitch.Counters.TcpSwitchesCount);
        await peerSink.NextMessageAsync();
        await peerSink.NextMessageAsync();
    }

    [Fact]
    public async Task ExchangesDatagramsOverIPv6WhenAvailable()
    {
        if (!TransportTest.IPv6LoopbackAvailable())
        {
            return;
        }

        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp(IPAddress.Loopback), TransportTest.Udp(IPAddress.IPv6Loopback)));
        var sink = new RecordingSink();
        manager.Start(sink);
        SipListener v6 = manager.Listeners.Single(l => l.AddressFamily == AddressFamily.InterNetworkV6);
        Assert.Same(v6, manager.SelectListener(SipTransportProtocol.Udp, AddressFamily.InterNetworkV6, IPAddress.IPv6Loopback));

        using var peer = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        await peer.SendToAsync(TransportTest.Bytes(TransportTest.Request()), v6.BoundEndPoint);
        RecordingSink.Received received = await sink.NextMessageAsync();
        Assert.Equal(AddressFamily.InterNetworkV6, received.Source.RemoteEndPoint.AddressFamily);
        Assert.Same(v6, received.Source.Listener);

        SipSendRoute route = await manager.SendRequestAsync(
            new SipSendTarget(SipTransportProtocol.Udp, (IPEndPoint)peer.LocalEndPoint!),
            TransportTest.Tail(),
            TransportTest.ViaEncoder,
            default);
        Assert.Equal("::1", route.SentByHost);
        Assert.Same(v6, route.Listener);
        byte[] reply = await ReceiveAsync(peer);
        Assert.Contains("Via: SIP/2.0/UDP [::1]:", Encoding.UTF8.GetString(reply));
    }

    [Fact]
    public async Task ASinkFailureDoesNotStopTheListener()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var sink = new RecordingSink();
        int calls = 0;
        sink.OnMessageAction = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("boom");
            }
        };
        manager.Start(sink);
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);
        await peer.SendToAsync(TransportTest.Bytes(TransportTest.Request(callId: "one")), manager.Listeners[0].BoundEndPoint);
        await peer.SendToAsync(TransportTest.Bytes(TransportTest.Request(callId: "two")), manager.Listeners[0].BoundEndPoint);
        RecordingSink.Received received = await sink.NextMessageAsync();
        Assert.Contains("Call-ID: two", received.Text);
    }

    [ReleaseFact]
    public async Task ProcessingADatagramAllocatesNothing()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { RespondToStunBindingRequests = true });
        var sink = new CountingSink();
        manager.Start(sink);
        SipUdpTransport udp = manager.Listeners[0].Udp!;
        byte[] datagram = TransportTest.Bytes(TransportTest.Request(body: "v=0\r\n"));
        SocketAddress source = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 5062).Serialize();
        byte[] keepAlive = TransportTest.Bytes("\r\n\r\n");

        // The receive loop owns the endpoint cache; it is idle here because nothing is sent to the socket.
        udp.ProcessDatagram(datagram, source);
        long allocated = AllocationGate.Measure(() =>
        {
            for (int i = 0; i < 10_000; i++)
            {
                udp.ProcessDatagram(datagram, source);
                udp.ProcessDatagram(keepAlive, source);
            }
        });

        // One warm-up datagram plus 10,000 per measured pass (a pass that allocated is repeated; see AllocationGate).
        Assert.Equal(1, sink.Count % 10_000);
        Assert.True(sink.Count >= 10_001);
        Assert.Equal(0, allocated);
    }

    private static (SipTransportManager Manager, int Port) CreateUdpAndTcpPeer()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            SipTransportManager udpOnly = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
            int port = udpOnly.Listeners[0].BoundEndPoint.Port;
            udpOnly.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try
            {
                return (SipTransportManager.Create(TransportTest.Options(TransportTest.Udp(port: port), TransportTest.Tcp(port: port))), port);
            }
            catch (SocketException)
            {
            }
        }

        throw new InvalidOperationException("No port free for both UDP and TCP.");
    }

    internal static async Task<byte[]> ReceiveAsync(Socket socket)
    {
        byte[] buffer = new byte[65_535];
        using var cts = new CancellationTokenSource(5000);
        SocketReceiveFromResult result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0), cts.Token);
        return buffer[..result.ReceivedBytes];
    }

    internal sealed class CountingSink : ISipTransportSink
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source) => Interlocked.Increment(ref count);

        public void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
        {
        }

        public void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
        {
        }
    }
}

/// <summary>
/// Process-wide allocation gates; they run alone so other test classes do not allocate during the measurement.
/// </summary>
[Collection(AllocationGateCollection.Name)]
public sealed class SipUdpReceiveLoopAllocationTests
{
    [ReleaseFact]
    public async Task TheReceiveLoopAllocatesNothingPerDatagram()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var sink = new SipUdpTransportTests.CountingSink();
        manager.Start(sink);
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(TransportTest.LoopbackAny);
        byte[] datagram = TransportTest.Bytes(TransportTest.Request(body: "v=0\r\n"));
        SocketAddress destination = manager.Listeners[0].BoundEndPoint.Serialize();

        // Paced and synchronous so the measuring thread itself allocates nothing.
        void SendBatch(int count)
        {
            int start = sink.Count;
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            for (int i = 0; i < count; i++)
            {
                peer.SendTo(datagram, SocketFlags.None, destination);
                while (sink.Count < start + i + 1 - 16)
                {
                    Assert.True(DateTime.UtcNow < deadline, "datagrams stopped arriving");
                    Thread.Yield();
                }
            }

            while (sink.Count < start + count)
            {
                Assert.True(DateTime.UtcNow < deadline, "datagrams stopped arriving");
                Thread.Yield();
            }
        }

        SendBatch(2_000);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        const int Measured = 20_000;
        SendBatch(Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        // Process-wide: the test thread's waits and the runner allocate a little; the receive path itself allocates nothing.
        Assert.True(allocated / Measured < 64, $"{allocated} bytes for {Measured} datagrams");
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationGateCollection
{
    public const string Name = "SIP transport process-wide allocation gates";
}
