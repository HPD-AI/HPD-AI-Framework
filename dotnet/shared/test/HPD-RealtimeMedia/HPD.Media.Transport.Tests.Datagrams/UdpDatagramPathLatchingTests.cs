#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Media.Transport;

namespace HPD.Media.Transport.Tests.Datagrams;

/// <summary>
/// <see cref="ILatchingDatagramPath"/> on <see cref="UdpDatagramPath"/>: foreign sources, remote switching, and
/// suspended sending, over real loopback sockets.
/// </summary>
public sealed class UdpDatagramPathLatchingTests
{
    private static readonly UdpDatagramPathOptions AnySource = new() { AcceptAnySource = true };

    [Fact]
    public void Options_DefaultToDroppingOtherSources()
    {
        Assert.False(new UdpDatagramPathOptions().AcceptAnySource);
        Assert.Equal(new UdpDatagramPathOptions { AcceptAnySource = true }, AnySource);
    }

    [Fact]
    public async Task AcceptAnySource_ReturnsForeignDatagramsWithTheirActualSource()
    {
        using Socket expected = Bound();
        using Socket foreign = Bound();
        using Socket receiverSocket = Bound();
        await using var receiver = new UdpDatagramPath(receiverSocket, EndPoint(expected), AnySource, ownsSocket: false);
        byte[] buffer = new byte[64];

        await foreign.SendToAsync(new byte[] { 0x80, 1 }, SocketFlags.None, EndPoint(receiverSocket));
        DatagramReceiveResult fromForeign = await Receive(receiver, buffer);
        await expected.SendToAsync(new byte[] { 0x80, 2 }, SocketFlags.None, EndPoint(receiverSocket));
        DatagramReceiveResult fromExpected = await Receive(receiver, buffer);

        Assert.True(fromForeign.HasDatagram);
        Assert.Equal(EndPoint(foreign), fromForeign.RemoteEndPoint);
        Assert.Equal(EndPoint(receiverSocket), fromForeign.LocalEndPoint);
        Assert.Equal(EndPoint(expected), fromExpected.RemoteEndPoint);
        Assert.Same(receiver.CurrentRemoteEndPoint, fromExpected.RemoteEndPoint);
        Assert.Equal(2, buffer[1]);
        Assert.Equal(1, receiver.OtherSourceDatagramsAccepted);
        Assert.Equal(0, receiver.OtherSourceDatagramsDropped);
        Assert.Equal(EndPoint(expected), receiver.CurrentRemoteEndPoint);
    }

    [Fact]
    public async Task WithoutAcceptAnySource_ForeignDatagramsAreDroppedAndCounted()
    {
        using Socket expected = Bound();
        using Socket foreign = Bound();
        using Socket receiverSocket = Bound();
        await using var receiver = new UdpDatagramPath(receiverSocket, EndPoint(expected), new UdpDatagramPathOptions(), ownsSocket: false);
        byte[] buffer = new byte[64];

        await foreign.SendToAsync(new byte[] { 1 }, SocketFlags.None, EndPoint(receiverSocket));
        await foreign.SendToAsync(new byte[] { 2 }, SocketFlags.None, EndPoint(receiverSocket));
        await expected.SendToAsync(new byte[] { 3 }, SocketFlags.None, EndPoint(receiverSocket));
        DatagramReceiveResult result = await Receive(receiver, buffer);

        Assert.Equal(3, buffer[0]);
        Assert.Equal(EndPoint(expected), result.RemoteEndPoint);
        Assert.Equal(2, receiver.OtherSourceDatagramsDropped);
        Assert.Equal(0, receiver.OtherSourceDatagramsAccepted);
    }

    [Fact]
    public async Task RepeatedForeignSource_ReusesOneEndPoint_AndANewSourceGetsItsOwn()
    {
        using Socket expected = Bound();
        using Socket first = Bound();
        using Socket second = Bound();
        using Socket receiverSocket = Bound();
        await using var receiver = new UdpDatagramPath(receiverSocket, EndPoint(expected), AnySource, ownsSocket: false);
        byte[] buffer = new byte[64];

        await first.SendToAsync(new byte[] { 1 }, SocketFlags.None, EndPoint(receiverSocket));
        IPEndPoint a = (await Receive(receiver, buffer)).RemoteEndPoint!;
        await first.SendToAsync(new byte[] { 1 }, SocketFlags.None, EndPoint(receiverSocket));
        IPEndPoint b = (await Receive(receiver, buffer)).RemoteEndPoint!;
        await second.SendToAsync(new byte[] { 2 }, SocketFlags.None, EndPoint(receiverSocket));
        IPEndPoint c = (await Receive(receiver, buffer)).RemoteEndPoint!;

        Assert.Same(a, b);
        Assert.Equal(EndPoint(first), a);
        Assert.Equal(EndPoint(second), c);
    }

    [Fact]
    public async Task SetRemoteEndPoint_SwitchesBothSendDestinationAndReceiveMatch()
    {
        using Socket oldPeer = Bound();
        using Socket newPeer = Bound();
        using Socket localSocket = Bound();
        await using var path = new UdpDatagramPath(localSocket, EndPoint(oldPeer), new UdpDatagramPathOptions(), ownsSocket: false);
        byte[] buffer = new byte[64];

        await path.SendAsync(new byte[] { 1 });
        Assert.Equal(1, await ReceiveRaw(oldPeer, buffer));

        ILatchingDatagramPath latching = path;
        latching.SetRemoteEndPoint(EndPoint(newPeer));
        Assert.Equal(EndPoint(newPeer), latching.CurrentRemoteEndPoint);
        Assert.Equal(EndPoint(newPeer), path.RemoteEndPoint);

        await path.SendAsync(new byte[] { 2 });
        Assert.Equal(1, await ReceiveRaw(newPeer, buffer));
        Assert.Equal(2, buffer[0]);

        // The old peer is now a foreign source and is dropped; the new one is received.
        await oldPeer.SendToAsync(new byte[] { 3 }, SocketFlags.None, EndPoint(localSocket));
        await newPeer.SendToAsync(new byte[] { 4 }, SocketFlags.None, EndPoint(localSocket));
        DatagramReceiveResult result = await Receive(path, buffer);
        Assert.Equal(4, buffer[0]);
        Assert.Equal(EndPoint(newPeer), result.RemoteEndPoint);
        Assert.Equal(1, path.OtherSourceDatagramsDropped);
        Assert.False(oldPeer.Poll(100_000, SelectMode.SelectRead));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0.0.0.0")]
    [InlineData("port0")]
    public async Task SuspendedRemote_DropsSendsSilentlyAndCountsThem_ThenResumes(string? form)
    {
        using Socket peer = Bound();
        using Socket localSocket = Bound();
        IPEndPoint? suspended = form switch
        {
            null => null,
            "port0" => new IPEndPoint(IPAddress.Loopback, 0),
            _ => new IPEndPoint(IPAddress.Parse(form), 5004),
        };
        await using var path = new UdpDatagramPath(localSocket, suspended, new UdpDatagramPathOptions(), ownsSocket: false);

        Assert.Null(path.CurrentRemoteEndPoint);
        Assert.Equal(new IPEndPoint(IPAddress.Any, 0), path.RemoteEndPoint);
        await path.SendAsync(new byte[] { 1 });
        await path.SendAsync(new byte[] { 2 });
        Assert.Equal(2, path.SuspendedSendsDropped);

        path.SetRemoteEndPoint(EndPoint(peer));
        await path.SendAsync(new byte[] { 3 });
        byte[] buffer = new byte[16];
        Assert.Equal(1, await ReceiveRaw(peer, buffer));
        Assert.Equal(3, buffer[0]);

        // Hold again (an unspecified address, as in an RFC 2543 hold offer).
        path.SetRemoteEndPoint(new IPEndPoint(IPAddress.Any, 40000));
        Assert.Null(path.CurrentRemoteEndPoint);
        await path.SendAsync(new byte[] { 4 });
        Assert.Equal(3, path.SuspendedSendsDropped);
        Assert.False(peer.Poll(100_000, SelectMode.SelectRead));
    }

    [Fact]
    public async Task SuspendedRemote_ReceivesFromAnySourceOnlyWithAcceptAnySource()
    {
        using Socket peer = Bound();
        using Socket strictSocket = Bound();
        using Socket openSocket = Bound();
        await using var strict = new UdpDatagramPath(strictSocket, null, new UdpDatagramPathOptions(), ownsSocket: false);
        await using var open = new UdpDatagramPath(openSocket, null, AnySource, ownsSocket: false);
        byte[] buffer = new byte[16];

        await peer.SendToAsync(new byte[] { 7 }, SocketFlags.None, EndPoint(openSocket));
        DatagramReceiveResult received = await Receive(open, buffer);
        Assert.Equal(EndPoint(peer), received.RemoteEndPoint);

        await peer.SendToAsync(new byte[] { 8 }, SocketFlags.None, EndPoint(strictSocket));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await strict.ReceiveAsync(buffer, timeout.Token));
        Assert.Equal(1, strict.OtherSourceDatagramsDropped);
    }

    [Fact]
    public async Task SwitchingUnderConcurrentSends_NoSendFailsAndEveryDatagramIsDeliveredOrCountedDropped()
    {
        using Socket a = Bound();
        using Socket b = Bound();
        using Socket localSocket = Bound();
        a.ReceiveBufferSize = 1 << 20;
        b.ReceiveBufferSize = 1 << 20;
        await using var path = new UdpDatagramPath(localSocket, EndPoint(a), new UdpDatagramPathOptions(), ownsSocket: false);
        const int senders = 4;
        const int perSender = 500;
        using var stop = new CancellationTokenSource();

        Task switcher = Task.Run(async () =>
        {
            bool toB = true;
            while (!stop.IsCancellationRequested)
            {
                path.SetRemoteEndPoint(toB ? EndPoint(b) : EndPoint(a));
                toB = !toB;
                await Task.Yield();
            }
        });
        Task suspender = Task.Run(async () =>
        {
            int round = 0;
            while (!stop.IsCancellationRequested)
            {
                if (++round % 7 == 0)
                {
                    path.SetRemoteEndPoint(null);
                    await Task.Yield();
                    path.SetRemoteEndPoint(EndPoint(a));
                }

                await Task.Yield();
            }
        });

        Task[] sends = Enumerable.Range(0, senders).Select(sender => Task.Run(async () =>
        {
            byte[] payload = new byte[4];
            for (int i = 0; i < perSender; i++)
            {
                payload[0] = (byte)sender;
                payload[1] = (byte)(i >> 8);
                payload[2] = (byte)i;
                await path.SendAsync(payload);
                if (i % 50 == 0)
                {
                    await Task.Delay(1);
                }
            }
        })).ToArray();

        await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        await Task.WhenAll(switcher, suspender);

        int received = Drain(a) + Drain(b);
        long dropped = path.SuspendedSendsDropped;
        Assert.Equal(senders * perSender, received + dropped);
        Assert.True(received > 0);
        IPEndPoint? final = path.CurrentRemoteEndPoint;
        Assert.True(final is null || final.Equals(EndPoint(a)) || final.Equals(EndPoint(b)));
    }

    [Fact]
    public void SetRemoteEndPoint_RejectsAnotherAddressFamily_AndAfterDispose()
    {
        using Socket socket = Bound();
        var path = new UdpDatagramPath(socket, null, new UdpDatagramPathOptions(), ownsSocket: false);

        ArgumentException wrongFamily = Assert.Throws<ArgumentException>(() => path.SetRemoteEndPoint(new IPEndPoint(IPAddress.IPv6Loopback, 5000)));
        Assert.Equal("remote", wrongFamily.ParamName);

        // An unspecified address of the other family only suspends.
        path.SetRemoteEndPoint(new IPEndPoint(IPAddress.IPv6Any, 5000));
        Assert.Null(path.CurrentRemoteEndPoint);

        _ = path.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => path.SetRemoteEndPoint(new IPEndPoint(IPAddress.Loopback, 5000)));
    }

    [Fact]
    public async Task DualModeSocket_MapsIPv4RemotesAndMatchesTheirDatagrams()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        using var localSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
        localSocket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        using Socket peer = Bound();
        int localPort = EndPoint(localSocket).Port;
        await using var path = new UdpDatagramPath(localSocket, EndPoint(peer), new UdpDatagramPathOptions(), ownsSocket: false);

        Assert.Equal(new IPEndPoint(IPAddress.Loopback.MapToIPv6(), EndPoint(peer).Port), path.CurrentRemoteEndPoint);
        await peer.SendToAsync(new byte[] { 5 }, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, localPort));
        byte[] buffer = new byte[16];
        DatagramReceiveResult result = await Receive(path, buffer);
        Assert.Equal(path.CurrentRemoteEndPoint, result.RemoteEndPoint);

        await path.SendAsync(new byte[] { 6 });
        Assert.Equal(1, await ReceiveRaw(peer, buffer));
        Assert.Equal(6, buffer[0]);
    }

    [Fact]
    public async Task IPv6Loopback_ForeignSourceAndSwitch()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        using Socket expected = Bound(IPAddress.IPv6Loopback);
        using Socket foreign = Bound(IPAddress.IPv6Loopback);
        using Socket receiverSocket = Bound(IPAddress.IPv6Loopback);
        await using var receiver = new UdpDatagramPath(receiverSocket, EndPoint(expected), AnySource, ownsSocket: false);
        byte[] buffer = new byte[16];

        await foreign.SendToAsync(new byte[] { 1 }, SocketFlags.None, EndPoint(receiverSocket));
        Assert.Equal(EndPoint(foreign), (await Receive(receiver, buffer)).RemoteEndPoint);

        receiver.SetRemoteEndPoint(EndPoint(foreign));
        await foreign.SendToAsync(new byte[] { 2 }, SocketFlags.None, EndPoint(receiverSocket));
        DatagramReceiveResult latched = await Receive(receiver, buffer);
        Assert.Same(receiver.CurrentRemoteEndPoint, latched.RemoteEndPoint);
        Assert.Equal(1, receiver.OtherSourceDatagramsAccepted);
        await using var suspended = new UdpDatagramPath(Bound(IPAddress.IPv6Loopback), null);
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Any, 0), suspended.RemoteEndPoint);
    }

    [ReleaseOnlyFact]
    public async Task SteadyReceiveFromCurrentRemote_AllocatesNothing()
    {
        using Socket peer = Bound();
        using Socket receiverSocket = Bound();
        receiverSocket.ReceiveBufferSize = 1 << 20;
        await using var receiver = new UdpDatagramPath(receiverSocket, EndPoint(peer), AnySource, ownsSocket: false);

        long allocated = await MeasureSteadyReceive(receiver, receiverSocket, peer);

        Assert.Equal(0, receiver.OtherSourceDatagramsAccepted);
        Assert.True(allocated <= AllocationBudget, $"{allocated} bytes allocated");
    }

    [ReleaseOnlyFact]
    public async Task SteadyReceiveFromRepeatedForeignSource_AllocatesNothingAfterTheFirst()
    {
        using Socket expected = Bound();
        using Socket foreign = Bound();
        using Socket receiverSocket = Bound();
        receiverSocket.ReceiveBufferSize = 1 << 20;
        await using var receiver = new UdpDatagramPath(receiverSocket, EndPoint(expected), AnySource, ownsSocket: false);

        long allocated = await MeasureSteadyReceive(receiver, receiverSocket, foreign);

        Assert.True(receiver.OtherSourceDatagramsAccepted > 0);
        Assert.True(allocated <= AllocationBudget, $"{allocated} bytes allocated");
    }

    [ReleaseOnlyFact]
    public async Task SteadyReceiveWithoutAcceptAnySource_AllocatesNothing()
    {
        using Socket peer = Bound();
        using Socket receiverSocket = Bound();
        receiverSocket.ReceiveBufferSize = 1 << 20;
        await using var receiver = new UdpDatagramPath(receiverSocket, EndPoint(peer), new UdpDatagramPathOptions(), ownsSocket: false);

        long allocated = await MeasureSteadyReceive(receiver, receiverSocket, peer);

        Assert.True(allocated <= AllocationBudget, $"{allocated} bytes allocated");
    }

    [Fact]
    public async Task Sends_ToTheCurrentRemoteAndWhileSuspended_AllocateNothing()
    {
        using Socket peer = Bound();
        using Socket localSocket = Bound();
        peer.ReceiveBufferSize = 1 << 20;
        await using var path = new UdpDatagramPath(localSocket, EndPoint(peer), AnySource, ownsSocket: false);
        byte[] payload = new byte[172];
        for (int i = 0; i < 16; i++)
        {
            await path.SendAsync(payload);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 256; i++)
        {
            ValueTask send = path.SendAsync(payload);
            Assert.True(send.IsCompletedSuccessfully);
        }

        long toRemote = GC.GetAllocatedBytesForCurrentThread() - before;
        path.SetRemoteEndPoint(null);
        await path.SendAsync(payload);
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 256; i++)
        {
            ValueTask send = path.SendAsync(payload);
            Assert.True(send.IsCompletedSuccessfully);
        }

        long whileSuspended = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, toRemote);
        Assert.Equal(0, whileSuspended);
        Assert.Equal(257, path.SuspendedSendsDropped);
    }

    // Each measured receive completes synchronously on the measuring thread (the datagrams are already queued),
    // so GC.GetAllocatedBytesForCurrentThread sees the whole receive path.
    private const long AllocationBudget = 0;

    private static async Task<long> MeasureSteadyReceive(UdpDatagramPath receiver, Socket receiverSocket, Socket sender)
    {
        IPEndPoint destination = EndPoint(receiverSocket);
        const int warmup = 64;
        const int measured = 512;
        byte[] payload = [0x80, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01];
        byte[] buffer = new byte[1500];
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = cancellation.Token;

        for (int i = 0; i < warmup; i++)
        {
            sender.SendTo(payload, destination);
            DatagramReceiveResult result = await receiver.ReceiveAsync(buffer, token);
            Assert.True(result.HasDatagram);
        }

        // Queue every measured datagram before receiving, so each receive completes synchronously on this thread.
        for (int i = 0; i < measured; i++)
        {
            sender.SendTo(payload, destination);
        }

        await WaitUntilQueued(receiverSocket);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int count = 0;
        for (int i = 0; i < measured; i++)
        {
            ValueTask<DatagramReceiveResult> pending = receiver.ReceiveAsync(buffer, token);
            if (!pending.IsCompleted)
            {
                break;
            }

            count += pending.Result.HasDatagram ? 1 : 0;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(measured, count);
        return allocated;
    }

    private static async Task WaitUntilQueued(Socket receiverSocket)
    {
        // Loopback delivery is immediate; wait until the first datagram is readable plus a short settle.
        Assert.True(receiverSocket.Poll(5_000_000, SelectMode.SelectRead));
        await Task.Delay(50);
    }

    private static int Drain(Socket socket)
    {
        byte[] buffer = new byte[64];
        int count = 0;
        while (socket.Poll(200_000, SelectMode.SelectRead))
        {
            socket.Receive(buffer);
            count++;
        }

        return count;
    }

    private static Socket Bound(IPAddress? address = null)
    {
        address ??= IPAddress.Loopback;
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(address, 0));
        return socket;
    }

    private static IPEndPoint EndPoint(Socket socket) => (IPEndPoint)socket.LocalEndPoint!;

    private static async Task<int> ReceiveRaw(Socket socket, byte[] buffer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
    }

    private static async ValueTask<DatagramReceiveResult> Receive(IDatagramPath path, Memory<byte> destination)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await path.ReceiveAsync(destination, timeout.Token);
    }
}

/// <summary>
/// An allocation measurement that needs a Release build: Debug compiles async state machines as classes.
/// </summary>
public sealed class ReleaseOnlyFactAttribute : FactAttribute
{
    /// <summary>Initializes a new instance of the <see cref="ReleaseOnlyFactAttribute"/> class.</summary>
    public ReleaseOnlyFactAttribute()
    {
#if DEBUG
        Skip = "Allocation measurements need a Release build; run dotnet test -c Release.";
#endif
    }
}
