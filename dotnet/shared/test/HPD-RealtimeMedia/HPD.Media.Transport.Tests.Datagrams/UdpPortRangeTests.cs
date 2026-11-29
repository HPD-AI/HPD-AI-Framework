#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Media.Transport;

namespace HPD.Media.Transport.Tests.Datagrams;

public sealed class UdpPortRangeTests
{
    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 9)]
    [InlineData(1, 65536)]
    [InlineData(65536, 65536)]
    [InlineData(-1, 5)]
    public void Constructor_RejectsPortsOutsideOneTo65535AndInvertedRanges(int first, int last)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpPortRange(first, last));
    }

    [Fact]
    public void Range_IsInclusive_AndReadsAsFirstDashLast()
    {
        var range = new UdpPortRange(50000, 50100);
        Assert.Equal(50000, range.First);
        Assert.Equal(50100, range.Last);
        Assert.Equal(101, range.Count);
        Assert.Equal("50000-50100", range.ToString());
        Assert.Equal("1-65535", new UdpPortRange(1, 65535).ToString());
        Assert.Equal("40000", new UdpPortRange(40000, 40000).ToString());
        Assert.Equal(new UdpPortRange(50000, 50100), range);
    }

    [Fact]
    public void BindUdpSocket_BindsTheFirstFreePort_AndFailsNamingTheRangeWhenAllAreTaken()
    {
        UdpPortRange range = FreeRange(2);
        using Socket first = range.BindUdpSocket(IPAddress.Loopback);
        using Socket second = range.BindUdpSocket(IPAddress.Loopback);

        Assert.Equal(new IPEndPoint(IPAddress.Loopback, range.First), first.LocalEndPoint);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, range.Last), second.LocalEndPoint);
        Assert.Equal(SocketType.Dgram, first.SocketType);
        var exhausted = Assert.Throws<IOException>(() => range.BindUdpSocket(IPAddress.Loopback));
        Assert.Contains(range.ToString(), exhausted.Message, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1", exhausted.Message, StringComparison.Ordinal);
        Assert.IsType<SocketException>(exhausted.InnerException);
    }

    [Fact]
    public void BindUdpSocket_SkipsAPortInUse()
    {
        UdpPortRange range = FreeRange(2);
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        other.Bind(new IPEndPoint(IPAddress.Loopback, range.First));

        using Socket bound = range.BindUdpSocket(IPAddress.Loopback);

        Assert.Equal(range.Last, ((IPEndPoint)bound.LocalEndPoint!).Port);
    }

    [Fact]
    public void BindUdpSocketPair_BindsEvenRtpAndNextOddRtcp()
    {
        UdpPortRange range = FreeRange(4, evenFirst: true);
        (Socket rtp, Socket rtcp) = range.BindUdpSocketPair(IPAddress.Loopback);
        using (rtp)
        using (rtcp)
        {
            int rtpPort = ((IPEndPoint)rtp.LocalEndPoint!).Port;
            Assert.Equal(range.First, rtpPort);
            Assert.Equal(0, rtpPort % 2);
            Assert.Equal(new IPEndPoint(IPAddress.Loopback, rtpPort + 1), rtcp.LocalEndPoint);
            Assert.Equal(SocketType.Dgram, rtp.SocketType);
            Assert.Equal(ProtocolType.Udp, rtcp.ProtocolType);

            // The second pair is the next even/odd pair; then the range is exhausted.
            (Socket rtp2, Socket rtcp2) = range.BindUdpSocketPair(IPAddress.Loopback);
            using (rtp2)
            using (rtcp2)
            {
                Assert.Equal(range.First + 2, ((IPEndPoint)rtp2.LocalEndPoint!).Port);
                Assert.Equal(range.First + 3, ((IPEndPoint)rtcp2.LocalEndPoint!).Port);
                IOException exhausted = Assert.Throws<IOException>(() => range.BindUdpSocketPair(IPAddress.Loopback));
                Assert.Contains(range.ToString(), exhausted.Message, StringComparison.Ordinal);
                Assert.Contains("127.0.0.1", exhausted.Message, StringComparison.Ordinal);
                Assert.IsType<SocketException>(exhausted.InnerException);
            }
        }
    }

    [Fact]
    public void BindUdpSocketPair_StartsAtTheFirstEvenPort_AndSkipsAPairWithEitherPortInUse()
    {
        // An odd first port: the first pair starts one above it.
        UdpPortRange free = FreeRange(7, evenFirst: true);
        var range = new UdpPortRange(free.First + 1, free.Last);
        using var blocker = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        blocker.Bind(new IPEndPoint(IPAddress.Loopback, free.First + 3)); // RTCP port of the first pair

        (Socket rtp, Socket rtcp) = range.BindUdpSocketPair(IPAddress.Loopback);
        using (rtp)
        using (rtcp)
        {
            Assert.Equal(free.First + 4, ((IPEndPoint)rtp.LocalEndPoint!).Port);
            Assert.Equal(free.First + 5, ((IPEndPoint)rtcp.LocalEndPoint!).Port);
        }

        // The RTP socket of the skipped pair was released: the even port is free again.
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, free.First + 2));
    }

    [Theory]
    [InlineData(50001, 50001)]
    [InlineData(50000, 50000)]
    [InlineData(50001, 50002)]
    [InlineData(65535, 65535)]
    public void BindUdpSocketPair_RejectsARangeWithoutAnEvenOddPair(int first, int last)
    {
        var range = new UdpPortRange(first, last);
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => range.BindUdpSocketPair(IPAddress.Loopback));
        Assert.Contains(range.ToString(), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindUdpSocketPair_BindsIPv6WhenAvailable()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return;
        }

        UdpPortRange range = FreeRange(4, evenFirst: true, IPAddress.IPv6Loopback);
        (Socket rtp, Socket rtcp) = range.BindUdpSocketPair(IPAddress.IPv6Loopback);
        using (rtp)
        using (rtcp)
        {
            Assert.Equal(AddressFamily.InterNetworkV6, rtp.AddressFamily);
            Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, range.First), rtp.LocalEndPoint);
            Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, range.First + 1), rtcp.LocalEndPoint);
            Assert.False(rtp.DualMode);
        }
    }

    [Fact]
    public void BindUdpSocketPair_RejectsNullAddress()
    {
        Assert.Throws<ArgumentNullException>(() => new UdpPortRange(50000, 50001).BindUdpSocketPair(null!));
    }

    private static UdpPortRange FreeRange(int count, bool evenFirst = false, IPAddress? address = null)
    {
        address ??= IPAddress.Loopback;
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int first = Random.Shared.Next(20_000, 60_000) & (evenFirst ? ~1 : ~0);
            var sockets = new List<Socket>();
            try
            {
                for (int port = first; port < first + count; port++)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                    sockets.Add(socket);
                    socket.Bind(new IPEndPoint(address, port));
                }

                return new UdpPortRange(first, first + count - 1);
            }
            catch (SocketException)
            {
            }
            finally
            {
                foreach (Socket socket in sockets)
                {
                    socket.Dispose();
                }
            }
        }

        throw new InvalidOperationException("No free loopback UDP port range was found.");
    }
}
