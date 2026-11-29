#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Stun;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>Server-reflexive candidates are learned from Binding requests sent on the ICE socket itself.</summary>
public sealed class ServerReflexiveGatheringTests
{
    private static readonly IPAddress Mapped = IPAddress.Parse("203.0.113.7");

    [Fact]
    public async Task Srflx_IsSentFromTheIceSocket_SoItsPortIsTheIceSocketsPort()
    {
        await using var stun = new LoopbackStunServer(Mapped);
        await using FullIceDatagramPathFactory factory = Factory(stun.Options);

        List<IceCandidate> candidates = await GatherAsync(factory);

        IceCandidate host = Assert.Single(candidates, candidate => candidate.CandidateType == IceCandidateType.Host);
        IceCandidate srflx = Assert.Single(candidates, candidate => candidate.CandidateType == IceCandidateType.ServerReflexive);

        // The responder maps whatever source port it saw; that port is the ICE socket's only when the
        // request left from the ICE socket, not from a socket of its own.
        Assert.Equal(host.EndPoint!.Port, Assert.Single(stun.RequestSources.Distinct()).Port);
        Assert.Equal(new IPEndPoint(Mapped, host.EndPoint.Port), srflx.EndPoint);
        IceCandidateAttribute[] attributes = srflx.ExtensionAttributes.ToArray();
        Assert.Contains(attributes, attribute => attribute is { Name: "raddr", Value: "127.0.0.1" });
        Assert.Contains(attributes, attribute => attribute.Name == "rport" && attribute.Value == host.EndPoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(srflx.Priority < host.Priority);
    }

    [Fact]
    public async Task Srflx_IsLeftOutWhenTheMappedAddressIsTheHostAddress()
    {
        await using var stun = new LoopbackStunServer(mappedAddress: null);
        await using FullIceDatagramPathFactory factory = Factory(stun.Options);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.NotEmpty(stun.RequestSources);
        Assert.Equal(IceCandidateType.Host, Assert.Single(candidates).CandidateType);
    }

    [Fact]
    public async Task Srflx_SurvivesALostRequestThroughRetransmission()
    {
        await using var stun = new LoopbackStunServer(Mapped, dropFirst: 2);
        await using FullIceDatagramPathFactory factory = Factory(stun.Options);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.Contains(candidates, candidate => candidate.CandidateType == IceCandidateType.ServerReflexive);
        Assert.True(stun.RequestSources.Count >= 3);
    }

    [Theory]
    [InlineData(IceGatheringPolicy.RelayOnly)]
    [InlineData(IceGatheringPolicy.HostOnly)]
    public async Task Srflx_IsNotGatheredUnlessThePolicyAllowsEveryType(IceGatheringPolicy policy)
    {
        await using var stun = new LoopbackStunServer(Mapped);
        await using FullIceDatagramPathFactory factory = Factory(stun.Options, policy);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.DoesNotContain(candidates, candidate => candidate.CandidateType == IceCandidateType.ServerReflexive);
        Assert.Empty(stun.RequestSources);
    }

    [Fact]
    public async Task Srflx_GatheringEndsWithinItsTimeoutWhenTheServerNeverAnswers()
    {
        using var silent = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var server = new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{((IPEndPoint)silent.LocalEndPoint!).Port}") };
        await using FullIceDatagramPathFactory factory = Factory(server);

        var clock = Stopwatch.StartNew();
        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(6));
        Assert.Equal(IceCandidateType.Host, Assert.Single(candidates).CandidateType);
    }

    [Fact]
    public async Task Srflx_OneCandidatePerServer_EachMatchedByTransactionId()
    {
        await using var first = new LoopbackStunServer(IPAddress.Parse("203.0.113.7"));
        await using var second = new LoopbackStunServer(IPAddress.Parse("198.51.100.9"));
        await using FullIceDatagramPathFactory factory = Factory([first.Options, second.Options]);

        List<IceCandidate> candidates = await GatherAsync(factory);

        IceCandidate[] srflx = candidates.Where(candidate => candidate.CandidateType == IceCandidateType.ServerReflexive).ToArray();
        Assert.Equal(2, srflx.Length);
        Assert.Contains(srflx, candidate => candidate.EndPoint!.Address.Equals(IPAddress.Parse("203.0.113.7")));
        Assert.Contains(srflx, candidate => candidate.EndPoint!.Address.Equals(IPAddress.Parse("198.51.100.9")));
        Assert.NotEqual(srflx[0].Foundation, srflx[1].Foundation);
    }

    private static FullIceDatagramPathFactory Factory(IceServerOptions server, IceGatheringPolicy policy = IceGatheringPolicy.All) =>
        Factory([server], policy);

    private static FullIceDatagramPathFactory Factory(IceServerOptions[] servers, IceGatheringPolicy policy = IceGatheringPolicy.All) => new(new IceDatagramPathOptions
    {
        Mode = IceMode.Full,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        GatheringPolicy = policy,
        IceServers = servers
    });

    private static async Task<List<IceCandidate>> GatherAsync(FullIceDatagramPathFactory factory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var candidates = new List<IceCandidate>();
        while (await factory.ReadCandidateEventAsync(timeout.Token) is { } candidateEvent &&
            candidateEvent.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
        {
            if (candidateEvent.Kind == IceCandidateEventKind.LocalCandidateDiscovered)
            {
                candidates.Add(candidateEvent.Candidate);
            }
        }

        return candidates;
    }
}

/// <summary>
/// A STUN server on loopback that answers Binding requests with a mapped address it chooses (or the
/// real source address when none is given) and the source port it saw.
/// </summary>
internal sealed class LoopbackStunServer : IAsyncDisposable
{
    private readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource stop = new();
    private readonly IPAddress? mappedAddress;
    private readonly Task serving;
    private int dropRemaining;

    public LoopbackStunServer(IPAddress? mappedAddress, int dropFirst = 0)
    {
        this.mappedAddress = mappedAddress;
        dropRemaining = dropFirst;
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)socket.LocalEndPoint!;
        Options = new IceServerOptions { Uri = new Uri($"stun:127.0.0.1:{EndPoint.Port}") };
        serving = ServeAsync();
    }

    public IPEndPoint EndPoint { get; }

    public IceServerOptions Options { get; }

    /// <summary>Gets the source of every Binding request received, including dropped ones.</summary>
    public ConcurrentQueue<IPEndPoint> RequestSources { get; } = new();

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        socket.Dispose();
        try
        {
            await serving;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        stop.Dispose();
    }

    private async Task ServeAsync()
    {
        byte[] request = new byte[1500];
        byte[] response = new byte[64];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(request, SocketFlags.None, any, stop.Token);
            }
            catch (SocketException) when (!stop.IsCancellationRequested)
            {
                continue;
            }

            var source = (IPEndPoint)received.RemoteEndPoint;
            RequestSources.Enqueue(source);
            if (Interlocked.Decrement(ref dropRemaining) >= 0)
            {
                continue;
            }

            if (StunBindingMessage.TryWriteBindingSuccessResponseForRequest(
                    response,
                    request.AsSpan(0, received.ReceivedBytes),
                    new IPEndPoint(mappedAddress ?? source.Address, source.Port),
                    out int length))
            {
                _ = await socket.SendToAsync(response.AsMemory(0, length), SocketFlags.None, source, stop.Token);
            }
        }
    }
}
