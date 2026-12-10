#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Media.Stun;

namespace HPD.Media.Sip.Tests.Transport;

public sealed class SipKeepAliveTests
{
    [Fact]
    public async Task UdpCrlfKeepAlivesGoOutEveryInterval()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        manager.Start(new RecordingSink());
        using var registrar = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        registrar.Bind(TransportTest.LoopbackAny);

        using SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Udp,
            RemoteEndPoint = (IPEndPoint)registrar.LocalEndPoint!,
            Listener = manager.Listeners[0]
        });

        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, flow.Sent);
        time.Advance(TimeSpan.FromSeconds(1));
        byte[] first = await SipUdpTransportTests.ReceiveAsync(registrar);
        Assert.Equal("\r\n\r\n", Encoding.ASCII.GetString(first));
        time.Advance(TimeSpan.FromSeconds(30));
        await SipUdpTransportTests.ReceiveAsync(registrar);
        Assert.Equal(2, flow.Sent);

        flow.Dispose();
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(2, flow.Sent);
    }

    [Fact]
    public async Task Rfc5626IntervalsAreJitteredBetween80And100Percent()
    {
        var time = new ConcurrentManualTime();
        double next = 0.0;
        SipTransportOptions options = TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time, JitterSource = () => next };
        await using SipTransportManager manager = SipTransportManager.Create(options);
        manager.Start(new RecordingSink());
        using var registrar = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        registrar.Bind(TransportTest.LoopbackAny);

        using SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Udp,
            RemoteEndPoint = (IPEndPoint)registrar.LocalEndPoint!,
            Interval = TimeSpan.FromSeconds(100),
            Jitter = true
        });

        // First interval drawn with 0.0: 80 s.
        next = 1.0;
        time.Advance(TimeSpan.FromSeconds(79));
        Assert.Equal(0, flow.Sent);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, flow.Sent);

        // Second interval drawn with 1.0: 100 s.
        time.Advance(TimeSpan.FromSeconds(99));
        Assert.Equal(1, flow.Sent);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, flow.Sent);
        Assert.Equal(TimeSpan.FromSeconds(90), SipKeepAlive.Jittered(TimeSpan.FromSeconds(100), () => 0.5));
    }

    [Fact]
    public async Task StunKeepAlivesLearnTheMappedAddress()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager registrar = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        registrar.Start(new RecordingSink());
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        manager.Start(new RecordingSink());

        IPEndPoint? discovered = null;
        SipKeepAliveFailure? failed = null;
        using SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Udp,
            RemoteEndPoint = registrar.Listeners[0].BoundEndPoint,
            Kind = SipKeepAliveKind.Stun,
            Interval = TimeSpan.FromSeconds(25),
            MappedAddressDiscovered = (_, mapped) => discovered = mapped,
            Failed = (_, failure) => failed = failure
        });

        time.Advance(TimeSpan.FromSeconds(25));
        await TransportTest.WaitUntilAsync(() => discovered is not null, what: "mapped address");
        Assert.Equal(manager.Listeners[0].BoundEndPoint, discovered);
        Assert.Equal(discovered, flow.MappedAddress);
        Assert.Equal(0, manager.Stun.PendingClients);

        time.Advance(TimeSpan.FromSeconds(25));
        await TransportTest.WaitUntilAsync(() => registrar.Counters.StunRequestsAnsweredCount == 2, what: "second answer");
        await TransportTest.WaitUntilAsync(() => manager.Stun.PendingClients == 0, what: "second response");
        Assert.Null(failed);
        Assert.Equal(2, flow.Sent);
    }

    [Fact]
    public async Task AChangedMappingFailsTheFlow()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        manager.Start(new RecordingSink());
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(TransportTest.LoopbackAny);
        var failures = new List<SipKeepAliveFailure>();
        using SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Udp,
            RemoteEndPoint = (IPEndPoint)server.LocalEndPoint!,
            Kind = SipKeepAliveKind.Stun,
            Interval = TimeSpan.FromSeconds(25),
            Failed = (_, failure) =>
            {
                lock (failures)
                {
                    failures.Add(failure);
                }
            }
        });

        time.Advance(TimeSpan.FromSeconds(25));
        await AnswerAsync(server, new IPEndPoint(IPAddress.Parse("203.0.113.5"), 40000));
        await TransportTest.WaitUntilAsync(() => flow.MappedAddress is not null, what: "first mapping");
        time.Advance(TimeSpan.FromSeconds(25));
        await AnswerAsync(server, new IPEndPoint(IPAddress.Parse("203.0.113.5"), 40001));
        // The failure callback runs before disposal, while IsFailed is published before the callback.
        await TransportTest.WaitUntilAsync(() => flow.IsDisposed, what: "failed flow disposal");
        Assert.True(flow.IsFailed);
        Assert.Equal([SipKeepAliveFailure.MappingChanged], failures);
    }

    [Fact]
    public async Task AnUnansweredStunKeepAliveRetransmitsPerRfc5389AndTimesOut()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        manager.Start(new RecordingSink());
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(TransportTest.LoopbackAny);
        SipKeepAliveFailure? failure = null;
        using SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Udp,
            RemoteEndPoint = (IPEndPoint)server.LocalEndPoint!,
            Kind = SipKeepAliveKind.Stun,
            Interval = TimeSpan.FromSeconds(20),
            Failed = (_, f) => failure = f
        });

        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, flow.Sent);

        // RFC 5389 section 7.2.1: requests at 0, 0.5, 1.5, 3.5, 7.5, 15.5, 31.5 s; failure at 39.5 s.
        double[] instants = [0.5, 1.5, 3.5, 7.5, 15.5, 31.5];
        double now = 0;
        int expected = 1;
        foreach (double instant in instants)
        {
            time.Advance(TimeSpan.FromSeconds(instant - now - 0.01));
            Assert.Equal(expected, flow.Sent);
            time.Advance(TimeSpan.FromSeconds(0.01));
            Assert.Equal(++expected, flow.Sent);
            now = instant;
        }

        time.Advance(TimeSpan.FromSeconds(39.5 - now - 0.01));
        Assert.Null(failure);
        time.Advance(TimeSpan.FromSeconds(0.01));
        Assert.Equal(SipKeepAliveFailure.Timeout, failure);
        Assert.Equal(7, flow.Sent);
        Assert.Equal(0, manager.Stun.PendingClients);

        int received = 0;
        while (server.Available > 0)
        {
            byte[] request = await SipUdpTransportTests.ReceiveAsync(server);
            Assert.True(StunMessage.IsStunMessage(request));
            received++;
        }

        Assert.Equal(7, received);
    }

    [Fact]
    public async Task AStunResponseFromAnotherSourceIsIgnored()
    {
        var time = new ConcurrentManualTime();
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        manager.Start(new RecordingSink());
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(TransportTest.LoopbackAny);
        using var spoofer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        spoofer.Bind(TransportTest.LoopbackAny);
        using SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Udp,
            RemoteEndPoint = (IPEndPoint)server.LocalEndPoint!,
            Kind = SipKeepAliveKind.Stun,
            Interval = TimeSpan.FromSeconds(20)
        });

        time.Advance(TimeSpan.FromSeconds(20));
        byte[] request = await SipUdpTransportTests.ReceiveAsync(server);
        byte[] response = new byte[64];
        Assert.True(StunBindingMessage.TryWriteBindingSuccessResponseForRequest(response, request, new IPEndPoint(IPAddress.Parse("203.0.113.9"), 1), out int length));
        await spoofer.SendToAsync(response.AsMemory(0, length), manager.Listeners[0].BoundEndPoint);
        await Task.Delay(100);
        Assert.Null(flow.MappedAddress);
        Assert.Equal(1, manager.Stun.PendingClients);
    }

    [Fact]
    public async Task StreamFlowsPingAtTheirIntervalAndFailWithoutPong()
    {
        var time = new ConcurrentManualTime();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(TransportTest.LoopbackAny);
        listener.Listen();
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()) with { TimeProvider = time });
        var sink = new RecordingSink();
        manager.Start(sink);
        SipSendRoute route = await manager.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, (IPEndPoint)listener.LocalEndPoint!), TransportTest.Bytes("R"), default);
        using Socket accepted = await listener.AcceptAsync();
        await using var peer = new NetworkStream(accepted);
        await TransportTest.ReadAtLeastAsync(peer, 1);

        SipKeepAliveFailure? failure = null;
        SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Tcp,
            RemoteEndPoint = (IPEndPoint)listener.LocalEndPoint!,
            ConnectionId = route.Connection!.Id,
            Interval = TimeSpan.FromSeconds(20),
            Failed = (_, f) => failure = f
        });
        Assert.Equal(1, route.Connection.Pins);

        time.Advance(TimeSpan.FromSeconds(19));
        await Task.Delay(20);
        Assert.Equal(0, accepted.Available);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("\r\n\r\n", Encoding.ASCII.GetString(await TransportTest.ReadAtLeastAsync(peer, 4)));
        time.Advance(TimeSpan.FromSeconds(10));
        await TransportTest.WaitUntilAsync(() => failure is not null, what: "flow failure");
        Assert.Equal(SipKeepAliveFailure.Timeout, failure);
        Assert.Equal(SipConnectionCloseReason.KeepAliveTimeout, (await sink.NextClosedAsync()).Reason);
        Assert.True(flow.IsDisposed);
    }

    [Fact]
    public async Task AStreamFlowFailsWhenItsConnectionCloses()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(TransportTest.LoopbackAny);
        listener.Listen();
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        manager.Start(new RecordingSink());
        SipSendRoute route = await manager.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, (IPEndPoint)listener.LocalEndPoint!), TransportTest.Bytes("R"), default);
        Socket accepted = await listener.AcceptAsync();
        SipKeepAliveFailure? failure = null;
        using SipKeepAlive flow = manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Tcp,
            RemoteEndPoint = (IPEndPoint)listener.LocalEndPoint!,
            Failed = (_, f) => failure = f
        });
        accepted.Dispose();
        await TransportTest.WaitUntilAsync(() => failure is not null, what: "flow failure");
        Assert.Equal(SipKeepAliveFailure.ConnectionClosed, failure);
        Assert.False(route.Connection!.IsOpen);
    }

    [Fact]
    public async Task AStreamFlowNeedsAnOpenConnection()
    {
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(TransportTest.Udp()));
        manager.Start(new RecordingSink());
        SipTransportException exception = Assert.Throws<SipTransportException>(() => manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Tcp,
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 5060)
        }));
        Assert.Equal(Diagnostics.SipTransportError.ConnectionLost, exception.Error);
        Assert.Throws<ArgumentException>(() => manager.StartKeepAlive(new SipKeepAliveOptions
        {
            Protocol = SipTransportProtocol.Tcp,
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 5060),
            Kind = SipKeepAliveKind.Stun
        }));
    }

    private static async Task AnswerAsync(Socket server, IPEndPoint mapped)
    {
        byte[] buffer = new byte[1500];
        using var cts = new CancellationTokenSource(5000);
        SocketReceiveFromResult result = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
        Assert.Equal(StunMessage.BindingMethod, (ushort)(BinaryPrimitives.ReadUInt16BigEndian(buffer) & 0x000F));
        byte[] response = new byte[64];
        Assert.True(StunBindingMessage.TryWriteBindingSuccessResponseForRequest(response, buffer.AsSpan(0, result.ReceivedBytes), mapped, out int length));
        await server.SendToAsync(response.AsMemory(0, length), result.RemoteEndPoint);
    }
}
