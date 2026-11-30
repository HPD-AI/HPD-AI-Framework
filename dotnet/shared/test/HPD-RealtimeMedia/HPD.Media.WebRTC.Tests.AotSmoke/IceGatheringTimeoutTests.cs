#nullable enable

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Tests.Shared;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// Candidate gathering against servers that do not answer: host candidates come at once, every server is queried at
/// once within <see cref="IceDatagramPathOptions.GatheringTimeout"/>, and gathering completes with what it found.
/// </summary>
public sealed class IceGatheringTimeoutTests
{
    [Fact]
    public async Task HostCandidate_IsAvailableAtOnce_WhileServersStillHaveNotAnswered()
    {
        using Socket stun = BlackHole();
        using Socket turn = BlackHole();
        await using FullIceDatagramPathFactory factory = Factory(TimeSpan.FromSeconds(5), Stun(stun), Turn(turn));

        var clock = Stopwatch.StartNew();
        IceCandidateEvent? host = await factory.ReadCandidateEventAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        // Handed out on the first read, without waiting for a server (whose budget here is 5 s).
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"The host candidate took {clock.Elapsed}.");
        Assert.Equal(IceCandidateType.Host, host!.Value.Candidate.CandidateType);
    }

    [Fact]
    public async Task UnansweredServers_AreQueriedAtOnce_AndGatheringCompletesWithinTheTimeoutWithTheHostCandidate()
    {
        using Socket stunA = BlackHole();
        using Socket stunB = BlackHole();
        using Socket turnA = BlackHole();
        using Socket turnB = BlackHole();
        TimeSpan budget = TimeSpan.FromSeconds(3);
        await using FullIceDatagramPathFactory factory = Factory(budget, Stun(stunA), Stun(stunB), Turn(turnA), Turn(turnB));

        var clock = Stopwatch.StartNew();
        List<IceCandidate> candidates = await GatherAsync(factory);

        // Four servers, each given the whole budget in turn, would take four budgets (12 s); at once, the phase ends at the
        // budget. The slack above it absorbs scheduling under load and stays far below the serial time.
        Assert.InRange(clock.Elapsed, budget * 0.9, budget + TimeSpan.FromSeconds(3));
        Assert.Equal(IceCandidateType.Host, Assert.Single(candidates).CandidateType);
    }

    [Fact]
    public async Task ReachableStunAndUnreachableTurn_GiveTheServerReflexiveCandidateBeforeTheTimeoutEnds()
    {
        await using var stun = new LoopbackStunServer(IPAddress.Parse("203.0.113.21"));
        using Socket turn = BlackHole();
        TimeSpan budget = TimeSpan.FromSeconds(6);
        await using FullIceDatagramPathFactory factory = Factory(budget, stun.Options, Turn(turn));

        IceCandidateEvent? host = await factory.ReadCandidateEventAsync();
        var clock = Stopwatch.StartNew();
        IceCandidateEvent? srflx = await factory.ReadCandidateEventAsync();
        TimeSpan srflxAfter = clock.Elapsed;
        IceCandidateEvent? complete = await factory.ReadCandidateEventAsync();

        Assert.Equal(IceCandidateType.Host, host!.Value.Candidate.CandidateType);
        Assert.Equal(IceCandidateType.ServerReflexive, srflx!.Value.Candidate.CandidateType);
        Assert.Equal(IPAddress.Parse("203.0.113.21"), srflx.Value.Candidate.EndPoint!.Address);
        Assert.True(srflxAfter < budget / 2, $"The srflx candidate waited {srflxAfter} for the TURN server.");
        Assert.Equal(IceCandidateEventKind.LocalCandidateGatheringComplete, complete!.Value.Kind);
    }

    [Fact]
    public async Task ReachableTurnAndUnreachableStun_GiveTheRelayCandidate()
    {
        await using var turn = new RelayingTurnServer();
        using Socket stun = BlackHole();
        await using FullIceDatagramPathFactory factory = Factory(TimeSpan.FromSeconds(2), Stun(stun), turn.Options);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.Contains(candidates, candidate => candidate.CandidateType == IceCandidateType.Host);
        Assert.Equal(turn.RelayedEndPoints.Single(), Assert.Single(candidates, candidate => candidate.CandidateType == IceCandidateType.Relay).EndPoint);
    }

    [Fact]
    public async Task TwoReachableTurnServers_KeepOneRelay()
    {
        await using var first = new RelayingTurnServer();
        await using var second = new RelayingTurnServer();
        await using FullIceDatagramPathFactory factory = Factory(TimeSpan.FromSeconds(3), first.Options, second.Options);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.Single(candidates, candidate => candidate.CandidateType == IceCandidateType.Relay);
    }

    [Fact]
    public async Task RelayOnlyWithAnUnreachableTurnServer_CompletesWithinTheTimeoutWithNoCandidate()
    {
        using Socket turn = BlackHole();
        await using var factory = new FullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.Full,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            GatheringPolicy = IceGatheringPolicy.RelayOnly,
            GatheringTimeout = TimeSpan.FromSeconds(1.5),
            IceServers = new[] { Turn(turn) }
        });

        var clock = Stopwatch.StartNew();
        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.Empty(candidates);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1.5) * 0.9, TimeSpan.FromSeconds(1.5) + TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Connecting_DoesNotWaitForOrStopGatheringThatIsStillRunning()
    {
        using Socket stun = BlackHole();
        TimeSpan gatheringTimeout = TimeSpan.FromSeconds(2);
        await using FullIceDatagramPathFactory factory = Factory(gatheringTimeout, Stun(stun));
        var clock = Stopwatch.StartNew();
        IceCandidateEvent? host = await factory.ReadCandidateEventAsync();
        Assert.Equal(IceCandidateType.Host, host!.Value.Candidate.CandidateType);

        // Checks start at once (trickle ICE); with no remote side the connect gives up when cancelled, long before
        // gathering's time is out.
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await factory.SetRemoteCredentialsAsync(new IceCredentials { UsernameFragment = "remote", Password = "remote-password-123456" });
        await Assert.ThrowsAnyAsync<Exception>(() => factory.ConnectAsync(connectTimeout.Token).AsTask());
        Assert.True(clock.Elapsed < gatheringTimeout, $"Connecting waited {clock.Elapsed} for gathering.");

        // Gathering went on regardless and completes at its own time.
        IceCandidateEvent? complete = await factory.ReadCandidateEventAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(IceCandidateEventKind.LocalCandidateGatheringComplete, complete!.Value.Kind);
        Assert.InRange(clock.Elapsed, gatheringTimeout * 0.9, gatheringTimeout + TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// Regression: with less than a millisecond left, a transaction waited zero milliseconds (Task.WaitAsync counts whole
    /// milliseconds), so it resent and doubled its retransmission interval in a tight loop until the interval overflowed.
    /// The OverflowException escaped gathering and its completion event was never sent, so readers waited forever.
    /// </summary>
    [Fact]
    public async Task Exchange_WithLessThanAMillisecondLeft_GivesUpWithoutSpinningOrThrowing()
    {
        using Socket server = BlackHole();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var transactions = new IceServerTransactions(client);
        var target = (IPEndPoint)server.LocalEndPoint!;
        int exchanges = 0;
        for (double microseconds = 0; microseconds <= 3000; microseconds += 25)
        {
            byte[] request = new byte[20];
            HPD.Media.Stun.StunBindingMessage.CreateTransactionId(request.AsSpan(8, 12));
            long deadline = Stopwatch.GetTimestamp() + (long)(microseconds * Stopwatch.Frequency / 1_000_000);

            byte[]? response = await transactions.ExchangeAsync(target, request, deadline, CancellationToken.None);

            Assert.Null(response);
            exchanges++;
        }

        // Each exchange sends at most once or twice within 3 ms (the first resend is after 250 ms); the spinning loop sent
        // dozens per exchange before it overflowed.
        int sent = 0;
        byte[] buffer = new byte[64];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (server.Available > 0)
        {
            _ = server.ReceiveFrom(buffer, ref any);
            sent++;
        }

        Assert.True(sent <= exchanges * 2, $"{sent} requests were sent for {exchanges} exchanges.");
    }

    /// <summary>Regression: gathering always completes, however short its budget and whatever its servers do.</summary>
    [Fact]
    public async Task Gathering_AlwaysCompletes_EvenWithABudgetOfAFewMilliseconds()
    {
        using Socket stun = BlackHole();
        using Socket turn = BlackHole();
        var runs = new List<Task>();
        for (int i = 0; i < 64; i++)
        {
            TimeSpan budget = TimeSpan.FromMilliseconds(1 + (i % 8));
            runs.Add(Task.Run(async () =>
            {
                await using FullIceDatagramPathFactory factory = Factory(budget, Stun(stun), Turn(turn));
                List<IceCandidate> candidates = await GatherAsync(factory);
                Assert.Equal(IceCandidateType.Host, Assert.Single(candidates).CandidateType);
            }));
        }

        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void GatheringTimeout_MustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.Full,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            GatheringTimeout = TimeSpan.Zero
        }));
    }

    private static Socket BlackHole()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static IceServerOptions Stun(Socket socket) =>
        new() { Uri = new Uri($"stun:127.0.0.1:{((IPEndPoint)socket.LocalEndPoint!).Port}") };

    private static IceServerOptions Turn(Socket socket) =>
        new() { Uri = new Uri($"turn:127.0.0.1:{((IPEndPoint)socket.LocalEndPoint!).Port}"), Username = "user", Credential = "secret" };

    private static FullIceDatagramPathFactory Factory(TimeSpan gatheringTimeout, params IceServerOptions[] servers) => new(new IceDatagramPathOptions
    {
        Mode = IceMode.Full,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        GatheringTimeout = gatheringTimeout,
        IceServers = servers
    });

    private static async Task<List<IceCandidate>> GatherAsync(FullIceDatagramPathFactory factory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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
