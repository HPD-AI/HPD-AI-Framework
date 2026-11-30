#nullable enable

using System.Net;
using System.Text;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

public sealed class FullIceDatagramPathFactoryTests
{
    [Fact]
    public async Task ReadCandidateEventAsync_GathersHostServerReflexiveRelayAndCompletion()
    {
        await using var turn = new RelayingTurnServer();
        await using var stun = new LoopbackStunServer(IPAddress.Parse("203.0.113.10"));
        await using var factory = new FullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.Full,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            IceServers = new[] { stun.Options, turn.Options }
        });

        IceCandidateEvent? host = await factory.ReadCandidateEventAsync();

        // Both servers are queried at once, so their candidates come in whichever order they answer.
        IceCandidateEvent? first = await factory.ReadCandidateEventAsync();
        IceCandidateEvent? second = await factory.ReadCandidateEventAsync();
        IceCandidateEvent? srflx = first?.Candidate.CandidateType == IceCandidateType.ServerReflexive ? first : second;
        IceCandidateEvent? relay = first?.Candidate.CandidateType == IceCandidateType.Relay ? first : second;
        IceCandidateEvent? complete = await factory.ReadCandidateEventAsync();
        ValueTask<IceCandidateEvent?> pendingEnd = factory.ReadCandidateEventAsync();

        Assert.Equal(IceMode.Full, factory.Mode);
        Assert.NotNull(host);
        Assert.Equal(IceCandidateType.Host, host.Value.Candidate.CandidateType);
        Assert.NotNull(srflx);
        Assert.Equal(IceCandidateType.ServerReflexive, srflx.Value.Candidate.CandidateType);
        Assert.Equal(IPAddress.Parse("203.0.113.10"), srflx.Value.Candidate.EndPoint!.Address);
        Assert.StartsWith("candidate:", srflx.Value.SignalingCandidate.Candidate, StringComparison.Ordinal);
        Assert.NotNull(relay);
        Assert.Equal(IceCandidateType.Relay, relay.Value.Candidate.CandidateType);
        Assert.Equal(turn.RelayedEndPoints.Single(), relay.Value.Candidate.EndPoint);
        Assert.StartsWith("candidate:", relay.Value.SignalingCandidate.Candidate, StringComparison.Ordinal);

        // The related address would reveal the host behind the relay.
        Assert.Contains("raddr 0.0.0.0 rport 0", relay.Value.SignalingCandidate.Candidate, StringComparison.Ordinal);
        Assert.NotNull(complete);
        Assert.Equal(IceCandidateEventKind.LocalCandidateGatheringComplete, complete.Value.Kind);
        Assert.False(pendingEnd.IsCompleted);
        await factory.DisposeAsync();
        IceCandidateEvent? end = await pendingEnd;
        Assert.Null(end);
    }

    [Fact]
    public async Task RelayOnlyPolicy_GathersRelayCandidateWithoutHostOrServerReflexiveCandidates()
    {
        await using var turn = new RelayingTurnServer();
        await using var stun = new LoopbackStunServer(IPAddress.Parse("203.0.113.10"));
        await using var factory = new FullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.Full,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            GatheringPolicy = IceGatheringPolicy.RelayOnly,
            IceServers = new[] { stun.Options, turn.Options }
        });

        IceCandidateEvent? relay = await factory.ReadCandidateEventAsync();
        IceCandidateEvent? complete = await factory.ReadCandidateEventAsync();
        ValueTask<IceCandidateEvent?> pendingEnd = factory.ReadCandidateEventAsync();

        Assert.NotNull(relay);
        Assert.Equal(IceCandidateEventKind.LocalCandidateDiscovered, relay.Value.Kind);
        Assert.Equal(IceCandidateType.Relay, relay.Value.Candidate.CandidateType);
        Assert.Empty(stun.RequestSources);
        Assert.Single(turn.RelayedEndPoints);
        Assert.NotNull(complete);
        Assert.Equal(IceCandidateEventKind.LocalCandidateGatheringComplete, complete.Value.Kind);
        Assert.False(pendingEnd.IsCompleted);
        await factory.DisposeAsync();
        IceCandidateEvent? end = await pendingEnd;
        Assert.Null(end);
    }

    [Fact]
    public async Task IceLiteFactory_ExposesIceLiteModeAndHostGathering()
    {
        await using var factory = new IceLiteDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.IceLite,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0)
        });

        IceCandidateEvent? candidate = await factory.ReadCandidateEventAsync();

        Assert.Equal(IceMode.IceLite, factory.Mode);
        Assert.NotNull(candidate);
        Assert.Equal(IceCandidateType.Host, candidate.Value.Candidate.CandidateType);
    }

    [Fact]
    public async Task RelayOnly_TwoPeersConnectThroughTheRelayAndNeverSeeEachOthersHosts()
    {
        await using var turn = new RelayingTurnServer();
        await using FullIceDatagramPathFactory offerer = RelayOnlyFactory(turn, IceRole.Controlling);
        await using FullIceDatagramPathFactory answerer = RelayOnlyFactory(turn, IceRole.Controlled);
        IceCandidate offererRelay = await ReadRelayCandidateAsync(offerer);
        IceCandidate answererRelay = await ReadRelayCandidateAsync(answerer);
        await offerer.SetRemoteCredentialsAsync(answerer.LocalCredentials);
        await answerer.SetRemoteCredentialsAsync(offerer.LocalCredentials);
        await offerer.AddRemoteCandidateAsync(answererRelay);
        await answerer.AddRemoteCandidateAsync(offererRelay);

        IDatagramPath[] paths = await ConnectBothAsync(offerer, answerer).WaitAsync(TimeSpan.FromSeconds(20));
        await using IDatagramPath offererPath = paths[0];
        await using IDatagramPath answererPath = paths[1];

        // Both sides talk to the TURN server, and the server relays between the relayed addresses.
        Assert.Equal(turn.EndPoint, offererPath.RemoteEndPoint);
        Assert.Equal(turn.EndPoint, answererPath.RemoteEndPoint);
        Assert.Equal("to answerer", await ExchangeAsync(offererPath, answererPath, "to answerer"));
        Assert.Equal("to offerer", await ExchangeAsync(answererPath, offererPath, "to offerer"));

        // Every datagram either relay received came from the other relay, never from a host socket.
        Assert.NotEmpty(turn.PeerSources);
        Assert.All(turn.PeerSources, source => Assert.Contains(source, turn.RelayedEndPoints));
    }

    private static FullIceDatagramPathFactory RelayOnlyFactory(RelayingTurnServer turn, IceRole role) => new(new IceDatagramPathOptions
    {
        Mode = IceMode.Full,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        GatheringPolicy = IceGatheringPolicy.RelayOnly,
        IceServers = new[] { turn.Options },
        Role = role
    });

    private static async Task<IceCandidate> ReadRelayCandidateAsync(FullIceDatagramPathFactory factory)
    {
        IceCandidateEvent? discovered = await factory.ReadCandidateEventAsync();
        Assert.NotNull(discovered);
        Assert.Equal(IceCandidateType.Relay, discovered.Value.Candidate.CandidateType);
        IceCandidateEvent? complete = await factory.ReadCandidateEventAsync();
        Assert.Equal(IceCandidateEventKind.LocalCandidateGatheringComplete, complete!.Value.Kind);
        return discovered.Value.Candidate;
    }

    /// <summary>Connects both sides; whichever finishes first keeps reading so the other's checks are answered.</summary>
    private static async Task<IDatagramPath[]> ConnectBothAsync(FullIceDatagramPathFactory first, FullIceDatagramPathFactory second)
    {
        using var bothConnected = new CancellationTokenSource();
        var serving = new List<Task>();
        async Task<IDatagramPath> ConnectAsync(FullIceDatagramPathFactory factory)
        {
            IDatagramPath path = await factory.ConnectAsync();
            lock (serving)
            {
                serving.Add(ServeAsync(path, bothConnected.Token));
            }

            return path;
        }

        try
        {
            return await Task.WhenAll(ConnectAsync(first), ConnectAsync(second));
        }
        finally
        {
            bothConnected.Cancel();
            Task[] servers;
            lock (serving)
            {
                servers = [.. serving];
            }

            await Task.WhenAll(servers);
        }
    }

    private static async Task ServeAsync(IDatagramPath path, CancellationToken stop)
    {
        byte[] buffer = new byte[2048];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await path.ReceiveAsync(buffer, stop);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<string> ExchangeAsync(IDatagramPath from, IDatagramPath to, string text)
    {
        // An SRTP-looking first byte, so the paths classify it as media rather than STUN.
        byte[] payload = [0x80, .. Encoding.ASCII.GetBytes(text)];
        byte[] buffer = new byte[2048];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<DatagramReceiveResult> received = to.ReceiveAsync(buffer, timeout.Token).AsTask();
        await from.SendAsync(payload, timeout.Token);
        DatagramReceiveResult result = await received;
        Assert.True(result.HasDatagram);
        return Encoding.ASCII.GetString(buffer, 1, result.BytesWritten - 1);
    }
}
