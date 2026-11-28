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

    private static UdpPortRange FreeRange(int count)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int first = Random.Shared.Next(20_000, 60_000);
            var sockets = new List<Socket>();
            try
            {
                for (int port = first; port < first + count; port++)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sockets.Add(socket);
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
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
