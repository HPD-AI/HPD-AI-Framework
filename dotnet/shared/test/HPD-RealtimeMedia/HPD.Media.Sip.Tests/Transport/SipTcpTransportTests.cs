#nullable enable

using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip.Tests.Transport;

public sealed class SipTcpTransportTests
{
    [Fact]
    public async Task ExchangesMessagesBothWaysOnOneConnection()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var clientSink = new RecordingSink();
        client.Start(clientSink);

        var target = new SipSendTarget(SipTransportProtocol.Tcp, server.Listeners[0].BoundEndPoint);
        SipSendRoute route = await client.SendRequestAsync(target, TransportTest.Tail(bodyBytes: 10), TransportTest.ViaEncoder, default);
        Assert.Equal(SipTransportProtocol.Tcp, route.Protocol);
        Assert.True(route.IsReliable);
        Assert.True(route.AdvertiseAlias);
        Assert.Equal("127.0.0.1", route.SentByHost);
        Assert.Equal(client.Listeners[0].AdvertisedPort, route.SentByPort);
        Assert.NotNull(route.Connection);
        Assert.False(route.Connection!.IsInbound);

        RecordingSink.Received request = await serverSink.NextMessageAsync();
        Assert.StartsWith("OPTIONS sip:peer@example.test SIP/2.0\r\nVia: SIP/2.0/TCP 127.0.0.1:", request.Text);
        Assert.EndsWith(new string('b', 10), request.Text);
        Assert.Equal(SipTransportProtocol.Tcp, request.Source.Protocol);
        Assert.NotNull(request.Source.Connection);
        Assert.True(request.Source.Connection!.IsInbound);
        Assert.Equal(route.Connection.LocalEndPoint, request.Source.RemoteEndPoint);

        string response = "SIP/2.0 200 OK\r\nCall-ID: tail\r\nContent-Length: 0\r\n\r\n";
        await server.SendToSourceAsync(request.Source, TransportTest.Bytes(response), default);
        RecordingSink.Received reply = await clientSink.NextMessageAsync();
        Assert.Equal(response, reply.Text);
        Assert.Same(route.Connection, reply.Source.Connection);

        // A second request reuses the connection.
        SipSendRoute again = await client.SendRequestAsync(target, TransportTest.Tail(callId: "2"), TransportTest.ViaEncoder, default);
        Assert.Same(route.Connection, again.Connection);
        Assert.Equal(1, client.Counters.ConnectionsOpenedCount);
        Assert.Equal(1, server.Counters.ConnectionsAcceptedCount);
        await serverSink.NextMessageAsync();
    }

    [Fact]
    public async Task ConcurrentSendsShareOneConnectAttempt()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        client.Start(new RecordingSink());

        var target = new SipSendTarget(SipTransportProtocol.Tcp, server.Listeners[0].BoundEndPoint);
        SipSendRoute[] routes = await Task.WhenAll(Enumerable.Range(0, 32).Select(i =>
            client.SendRequestAsync(target, TransportTest.Tail(callId: $"c{i}"), TransportTest.ViaEncoder, default).AsTask()));
        Assert.Single(routes.Select(r => r.Connection).Distinct());
        Assert.Equal(1, client.Counters.ConnectionsOpenedCount);
        for (int i = 0; i < 32; i++)
        {
            await serverSink.NextMessageAsync();
        }

        // Without a TCP listener the connection advertises the UDP listener's port.
        Assert.Equal(client.Listeners[0].AdvertisedPort, routes[0].SentByPort);
    }

    [Fact]
    public async Task AnAliasedInboundConnectionCarriesOurRequestsBack()
    {
        await using SipTransportManager a = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var aSink = new RecordingSink();
        a.Start(aSink);
        await using SipTransportManager b = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var bSink = new RecordingSink();
        b.Start(bSink);

        SipSendRoute route = await b.SendRequestAsync(new SipSendTarget(SipTransportProtocol.Tcp, a.Listeners[0].BoundEndPoint), TransportTest.Tail(), TransportTest.ViaEncoder, default);
        RecordingSink.Received first = await aSink.NextMessageAsync();
        SipStreamConnection inbound = first.Source.Connection!;

        // RFC 5923: the top Via said ;alias, so A indexes the connection under B's sent-by.
        Assert.True(a.TryAddAlias(inbound, route.SentByHost, route.SentByPort));
        Assert.False(a.TryAddAlias(inbound, route.SentByHost, route.SentByPort));   // once per connection
        SipSendRoute back = await a.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, b.Listeners[0].BoundEndPoint), TransportTest.Bytes(TransportTest.Request(callId: "back")), default);
        Assert.Same(inbound, back.Connection);
        Assert.False(back.AdvertiseAlias);
        Assert.Equal(0, a.Counters.ConnectionsOpenedCount);
        RecordingSink.Received atB = await bSink.NextMessageAsync();
        Assert.Contains("Call-ID: back", atB.Text);
        Assert.Same(route.Connection, atB.Source.Connection);
        Assert.Equal(1, b.Counters.ConnectionsOpenedCount);
        Assert.Equal(0, b.Counters.ConnectionsAcceptedCount);
    }

    [Fact]
    public async Task AnAliasByHostNameMatchesTargetsWithThatHost()
    {
        await using SipTransportManager a = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var aSink = new RecordingSink();
        a.Start(aSink);
        await using SipTransportManager b = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        b.Start(new RecordingSink());
        await b.SendRequestAsync(new SipSendTarget(SipTransportProtocol.Tcp, a.Listeners[0].BoundEndPoint), TransportTest.Tail(), TransportTest.ViaEncoder, default);
        SipStreamConnection inbound = (await aSink.NextMessageAsync()).Source.Connection!;
        Assert.True(a.TryAddAlias(inbound, "B.Example.Test.", 5099));

        var target = new SipSendTarget(SipTransportProtocol.Tcp, new IPEndPoint(IPAddress.Loopback, 5099)) { Host = "b.example.test" };
        SipSendRoute back = await a.SendAsync(target, TransportTest.Bytes(TransportTest.Request()), default);
        Assert.Same(inbound, back.Connection);
    }

    [Fact]
    public async Task OutboundConnectionsAreNotAliased()
    {
        await using SipTransportManager a = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        a.Start(new RecordingSink());
        await using SipTransportManager b = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        b.Start(new RecordingSink());
        SipSendRoute route = await b.SendRequestAsync(new SipSendTarget(SipTransportProtocol.Tcp, a.Listeners[0].BoundEndPoint), TransportTest.Tail(), TransportTest.ViaEncoder, default);
        Assert.False(b.TryAddAlias(route.Connection!, "127.0.0.1", 5060));
    }

    [Fact]
    public async Task AnswersCrlfPingsWithAPong()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        server.Start(new RecordingSink());
        using var client = new TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(TransportTest.Bytes("\r\n\r\n"));
        byte[] pong = await TransportTest.ReadAtLeastAsync(stream, 2);
        Assert.Equal("\r\n", Encoding.ASCII.GetString(pong));
        await TransportTest.WaitUntilAsync(() => server.Counters.PingsReceivedCount == 1, what: "ping counted");
    }

    [Fact]
    public async Task AMessageWithoutContentLengthGets400AndTheConnectionCloses()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var sink = new RecordingSink();
        string? answered = null;
        sink.OnFramingAction = (error, head, source) =>
        {
            answered = head;
            server.SendToSourceAsync(source, TransportTest.Bytes("SIP/2.0 400 Missing Content-Length\r\nContent-Length: 0\r\n\r\n"), default).AsTask().GetAwaiter().GetResult();
        };
        server.Start(sink);

        using var client = new TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        NetworkStream stream = client.GetStream();
        string head = "OPTIONS sip:a@b SIP/2.0\r\nVia: SIP/2.0/TCP 192.0.2.1;branch=z9hG4bK1\r\nCall-ID: x\r\n\r\n";
        await stream.WriteAsync(TransportTest.Bytes(head));

        string received = await TransportTest.ReadToCloseAsync(stream);
        Assert.StartsWith("SIP/2.0 400 Missing Content-Length", received);
        RecordingSink.FramingFailure failure = await sink.NextFramingErrorAsync();
        Assert.Equal(SipFramingError.MissingContentLength, failure.Error);
        Assert.Equal(head, answered);
        RecordingSink.Closed closed = await sink.NextClosedAsync();
        Assert.Equal(SipConnectionCloseReason.FramingError, closed.Reason);
    }

    [Fact]
    public async Task ABodyOverTheLimitIsReportedAndTheConnectionContinues()
    {
        SipTransportOptions options = TransportTest.Options(TransportTest.Tcp()) with { MaxMessageBytes = 4096, MaxConnectionReceiveBytes = 8192 };
        await using SipTransportManager server = SipTransportManager.Create(options);
        var sink = new RecordingSink();
        server.Start(sink);
        using var client = new TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        NetworkStream stream = client.GetStream();
        string big = TransportTest.Request(body: new string('x', 10_000), callId: "big");
        string next = TransportTest.Request(callId: "next");
        await stream.WriteAsync(TransportTest.Bytes(big + next));

        RecordingSink.FramingFailure failure = await sink.NextFramingErrorAsync();
        Assert.Equal(SipFramingError.BodyTooLarge, failure.Error);
        Assert.Contains("Call-ID: big", failure.Head);
        RecordingSink.Received received = await sink.NextMessageAsync();
        Assert.Equal(next, received.Text);
        Assert.Empty(sink.ClosedConnections);
    }

    [Fact]
    public async Task DeliversAFloodOfPipelinedMessagesInOrder()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var sink = new RecordingSink();
        server.Start(sink);
        using var client = new TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        NetworkStream stream = client.GetStream();
        var all = new StringBuilder();
        for (int i = 0; i < 2000; i++)
        {
            all.Append(TransportTest.Request(body: i % 3 == 0 ? "body" : string.Empty, callId: $"f{i}"));
            if (i % 100 == 0)
            {
                all.Append("\r\n\r\n");
            }
        }

        byte[] bytes = TransportTest.Bytes(all.ToString());
        for (int offset = 0; offset < bytes.Length; offset += 977)
        {
            await stream.WriteAsync(bytes.AsMemory(offset, Math.Min(977, bytes.Length - offset)));
        }

        for (int i = 0; i < 2000; i++)
        {
            RecordingSink.Received received = await sink.NextMessageAsync();
            Assert.Contains($"Call-ID: f{i}\r\n", received.Text);
        }

        Assert.Equal(20, server.Counters.PingsReceivedCount);
    }

    [Fact]
    public async Task RefusesConnectionsOverThePerAddressLimit()
    {
        SipTransportOptions options = TransportTest.Options(TransportTest.Tcp()) with { MaxConnectionsPerRemoteAddress = 2 };
        await using SipTransportManager server = SipTransportManager.Create(options);
        var sink = new RecordingSink();
        server.Start(sink);
        var clients = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 2; i++)
            {
                var client = new TcpClient();
                clients.Add(client);
                await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
                await client.GetStream().WriteAsync(TransportTest.Bytes(TransportTest.Request(callId: $"ok{i}")));
                await sink.NextMessageAsync();
            }

            var refused = new TcpClient();
            clients.Add(refused);
            await refused.ConnectAsync(server.Listeners[0].BoundEndPoint);
            string text = await TransportTest.ReadToCloseAsync(refused.GetStream());
            Assert.Equal(string.Empty, text);
            await TransportTest.WaitUntilAsync(() => server.Counters.ConnectionsRefusedCount == 1, what: "refused counted");
            Assert.Equal(2, server.Connections.Count);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task FailsConnectsOverTheTotalLimit()
    {
        await using SipTransportManager peer1 = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        peer1.Start(new RecordingSink());
        await using SipTransportManager peer2 = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        peer2.Start(new RecordingSink());
        SipTransportOptions options = TransportTest.Options(TransportTest.Udp()) with { MaxConnections = 1, MaxConnectionsPerRemoteAddress = 1 };
        await using SipTransportManager client = SipTransportManager.Create(options);
        client.Start(new RecordingSink());

        await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, peer1.Listeners[0].BoundEndPoint), TransportTest.Bytes(TransportTest.Request()), default);
        SipTransportException exception = await Assert.ThrowsAsync<SipTransportException>(
            async () => await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, peer2.Listeners[0].BoundEndPoint), TransportTest.Bytes(TransportTest.Request()), default));
        Assert.Equal(SipTransportError.ConnectionLimit, exception.Error);
        Assert.Equal(1, client.Counters.ConnectionsRefusedCount);
    }

    [Fact]
    public async Task AConnectRefusedFailsWithConnectFailed()
    {
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        var sink = new RecordingSink();
        client.Start(sink);
        int closedPort;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.Bind(TransportTest.LoopbackAny);
            closedPort = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        SipTransportException exception = await Assert.ThrowsAsync<SipTransportException>(
            async () => await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, new IPEndPoint(IPAddress.Loopback, closedPort)), TransportTest.Bytes("x"), default));
        Assert.Equal(SipTransportError.ConnectFailed, exception.Error);
        Assert.Equal(1, client.Counters.ConnectFailuresCount);
        Assert.Equal(0, client.Connections.Count);
    }

    [Fact]
    public async Task APeerThatDoesNotReadIsDisconnectedAtTheWriteQueueLimit()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(TransportTest.LoopbackAny);
        listener.Listen();
        SipTransportOptions options = TransportTest.Options(TransportTest.Udp()) with { MaxMessageBytes = 4096, MaxConnectionWriteQueueBytes = 64 * 1024 };
        await using SipTransportManager client = SipTransportManager.Create(options);
        var sink = new RecordingSink();
        client.Start(sink);

        SipSendRoute route = await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, (IPEndPoint)listener.LocalEndPoint!), TransportTest.Bytes("x"), default);
        using Socket accepted = await listener.AcceptAsync();
        SipStreamConnection connection = route.Connection!;
        byte[] chunk = new byte[4000];
        SipTransportException? failure = null;
        for (int i = 0; i < 100_000 && failure is null; i++)
        {
            try
            {
                connection.Send(chunk);
            }
            catch (SipTransportException exception)
            {
                failure = exception;
            }

            if (i % 64 == 0)
            {
                await Task.Yield();
            }
        }

        Assert.NotNull(failure);
        RecordingSink.Closed closed = await sink.NextClosedAsync();
        Assert.Equal(SipConnectionCloseReason.WriteQueueFull, closed.Reason);
        Assert.False(connection.IsOpen);
        Assert.Throws<SipTransportException>(() => connection.Send(chunk));
    }

    [Fact]
    public async Task ARemoteCloseIsReportedAndTheConnectionForgotten()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var sink = new RecordingSink();
        server.Start(sink);
        string id;
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
            await client.GetStream().WriteAsync(TransportTest.Bytes(TransportTest.Request()));
            RecordingSink.Received received = await sink.NextMessageAsync();
            id = received.Source.ConnectionId!;
            Assert.True(server.TryGetConnection(id, out _));
        }

        RecordingSink.Closed closed = await sink.NextClosedAsync();
        Assert.Equal(SipConnectionCloseReason.RemoteClosed, closed.Reason);
        Assert.False(server.TryGetConnection(id, out _));
        Assert.Equal(0, server.Connections.Count);
    }

    [Fact]
    public async Task SendingOnAClosedSourceFailsWithConnectionLost()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var sink = new RecordingSink();
        server.Start(sink);
        SipTransportSource source;
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
            await client.GetStream().WriteAsync(TransportTest.Bytes(TransportTest.Request()));
            source = (await sink.NextMessageAsync()).Source;
        }

        await sink.NextClosedAsync();
        SipTransportException exception = await Assert.ThrowsAsync<SipTransportException>(
            async () => await server.SendToSourceAsync(source, TransportTest.Bytes("SIP/2.0 200 OK\r\n\r\n"), default));
        Assert.Equal(SipTransportError.ConnectionLost, exception.Error);
    }

    [Fact]
    public async Task AnUnpinnedOutboundConnectionClosesAfterTheIdleTimeout()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        server.Start(new RecordingSink());
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        var sink = new RecordingSink();
        client.Start(sink);

        SipSendRoute route = await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, server.Listeners[0].BoundEndPoint), TransportTest.Bytes(TransportTest.Request()), default);
        await Task.Delay(50);
        time.Advance(TimeSpan.FromSeconds(32));
        Assert.True(route.Connection!.IsOpen);
        time.Advance(TimeSpan.FromSeconds(1));
        RecordingSink.Closed closed = await sink.NextClosedAsync();
        Assert.Equal(SipConnectionCloseReason.Idle, closed.Reason);
        Assert.Same(route.Connection, closed.Connection);
    }

    [Fact]
    public async Task AnUnpinnedInboundConnectionClosesAfterTenMinutesIdle()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()) with { TimeProvider = time });
        var sink = new RecordingSink();
        server.Start(sink);
        using var client = new TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        await client.GetStream().WriteAsync(TransportTest.Bytes(TransportTest.Request()));
        SipStreamConnection connection = (await sink.NextMessageAsync()).Source.Connection!;

        await time.AdvanceInStepsAsync(TimeSpan.FromSeconds(599), TimeSpan.FromSeconds(30), 1);
        Assert.True(connection.IsOpen);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(SipConnectionCloseReason.Idle, (await sink.NextClosedAsync()).Reason);
    }

    [Fact]
    public async Task APinnedConnectionStaysOpenAndSendsKeepAlives()
    {
        var time = new ConcurrentManualTime();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(TransportTest.LoopbackAny);
        listener.Listen();
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        var sink = new RecordingSink();
        client.Start(sink);

        SipSendRoute route = await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, (IPEndPoint)listener.LocalEndPoint!), TransportTest.Bytes("X"), default);
        using Socket accepted = await listener.AcceptAsync();
        await using var peer = new NetworkStream(accepted);
        Assert.Equal("X", Encoding.ASCII.GetString(await TransportTest.ReadAtLeastAsync(peer, 1)));
        SipStreamConnection connection = route.Connection!;
        connection.AddPin();

        // 90 s of send idleness, then CRLFCRLF (RFC 5626 section 4.4.1; pjinc/sip_config.h:838).
        time.Advance(TimeSpan.FromSeconds(89));
        await Task.Delay(30);
        Assert.Equal(0, accepted.Available);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("\r\n\r\n", Encoding.ASCII.GetString(await TransportTest.ReadAtLeastAsync(peer, 4)));

        // The pong arrives: no failure, next ping 90 s after the last send.
        await peer.WriteAsync(TransportTest.Bytes("\r\n"));
        await TransportTest.WaitUntilAsync(() => client.Counters.PongsReceivedCount == 1, what: "pong");
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.True(connection.IsOpen);
        time.Advance(TimeSpan.FromSeconds(79));
        Assert.Equal("\r\n\r\n", Encoding.ASCII.GetString(await TransportTest.ReadAtLeastAsync(peer, 4)));

        // No pong this time: the connection fails 10 s later.
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.True(connection.IsOpen);
        time.Advance(TimeSpan.FromSeconds(1));
        RecordingSink.Closed closed = await sink.NextClosedAsync();
        Assert.Equal(SipConnectionCloseReason.KeepAliveTimeout, closed.Reason);
        Assert.Equal(2, client.Counters.PingsSentCount);
    }

    [Fact]
    public async Task ReleasingTheLastPinStartsTheIdlePeriod()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        server.Start(new RecordingSink());
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time, StreamKeepAliveInterval = TimeSpan.FromHours(1) });
        var sink = new RecordingSink();
        client.Start(sink);
        SipSendRoute route = await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, server.Listeners[0].BoundEndPoint), TransportTest.Bytes(TransportTest.Request()), default);
        SipStreamConnection connection = route.Connection!;
        connection.AddPin();
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(connection.IsOpen);
        connection.ReleasePin();
        time.Advance(TimeSpan.FromSeconds(32));
        Assert.True(connection.IsOpen);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SipConnectionCloseReason.Idle, (await sink.NextClosedAsync()).Reason);
        Assert.Throws<InvalidOperationException>(connection.ReleasePin);
    }

    [Fact]
    public async Task AnAcceptedConnectionMustSendAMessageWithin32Seconds()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()) with { TimeProvider = time });
        var sink = new RecordingSink();
        server.Start(sink);
        using var client = new TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        await TransportTest.WaitUntilAsync(() => server.Connections.Count == 1, what: "accepted");
        await client.GetStream().WriteAsync(TransportTest.Bytes("\r\n\r\n"));   // pings do not count
        await TransportTest.ReadAtLeastAsync(client.GetStream(), 2);
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, server.Connections.Count);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SipConnectionCloseReason.SlowSender, (await sink.NextClosedAsync()).Reason);
        Assert.Equal(string.Empty, await TransportTest.ReadToCloseAsync(client.GetStream()));
    }

    [Fact]
    public async Task AMessageTricklingSlowerThan32SecondsIsCutOff()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()) with { TimeProvider = time });
        var sink = new RecordingSink();
        server.Start(sink);
        using var client = new TcpClient();
        await client.ConnectAsync(server.Listeners[0].BoundEndPoint);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(TransportTest.Bytes(TransportTest.Request(callId: "first")));
        await sink.NextMessageAsync();

        byte[] partial = TransportTest.Bytes(TransportTest.Request(callId: "slow"));
        for (int i = 0; i < 10; i++)
        {
            await stream.WriteAsync(partial.AsMemory(i, 1));
            await Task.Delay(10);
            time.Advance(TimeSpan.FromSeconds(3));
        }

        Assert.Equal(1, server.Connections.Count);
        await stream.WriteAsync(partial.AsMemory(10, 1));
        await Task.Delay(20);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(SipConnectionCloseReason.SlowSender, (await sink.NextClosedAsync()).Reason);
    }

    [Fact]
    public async Task ExchangesMessagesOverIPv6WhenAvailable()
    {
        if (!TransportTest.IPv6LoopbackAvailable())
        {
            return;
        }

        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp(IPAddress.IPv6Loopback)));
        var sink = new RecordingSink();
        server.Start(sink);
        await using SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp(IPAddress.IPv6Any)));
        client.Start(new RecordingSink());
        SipSendRoute route = await client.SendRequestAsync(new SipSendTarget(SipTransportProtocol.Tcp, server.Listeners[0].BoundEndPoint), TransportTest.Tail(), TransportTest.ViaEncoder, default);
        Assert.Equal("::1", route.SentByHost);
        RecordingSink.Received received = await sink.NextMessageAsync();
        Assert.Contains("Via: SIP/2.0/TCP [::1]:", received.Text);
        Assert.Equal(AddressFamily.InterNetworkV6, received.Source.RemoteEndPoint.AddressFamily);
    }

    [Fact]
    public async Task DisposalClosesConnectionsAfterDrainingWrites()
    {
        await using SipTransportManager server = SipTransportManager.Create(TransportTest.Options(TransportTest.Tcp()));
        var serverSink = new RecordingSink();
        server.Start(serverSink);
        SipTransportManager client = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        client.Start(new RecordingSink());
        SipSendRoute route = await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, server.Listeners[0].BoundEndPoint), TransportTest.Bytes(TransportTest.Request(callId: "one")), default);
        route.Connection!.Send(TransportTest.Bytes(TransportTest.Request(callId: "two")));
        await client.DisposeAsync();
        Assert.Contains("Call-ID: one", (await serverSink.NextMessageAsync()).Text);
        Assert.Contains("Call-ID: two", (await serverSink.NextMessageAsync()).Text);
        Assert.Equal(SipConnectionCloseReason.RemoteClosed, (await serverSink.NextClosedAsync()).Reason);
        Assert.False(route.Connection.IsOpen);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, server.Listeners[0].BoundEndPoint), TransportTest.Bytes("x"), default));
    }
}
