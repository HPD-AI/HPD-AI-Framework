#nullable enable

using System.Net;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// ICE-TCP pairing (RFC 6544, active side) against an in-process ICE-lite peer that listens for ICE over TCP the way a LiveKit
/// server does: a peer offering only <c>tcp passive</c>; UDP preferred when both work; TCP chosen when UDP is blocked; a
/// relay ranked below TCP; a connection the peer hangs up while checking, a refused one, and the selected one lost later
/// (consent is lost); consent kept over TCP; and an ICE restart over a TCP pair.
/// </summary>
public sealed class IceTcpPairingTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly TestMeterFactory meters = new();
    private readonly EventIdLoggerFactory logs = new();
    private readonly IceTcpPairOutcomes outcomes;

    public IceTcpPairingTests()
    {
        outcomes = new IceTcpPairOutcomes(meters);
    }

    public ValueTask DisposeAsync()
    {
        outcomes.Dispose();
        meters.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task APeerOfferingOnlyTcpPassive_IsReachedOverTcp_AndDatagramsFlowBothWays_WithConsentKept()
    {
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("lk");
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options());
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials);
        await ConfigureAsync(factory, peerCredentials, peer.TcpCandidate);

        IDatagramPath path = await factory.ConnectAsync().AsTask().WaitAsync(Timeout);
        await using (path)
        {
            Assert.Equal(peer.TcpEndPoint, path.RemoteEndPoint);
            Assert.Equal(IceCandidatePairTransport.Tcp, factory.SelectedPairTransport);
            IcePassiveTcpPeer.Connection connection = Assert.Single(peer.Connections);
            Assert.Same(connection, peer.Nominated);

            await AssertFlowsAsync(path, peer, connection, sequence: 1);

            // Consent checks go over the connection and the lite peer answers them: still ready past the degraded timeout
            // while the path is read (responses are seen as it is).
            using (var reading = new CancellationTokenSource(TimeSpan.FromSeconds(1.5)))
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => path.ReceiveAsync(new byte[2048], reading.Token).AsTask());
            }

            Assert.Equal(PathState.Ready, path.State);
            await AssertFlowsAsync(path, peer, connection, sequence: 2);
        }

        Assert.Equal([IceTcpPairOutcome.Selected], outcomes.All);
        Assert.Equal(1, logs.Count(5738));
        Assert.Equal(1, logs.Count(5740));
        Assert.Equal(1, logs.Count(5741));
        await peer.Connections[0].EndOfStream.Task.WaitAsync(Timeout);
        Assert.Equal(1, logs.Count(5747));
    }

    [Fact]
    public async Task WhenUdpAndTcpBothWork_UdpIsSelected_AndTcpConnectionsAreClosed()
    {
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("both");
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options());
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials);
        await ConfigureAsync(factory, peerCredentials, peer.TcpCandidate, peer.UdpCandidate);

        IDatagramPath path = await factory.ConnectAsync().AsTask().WaitAsync(Timeout);
        await using (path)
        {
            Assert.Equal(peer.UdpEndPoint, path.RemoteEndPoint);
            Assert.Equal(IceCandidatePairTransport.Udp, factory.SelectedPairTransport);
            Assert.NotNull(peer.NominatedUdp);
            Assert.Null(peer.Nominated);
            foreach (IcePassiveTcpPeer.Connection connection in peer.Connections)
            {
                // RFC 6544 section 8: connections of pairs ICE did not select are closed.
                await connection.EndOfStream.Task.WaitAsync(Timeout);
            }
        }

        Assert.DoesNotContain(IceTcpPairOutcome.Selected, outcomes.All);
    }

    [Fact]
    public async Task WhenUdpIsBlocked_TheTcpPairIsSelected_WithoutWaitingForUdpToTimeOut()
    {
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("blocked");
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(failedAfter: TimeSpan.FromSeconds(8)));
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials, udpSources: _ => false);
        await ConfigureAsync(factory, peerCredentials, peer.UdpCandidate, peer.TcpCandidate);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        IDatagramPath path = await factory.ConnectAsync().AsTask().WaitAsync(Timeout);
        await using (path)
        {
            // The UDP check is still running (4 s pair timeout): nomination waits only the 500 ms grace for it.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"Selection took {clock.Elapsed}.");
            Assert.Equal(IceCandidatePairTransport.Tcp, factory.SelectedPairTransport);
            Assert.Equal(peer.TcpEndPoint, path.RemoteEndPoint);
            await AssertFlowsAsync(path, peer, peer.Nominated!, sequence: 3);
        }
    }

    [Fact]
    public async Task ARelayRanksBelowTcp_WhenDirectUdpIsBlocked()
    {
        await using var turn = new RelayingTurnServer();
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("relay");
        await using var factory = new FullIceDatagramPathFactory(Options(servers: [turn.Options]));
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials, udpSources: source => turn.RelayedEndPoints.Contains(source));
        await WaitForGatheringAsync(factory);
        Assert.Single(factory.Relays);
        await ConfigureAsync(factory, peerCredentials, peer.UdpCandidate, peer.TcpCandidate);

        IDatagramPath path = await factory.ConnectAsync().AsTask().WaitAsync(Timeout);
        await using (path)
        {
            Assert.Equal(IceCandidatePairTransport.Tcp, factory.SelectedPairTransport);
        }
    }

    [Fact]
    public async Task WithoutTcp_TheSameNetworkFallsBackToTheRelay()
    {
        await using var turn = new RelayingTurnServer();
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("norelay");
        await using var factory = new FullIceDatagramPathFactory(Options(servers: [turn.Options]));
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials, udpSources: source => turn.RelayedEndPoints.Contains(source));
        peer.StopListening();
        await WaitForGatheringAsync(factory);
        await ConfigureAsync(factory, peerCredentials, peer.UdpCandidate, peer.TcpCandidate);

        IDatagramPath path = await factory.ConnectAsync().AsTask().WaitAsync(Timeout);
        await using (path)
        {
            Assert.Equal(IceCandidatePairTransport.RelayUdp, factory.SelectedPairTransport);
        }

        Assert.Contains(IceTcpPairOutcome.ConnectFailed, outcomes.All);
        Assert.Equal(1, logs.Count(5739));
    }

    [Fact]
    public async Task APeerThatHangsUpWhileChecking_FailsThePair_AndConnectingFailsOnceCandidatesEnded()
    {
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("hangup");
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(failedAfter: TimeSpan.FromSeconds(10)));
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials) { CloseOnAccept = true };
        await ConfigureAsync(factory, peerCredentials, peer.TcpCandidate);
        await factory.EndRemoteCandidatesAsync();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        InvalidOperationException failed = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.ConnectAsync().AsTask().WaitAsync(Timeout));
        Assert.Contains("Every ICE candidate pair failed", failed.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), $"Failing took {clock.Elapsed}.");
        Assert.Equal([IceTcpPairOutcome.Closed], outcomes.All);
        Assert.Equal(1, logs.Count(5742));
    }

    [Fact]
    public async Task LosingTheSelectedConnection_LosesConsentOnThePair_AtOnce()
    {
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("lost");
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(failedAfter: TimeSpan.FromSeconds(30)));
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials);
        await ConfigureAsync(factory, peerCredentials, peer.TcpCandidate);
        IDatagramPath path = await factory.ConnectAsync().AsTask().WaitAsync(Timeout);
        await using (path)
        {
            Assert.Equal(PathState.Ready, (await path.ReadStateChangeAsync())!.Value.State);

            peer.Nominated!.Close();

            // Far sooner than the 15 s degraded timeout: the closed connection fails the pair as consent loss.
            PathStateChange? change = await path.ReadStateChangeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(PathState.Failed, change!.Value.State);
            Assert.Equal(PathState.Failed, path.State);
            await Task.Delay(100);
            await Assert.ThrowsAsync<InvalidOperationException>(() => path.SendAsync(IceTcpFramingTests.Rtp(9, 20)).AsTask());
            Assert.False((await path.ReceiveAsync(new byte[2048]).AsTask().WaitAsync(Timeout)).HasDatagram);
        }

        await WaitUntilAsync(() => outcomes.All.Contains(IceTcpPairOutcome.Lost));
        Assert.Equal([IceTcpPairOutcome.Selected, IceTcpPairOutcome.Lost], outcomes.All);
        Assert.Equal(1, logs.Count(5743));
        Assert.Contains(await ReadPathEventsAsync(factory), e => e.Kind == IcePathEventKind.Failed);
    }

    [Fact]
    public async Task AnIceRestart_OverATcpPair_SelectsANewConnection_AndHandsOverWhatTheOldOneCarried()
    {
        IceCredentials peerCredentials = IcePassiveTcpPeer.NewCredentials("gen1");
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options());
        await using var peer = new IcePassiveTcpPeer(peerCredentials, factory.LocalCredentials);
        await ConfigureAsync(factory, peerCredentials, peer.TcpCandidate);
        IDatagramPath first = await factory.ConnectAsync().AsTask().WaitAsync(Timeout);
        IcePassiveTcpPeer.Connection old = peer.Nominated!;
        await AssertFlowsAsync(first, peer, old, sequence: 10);

        // Media the old connection carries while the restart runs reaches the consumer through the new path first.
        byte[] inFlight = IceTcpFramingTests.Rtp(11, 40);
        await old.SendAsync(inFlight);
        await Task.Delay(200);

        IceCredentials peerNext = IcePassiveTcpPeer.NewCredentials("gen2");
        IceCredentials localNext = IcePassiveTcpPeer.NewCredentials("localgen2");
        peer.Restart(peerNext, localNext);
        IDatagramPath second = await factory.RestartAsync(new IceRestartRequest
        {
            RemoteCredentials = peerNext,
            RestartId = "gen2",
            LocalCredentials = localNext
        }).AsTask().WaitAsync(Timeout);
        await using (second)
        {
            IcePassiveTcpPeer.Connection next = peer.Nominated!;
            Assert.NotSame(old, next);
            Assert.Equal(2, peer.Connections.Length);
            Assert.Equal(IceCandidatePairTransport.Tcp, factory.SelectedPairTransport);

            byte[] buffer = new byte[2048];
            DatagramReceiveResult handedOver = await second.ReceiveAsync(buffer).AsTask().WaitAsync(Timeout);
            Assert.Equal(inFlight, buffer.AsSpan(0, handedOver.BytesWritten).ToArray());
            await AssertFlowsAsync(second, peer, next, sequence: 12);

            // The old pair's path goes; its connection closes with it.
            await first.DisposeAsync();
            await old.EndOfStream.Task.WaitAsync(Timeout);
            Assert.False(next.EndOfStream.Task.IsCompleted);
        }

        Assert.Equal([IceTcpPairOutcome.Selected, IceTcpPairOutcome.Selected], outcomes.All);
    }

    private IceDatagramPathOptions Options(TimeSpan? failedAfter = null, IceServerOptions[]? servers = null) => new()
    {
        Mode = servers is null ? IceMode.PublicHostFull : IceMode.Full,
        IceServers = servers ?? [],
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        TcpPolicy = IceTcpPolicy.Enabled,
        KeepAliveInterval = TimeSpan.FromMilliseconds(200),
        DegradedTimeout = (failedAfter ?? TimeSpan.FromSeconds(2)) / 2,
        FailedTimeout = failedAfter ?? TimeSpan.FromSeconds(2),
        LoggerFactory = logs,
        MeterFactory = meters
    };

    private static async Task ConfigureAsync(IIceDatagramPathFactory factory, IceCredentials peer, params IceCandidate[] candidates)
    {
        await factory.SetRemoteCredentialsAsync(peer);
        await factory.SetRemoteIceLiteAsync(true);
        foreach (IceCandidate candidate in candidates)
        {
            await factory.AddRemoteCandidateAsync(candidate);
        }
    }

    private static async Task AssertFlowsAsync(IDatagramPath path, IcePassiveTcpPeer peer, IcePassiveTcpPeer.Connection connection, ushort sequence)
    {
        byte[] outbound = IceTcpFramingTests.Rtp(sequence, 160);
        await path.SendAsync(outbound);
        (IcePassiveTcpPeer.Connection? on, byte[] payload) = await peer.ReceiveAsync(Timeout);
        Assert.Same(connection, on);
        Assert.Equal(outbound, payload);

        byte[] inbound = IceTcpFramingTests.Rtp((ushort)(sequence + 1000), 160);
        await connection.SendAsync(inbound);
        byte[] buffer = new byte[2048];
        DatagramReceiveResult received = await path.ReceiveAsync(buffer).AsTask().WaitAsync(Timeout);
        Assert.True(received.HasDatagram);
        Assert.Equal(DatagramProtocolHint.SrtpOrSrtcp, received.Hint);
        Assert.Equal(inbound, buffer.AsSpan(0, received.BytesWritten).ToArray());
    }

    private static async Task WaitForGatheringAsync(IIceDatagramPathFactory factory)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (await factory.ReadCandidateEventAsync(timeout.Token) is { } next && next.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
        {
        }
    }

    private static async Task<List<IcePathEvent>> ReadPathEventsAsync(IIceDatagramPathFactory factory)
    {
        var events = new List<IcePathEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await factory.ReadPathEventAsync(timeout.Token) is { } next)
            {
                events.Add(next);
            }
        }
        catch (OperationCanceledException)
        {
        }

        return events;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(20, deadline.Token);
        }
    }
}
