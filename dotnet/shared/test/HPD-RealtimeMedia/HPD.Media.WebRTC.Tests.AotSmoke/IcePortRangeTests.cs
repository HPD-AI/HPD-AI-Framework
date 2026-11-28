#nullable enable

using System.Net;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>The ICE socket binds within <see cref="IceDatagramPathOptions.Ports"/>.</summary>
public sealed class IcePortRangeTests
{
    [Fact]
    public async Task Factory_BindsTheFirstFreePortInTheRange_AndAdvertisesIt()
    {
        UdpPortRange range = FreeRange(2);
        await using var first = new FullIceDatagramPathFactory(Options(range));
        await using var second = new FullIceDatagramPathFactory(Options(range));

        Assert.Equal(range.First, (await ReadHostAsync(first)).EndPoint!.Port);
        Assert.Equal(range.Last, (await ReadHostAsync(second)).EndPoint!.Port);
        var exhausted = Assert.Throws<IOException>(() => new FullIceDatagramPathFactory(Options(range)));
        Assert.Contains(range.ToString(), exhausted.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Factory_ReusesAPortOnceItsFactoryIsDisposed()
    {
        UdpPortRange range = FreeRange(1);
        var first = new FullIceDatagramPathFactory(Options(range));
        await first.DisposeAsync();

        await using var second = new FullIceDatagramPathFactory(Options(range));
        Assert.Equal(range.First, (await ReadHostAsync(second)).EndPoint!.Port);
    }

    [Fact]
    public void Options_RejectAPortRangeTogetherWithABindPort()
    {
        UdpPortRange range = FreeRange(1);
        Assert.Throws<ArgumentException>(() => new FullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.Full,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, range.First),
            Ports = range
        }));
    }

    private static IceDatagramPathOptions Options(UdpPortRange range) => new()
    {
        Mode = IceMode.Full,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        Ports = range
    };

    private static async Task<IceCandidate> ReadHostAsync(FullIceDatagramPathFactory factory)
    {
        IceCandidateEvent? host = await factory.ReadCandidateEventAsync();
        Assert.Equal(IceCandidateType.Host, host!.Value.Candidate.CandidateType);
        return host.Value.Candidate;
    }

    /// <summary>Finds <paramref name="count"/> consecutive loopback UDP ports that are free right now.</summary>
    internal static UdpPortRange FreeRange(int count)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int first = Random.Shared.Next(20_000, 60_000);
            var range = new UdpPortRange(first, first + count - 1);
            var bound = new List<System.Net.Sockets.Socket>();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    bound.Add(range.BindUdpSocket(IPAddress.Loopback));
                }

                if (bound.Select(socket => ((IPEndPoint)socket.LocalEndPoint!).Port).SequenceEqual(Enumerable.Range(first, count)))
                {
                    return range;
                }
            }
            catch (IOException)
            {
            }
            finally
            {
                foreach (System.Net.Sockets.Socket socket in bound)
                {
                    socket.Dispose();
                }
            }
        }

        throw new InvalidOperationException("No free loopback UDP port range was found.");
    }
}
