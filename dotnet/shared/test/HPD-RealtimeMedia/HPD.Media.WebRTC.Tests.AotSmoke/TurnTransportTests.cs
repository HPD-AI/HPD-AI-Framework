#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using HPD.Media.Stun;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// TURN with TCP and TLS between client and server (RFC 5766 section 2.1), against an in-process server: framing,
/// allocation lifecycle, TLS validation, connection loss, gathering by transport preference, and relay-only calls.
/// </summary>
public sealed class TurnTransportTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void Framing_DelimitsStunAndPaddedChannelData()
    {
        byte[] stun = new byte[StunMessage.HeaderLength];
        stun[3] = 8;
        Assert.Equal(TurnStreamFrameStatus.Success, TurnStreamFraming.TryGetFrameLength(stun, out int stunLength));
        Assert.Equal(28, stunLength);

        byte[] channelData = [0x40, 0x01, 0x00, 0x05];
        Assert.Equal(TurnStreamFrameStatus.Success, TurnStreamFraming.TryGetFrameLength(channelData, out int channelDataLength));
        Assert.Equal(12, channelDataLength);

        Assert.Equal(TurnStreamFrameStatus.NeedMoreData, TurnStreamFraming.TryGetFrameLength([0x40, 0x01, 0x00], out _));
        Assert.Equal(TurnStreamFrameStatus.InvalidFrame, TurnStreamFraming.TryGetFrameLength([0x80, 0x00, 0x00, 0x04], out _));
        Assert.Equal(TurnStreamFrameStatus.InvalidFrame, TurnStreamFraming.TryGetFrameLength([0x00, 0x01, 0x00, 0x05], out _));
        Assert.Equal(TurnStreamFrameStatus.Success, TurnStreamFraming.TryGetFrameLength([0x7F, 0xFF, 0x00, 0x00], out int emptyLength));
        Assert.Equal(4, emptyLength);
    }

    [Theory]
    [InlineData(IceServerTransport.Tcp)]
    [InlineData(IceServerTransport.Tls)]
    public async Task Allocation_OverAStream_RelaysBothWaysRefreshesAndDeletes(IceServerTransport transport)
    {
        await using var turn = new RelayingTurnServer(streams: true);
        IceServerOptions server = transport == IceServerTransport.Tcp ? turn.TcpOptions : turn.TlsOptions;
        await using TurnRelayAllocation allocation = await AllocateAsync(server);

        Assert.Equal(transport, allocation.Transport);
        Assert.Equal(TimeSpan.FromSeconds(600), allocation.Lifetime);
        Assert.Equal(turn.RelayedEndPoints.Single(), allocation.RelayedEndPoint);
        Assert.Contains(allocation.Candidate.ExtensionAttributes.ToArray(), attribute =>
            attribute.Name == "relay-protocol" && attribute.Value == (transport == IceServerTransport.Tcp ? "tcp" : "tls"));
        if (transport == IceServerTransport.Tls)
        {
            // SNI carries the URL's host.
            Assert.Equal("localhost", Assert.Single(turn.TlsServerNames));
        }

        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var peerEndPoint = (IPEndPoint)peer.LocalEndPoint!;
        await using IDatagramPath? path = await allocation.OpenChannelDataPathAsync(0x4001, peerEndPoint).AsTask().WaitAsync(TestTimeout);
        Assert.NotNull(path);

        // An odd length, so the ChannelData needs padding on the stream both ways.
        await path.SendAsync(Encoding.ASCII.GetBytes("to-peer"));
        byte[] buffer = new byte[2048];
        SocketReceiveFromResult atPeer = await peer.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0)).WaitAsync(TestTimeout);
        Assert.Equal("to-peer", Encoding.ASCII.GetString(buffer, 0, atPeer.ReceivedBytes));
        Assert.Equal(allocation.RelayedEndPoint, (IPEndPoint)atPeer.RemoteEndPoint);

        using var reading = new CancellationTokenSource();
        var fromPeer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task reader = ReadFirstAsync(path, fromPeer, reading.Token);
        await peer.SendToAsync(Encoding.ASCII.GetBytes("from-peer"), SocketFlags.None, allocation.RelayedEndPoint);
        Assert.Equal("from-peer", await fromPeer.Task.WaitAsync(TestTimeout));

        // While the path is read, control responses arrive through it.
        Assert.True(await allocation.RefreshAsync(TimeSpan.FromSeconds(300)).AsTask().WaitAsync(TestTimeout));
        Assert.True(await allocation.BindChannelAsync(0x4001, peerEndPoint).AsTask().WaitAsync(TestTimeout));
        Assert.True(await allocation.CreatePermissionAsync(peerEndPoint).AsTask().WaitAsync(TestTimeout));
        reading.Cancel();
        await reader;
        await path.DisposeAsync();

        await allocation.DisposeAsync();
        Assert.Equal(1, turn.Deletes);
        Assert.Equal(0, turn.AllocationCount);
    }

    [Fact]
    public async Task Allocation_OverTls_RejectsAnUntrustedCertificate()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        IceServerOptions untrusted = new()
        {
            Uri = turn.TlsOptions.Uri,
            Username = RelayingTurnServer.Username,
            Credential = RelayingTurnServer.Password
        };

        await Assert.ThrowsAsync<AuthenticationException>(() => TurnRelayAllocation
            .AllocateAsync(untrusted, new IPEndPoint(IPAddress.Loopback, 0))
            .AsTask()
            .WaitAsync(TestTimeout));
        Assert.Equal(0, turn.AllocationCount);
    }

    [Fact]
    public async Task Allocation_OverTcp_WithAWrongPasswordIsRefused()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        IceServerOptions wrong = new() { Uri = turn.TcpOptions.Uri, Username = RelayingTurnServer.Username, Credential = "wrong" };

        TurnRelayAllocation? allocation = await TurnRelayAllocation
            .AllocateAsync(wrong, new IPEndPoint(IPAddress.Loopback, 0), refreshPolicy: new TurnRefreshPolicy { Enabled = false })
            .AsTask()
            .WaitAsync(TestTimeout);

        Assert.Null(allocation);
    }

    [Theory]
    [InlineData(IceServerTransport.Tcp)]
    [InlineData(IceServerTransport.Tls)]
    public async Task Allocation_ConnectionLoss_EndsTheAllocationAndItsPath(IceServerTransport transport)
    {
        await using var turn = new RelayingTurnServer(streams: true);
        await using TurnRelayAllocation allocation = await AllocateAsync(transport == IceServerTransport.Tcp ? turn.TcpOptions : turn.TlsOptions);
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using IDatagramPath? path = await allocation.OpenChannelDataPathAsync(0x4002, (IPEndPoint)peer.LocalEndPoint!).AsTask().WaitAsync(TestTimeout);
        Assert.NotNull(path);
        Task<DatagramReceiveResult> receiving = path.ReceiveAsync(new byte[2048]).AsTask();

        turn.DropStreamConnections();

        TurnAllocationEvent? lost = await ReadEventAsync(allocation, TurnAllocationEventKind.ConnectionLost);
        Assert.NotNull(lost);
        Assert.True(allocation.IsExpired);
        Assert.False((await receiving.WaitAsync(TestTimeout)).HasDatagram);
        Assert.Equal(PathState.Failed, path.State);
        Assert.False(await allocation.CreatePermissionAsync((IPEndPoint)peer.LocalEndPoint!).AsTask().WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task Gathering_QueriesUdpTcpAndTlsTogether_AndPrefersUdpOverTcpOverTls()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        await using FullIceDatagramPathFactory factory = Factory(IceRole.Controlling, policy: IceGatheringPolicy.All, turn.TlsOptions, turn.TcpOptions, turn.Options);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Gathering took {clock.Elapsed}.");
        IceCandidate[] relays = [.. candidates.Where(candidate => candidate.CandidateType == IceCandidateType.Relay)];
        Assert.Equal(3, relays.Length);
        IceCandidate udp = RelayOf(relays, "udp");
        IceCandidate tcp = RelayOf(relays, "tcp");
        IceCandidate tls = RelayOf(relays, "tls");
        Assert.True(udp.Priority > tcp.Priority, $"UDP {udp.Priority} must outrank TCP {tcp.Priority}.");
        Assert.True(tcp.Priority > tls.Priority, $"TCP {tcp.Priority} must outrank TLS {tls.Priority}.");
        Assert.Equal(0u, udp.Priority >> 24);
        Assert.Equal(3, new HashSet<string>(relays.Select(relay => relay.Foundation)).Count);
        Assert.All(relays, relay => Assert.Equal("UDP", relay.Transport));
    }

    [Fact]
    public async Task Gathering_KeepsOneRelayPerTransport()
    {
        await using var first = new RelayingTurnServer(streams: true);
        await using var second = new RelayingTurnServer(streams: true);
        await using FullIceDatagramPathFactory factory = Factory(IceRole.Controlling, IceGatheringPolicy.All, first.TcpOptions, second.TcpOptions);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.Single(candidates, candidate => candidate.CandidateType == IceCandidateType.Relay);
        await AssertEventuallyAsync(() => first.AllocationCount + second.AllocationCount == 1);
    }

    [Theory]
    [InlineData(IceServerTransport.Tcp)]
    [InlineData(IceServerTransport.Tls)]
    public async Task RelayOnly_PeersConnectThroughAStreamRelayAndNeverSeeEachOthersHosts(IceServerTransport transport)
    {
        await using var turn = new RelayingTurnServer(streams: true);
        IceServerOptions server = transport == IceServerTransport.Tcp ? turn.TcpOptions : turn.TlsOptions;
        await using FullIceDatagramPathFactory offerer = Factory(IceRole.Controlling, IceGatheringPolicy.RelayOnly, server);
        await using FullIceDatagramPathFactory answerer = Factory(IceRole.Controlled, IceGatheringPolicy.RelayOnly, server);

        (IDatagramPath offererPath, IDatagramPath answererPath) = await ConnectAsync(offerer, answerer);
        await using (offererPath)
        await using (answererPath)
        {
            IPEndPoint serverEndPoint = transport == IceServerTransport.Tcp ? turn.TcpEndPoint : turn.TlsEndPoint;
            Assert.Equal(serverEndPoint, offererPath.RemoteEndPoint);
            Assert.Equal(serverEndPoint, answererPath.RemoteEndPoint);
            Assert.Equal("to answerer", await ExchangeAsync(offererPath, answererPath, "to answerer"));
            Assert.Equal("to offerer", await ExchangeAsync(answererPath, offererPath, "to offerer"));
            Assert.NotEmpty(turn.PeerSources);
            Assert.All(turn.PeerSources, source => Assert.Contains(source, turn.RelayedEndPoints));
        }
    }

    /// <summary>
    /// An ICE restart while a pair through a TCP relay is in use: the new agent reads the relay's connection and hands the
    /// old path what is its own, and the new pair works through the same relay.
    /// </summary>
    [Fact]
    public async Task RelayOnly_RestartOverATcpRelay_ReconnectsThroughTheSameConnection()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        await using FullIceDatagramPathFactory offerer = Factory(IceRole.Controlling, IceGatheringPolicy.RelayOnly, turn.TcpOptions);
        await using FullIceDatagramPathFactory answerer = Factory(IceRole.Controlled, IceGatheringPolicy.RelayOnly, turn.TcpOptions);
        (IDatagramPath firstOfferer, IDatagramPath firstAnswerer) = await ConnectAsync(offerer, answerer);
        await using (firstOfferer)
        await using (firstAnswerer)
        {
            Assert.Equal("before restart", await ExchangeAsync(firstOfferer, firstAnswerer, "before restart"));

            Task<IDatagramPath> restart = offerer.RestartAsync(new IceRestartRequest
            {
                RemoteCredentials = answerer.LocalCredentials,
                RestartId = "tcp-restart"
            }).AsTask();
            await answerer.SetRemoteCredentialsAsync(offerer.LocalCredentials);
            Task<IDatagramPath> reconnect = answerer.ConnectAsync().AsTask();
            IDatagramPath[] paths = await IcePeers.BothAsync(restart, reconnect).WaitAsync(TimeSpan.FromSeconds(30));
            await using (paths[0])
            await using (paths[1])
            {
                Assert.Equal(turn.TcpEndPoint, paths[0].RemoteEndPoint);
                Assert.Equal("after restart", await ExchangeAsync(paths[0], paths[1], "after restart"));
                Assert.Equal("and back", await ExchangeAsync(paths[1], paths[0], "and back"));
                Assert.Equal(2, turn.StreamConnectionCount);
            }
        }
    }

    [Fact]
    public async Task RelayOnly_WithEveryTransport_SelectsTheUdpRelay()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        IceServerOptions[] servers = [turn.TlsOptions, turn.TcpOptions, turn.Options];
        await using FullIceDatagramPathFactory offerer = Factory(IceRole.Controlling, IceGatheringPolicy.RelayOnly, servers);
        await using FullIceDatagramPathFactory answerer = Factory(IceRole.Controlled, IceGatheringPolicy.RelayOnly, servers);

        (IDatagramPath offererPath, IDatagramPath answererPath) = await ConnectAsync(offerer, answerer);
        await using (offererPath)
        await using (answererPath)
        {
            Assert.Equal(turn.EndPoint, offererPath.RemoteEndPoint);
            Assert.Equal("over udp", await ExchangeAsync(offererPath, answererPath, "over udp"));

            // The TCP and TLS relays no pair uses are still read, so their refreshes are answered.
            TurnRelayAllocation[] unused = [.. offerer.Relays.Where(relay => relay.Transport != IceServerTransport.Udp)];
            Assert.Equal(2, unused.Length);
            foreach (TurnRelayAllocation relay in unused)
            {
                Assert.True(await relay.RefreshAsync(TimeSpan.FromSeconds(600)).AsTask().WaitAsync(TestTimeout));
            }
        }
    }

    [Fact]
    public async Task RelayOnly_WhenTheOnlyRelaysConnectionIsLost_TheCandidateIsRemovedLoggedAndThePathFails()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        var logs = new CapturingLoggerFactory();
        await using FullIceDatagramPathFactory offerer = Factory(IceRole.Controlling, IceGatheringPolicy.RelayOnly, [turn.TcpOptions], logs);
        await using FullIceDatagramPathFactory answerer = Factory(IceRole.Controlled, IceGatheringPolicy.RelayOnly, turn.TlsOptions);

        (IDatagramPath offererPath, IDatagramPath answererPath) = await ConnectAsync(offerer, answerer);
        await using (offererPath)
        await using (answererPath)
        {
            Task<DatagramReceiveResult> receiving = offererPath.ReceiveAsync(new byte[2048]).AsTask();
            turn.DropStreamConnections();

            IceCandidateEvent removed = await ReadCandidateEventAsync(offerer, IceCandidateEventKind.LocalCandidateRemoved);
            Assert.Equal(IceCandidateType.Relay, removed.Candidate.CandidateType);
            Assert.False(string.IsNullOrEmpty(removed.Message));
            IcePathEvent failed = await ReadPathEventAsync(offerer, IcePathEventKind.Failed);
            Assert.Contains("relay", failed.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.False((await receiving.WaitAsync(TestTimeout)).HasDatagram);
            await AssertEventuallyAsync(() => logs.Entries.Any(entry => entry.EventId == 5704));
            LogEntry entry = logs.Entries.First(entry => entry.EventId == 5704);
            Assert.Contains($"turn:127.0.0.1:{turn.TcpEndPoint.Port}?transport=tcp", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(RelayingTurnServer.Password, entry.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Gathering_LogsStreamAllocationsAndFailures_WithoutCredentials()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        int closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        IceServerOptions refusedConnection = new()
        {
            Uri = new Uri($"turn:127.0.0.1:{closedPort}?transport=tcp"),
            Username = RelayingTurnServer.Username,
            Credential = RelayingTurnServer.Password
        };
        IceServerOptions untrusted = new()
        {
            Uri = turn.TlsOptions.Uri,
            Username = RelayingTurnServer.Username,
            Credential = RelayingTurnServer.Password
        };
        var logs = new CapturingLoggerFactory();
        await using FullIceDatagramPathFactory factory = Factory(IceRole.Controlling, IceGatheringPolicy.All, [turn.TcpOptions, refusedConnection, untrusted], logs);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.Single(candidates, candidate => candidate.CandidateType == IceCandidateType.Relay);
        Assert.Contains(logs.Entries, entry => entry.EventId == 5700 && entry.Level == LogLevel.Debug);
        Assert.Contains(logs.Entries, entry => entry.EventId == 5701 && entry.Message.Contains($":{closedPort}?transport=tcp", StringComparison.Ordinal));
        Assert.Contains(logs.Entries, entry => entry.EventId == 5702 && entry.Message.Contains($"turns:localhost:{turn.TlsEndPoint.Port}", StringComparison.Ordinal));
        Assert.All(logs.Entries, entry => Assert.DoesNotContain(RelayingTurnServer.Password, entry.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gathering_LogsARefusedStreamAllocation()
    {
        await using var turn = new RelayingTurnServer(streams: true);
        IceServerOptions wrong = new() { Uri = turn.TcpOptions.Uri, Username = RelayingTurnServer.Username, Credential = "wrong" };
        var logs = new CapturingLoggerFactory();
        await using FullIceDatagramPathFactory factory = Factory(IceRole.Controlling, IceGatheringPolicy.All, [wrong], logs);

        List<IceCandidate> candidates = await GatherAsync(factory);

        Assert.DoesNotContain(candidates, candidate => candidate.CandidateType == IceCandidateType.Relay);
        Assert.Contains(logs.Entries, entry => entry.EventId == 5703);
    }

    /// <summary>Relay-only pairs only relay candidates: with no relay, a direct check from a peer that found the host anyway goes unanswered.</summary>
    [Fact]
    public async Task RelayOnly_WithoutARelay_NeverAnswersOrPairsDirectly()
    {
        int port;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            port = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        await using var hidden = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, port),
            GatheringPolicy = IceGatheringPolicy.RelayOnly,
            Role = IceRole.Controlled,
            DegradedTimeout = TimeSpan.FromSeconds(1),
            FailedTimeout = TimeSpan.FromSeconds(2)
        });
        await using var prober = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Role = IceRole.Controlling,
            DegradedTimeout = TimeSpan.FromSeconds(1),
            FailedTimeout = TimeSpan.FromSeconds(2)
        });
        Assert.DoesNotContain(await GatherAsync(hidden), candidate => candidate.CandidateType == IceCandidateType.Host);
        await hidden.SetRemoteCredentialsAsync(prober.LocalCredentials);
        await prober.SetRemoteCredentialsAsync(hidden.LocalCredentials);
        await prober.AddRemoteCandidateAsync(new IceCandidate
        {
            Foundation = "1",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 2_130_706_431,
            EndPoint = new IPEndPoint(IPAddress.Loopback, port),
            CandidateType = IceCandidateType.Host
        });

        Task<IDatagramPath> hiddenConnect = hidden.ConnectAsync().AsTask();
        Task<IDatagramPath> proberConnect = prober.ConnectAsync().AsTask();

        await Assert.ThrowsAsync<InvalidOperationException>(() => proberConnect.WaitAsync(TestTimeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => hiddenConnect.WaitAsync(TestTimeout));
        Assert.DoesNotContain(await DrainPathEventsAsync(prober), pathEvent => pathEvent.Kind == IcePathEventKind.CandidatePairSucceeded);
    }

    private static async Task<List<IcePathEvent>> DrainPathEventsAsync(IIceDatagramPathFactory factory)
    {
        var events = new List<IcePathEvent>();
        while (true)
        {
            using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            try
            {
                if (await factory.ReadPathEventAsync(quiet.Token) is not { } pathEvent)
                {
                    return events;
                }

                events.Add(pathEvent);
            }
            catch (OperationCanceledException)
            {
                return events;
            }
        }
    }

    internal static async Task<List<IceCandidate>> GatherAsync(IIceDatagramPathFactory factory)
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

    private static IceCandidate RelayOf(IceCandidate[] relays, string protocol) =>
        Assert.Single(relays, relay => relay.ExtensionAttributes.ToArray().Any(attribute => attribute.Name == "relay-protocol" && attribute.Value == protocol));

    private static FullIceDatagramPathFactory Factory(IceRole role, IceGatheringPolicy policy, params IceServerOptions[] servers) =>
        Factory(role, policy, servers, loggerFactory: null);

    private static FullIceDatagramPathFactory Factory(IceRole role, IceGatheringPolicy policy, IceServerOptions[] servers, ILoggerFactory? loggerFactory) => new(new IceDatagramPathOptions
    {
        Mode = IceMode.Full,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        GatheringPolicy = policy,
        GatheringTimeout = TimeSpan.FromSeconds(5),
        IceServers = servers,
        Role = role,
        LoggerFactory = loggerFactory
    });

    private static async Task<TurnRelayAllocation> AllocateAsync(IceServerOptions server)
    {
        TurnRelayAllocation? allocation = await TurnRelayAllocation
            .AllocateAsync(server, new IPEndPoint(IPAddress.Loopback, 0), refreshPolicy: new TurnRefreshPolicy { Enabled = false })
            .AsTask()
            .WaitAsync(TestTimeout);
        Assert.NotNull(allocation);
        return allocation;
    }

    private static async Task<(IDatagramPath Offerer, IDatagramPath Answerer)> ConnectAsync(FullIceDatagramPathFactory offerer, FullIceDatagramPathFactory answerer)
    {
        List<IceCandidate> offererCandidates = await GatherAsync(offerer);
        List<IceCandidate> answererCandidates = await GatherAsync(answerer);
        Assert.NotEmpty(offererCandidates);
        Assert.NotEmpty(answererCandidates);
        await offerer.SetRemoteCredentialsAsync(answerer.LocalCredentials);
        await answerer.SetRemoteCredentialsAsync(offerer.LocalCredentials);
        foreach (IceCandidate candidate in answererCandidates)
        {
            await offerer.AddRemoteCandidateAsync(candidate);
        }

        foreach (IceCandidate candidate in offererCandidates)
        {
            await answerer.AddRemoteCandidateAsync(candidate);
        }

        IDatagramPath[] paths = await IcePeers.ConnectBothAsync(offerer, answerer).WaitAsync(TimeSpan.FromSeconds(30));
        return (paths[0], paths[1]);
    }

    private static async Task<string> ExchangeAsync(IDatagramPath from, IDatagramPath to, string text)
    {
        // An SRTP-looking first byte, so the paths classify it as media rather than STUN.
        byte[] payload = [0x80, .. Encoding.ASCII.GetBytes(text)];
        byte[] buffer = new byte[2048];
        using var timeout = new CancellationTokenSource(TestTimeout);
        Task<DatagramReceiveResult> received = to.ReceiveAsync(buffer, timeout.Token).AsTask();
        await from.SendAsync(payload, timeout.Token);
        DatagramReceiveResult result = await received;
        Assert.True(result.HasDatagram);
        return Encoding.ASCII.GetString(buffer, 1, result.BytesWritten - 1);
    }

    private static async Task ReadFirstAsync(IDatagramPath path, TaskCompletionSource<string> first, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                DatagramReceiveResult result = await path.ReceiveAsync(buffer, cancellationToken);
                if (!result.HasDatagram)
                {
                    return;
                }

                first.TrySetResult(Encoding.ASCII.GetString(buffer, 0, result.BytesWritten));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<TurnAllocationEvent?> ReadEventAsync(TurnRelayAllocation allocation, TurnAllocationEventKind kind)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (await allocation.ReadEventAsync(timeout.Token) is { } allocationEvent)
        {
            if (allocationEvent.Kind == kind)
            {
                return allocationEvent;
            }
        }

        return null;
    }

    private static async Task<IceCandidateEvent> ReadCandidateEventAsync(IIceDatagramPathFactory factory, IceCandidateEventKind kind)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (await factory.ReadCandidateEventAsync(timeout.Token) is { } candidateEvent)
        {
            if (candidateEvent.Kind == kind)
            {
                return candidateEvent;
            }
        }

        throw new InvalidOperationException($"No {kind} event.");
    }

    private static async Task<IcePathEvent> ReadPathEventAsync(IIceDatagramPathFactory factory, IcePathEventKind kind)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (await factory.ReadPathEventAsync(timeout.Token) is { } pathEvent)
        {
            if (pathEvent.Kind == kind)
            {
                return pathEvent;
            }
        }

        throw new InvalidOperationException($"No {kind} path event.");
    }

    private static async Task AssertEventuallyAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TestTimeout, "The condition did not become true in time.");
            await Task.Delay(20);
        }
    }
}

/// <summary>Connects two ICE factories; whichever finishes first keeps reading so the other's checks are answered.</summary>
internal static class IcePeers
{
    public static Task<IDatagramPath[]> ConnectBothAsync(IIceDatagramPathFactory first, IIceDatagramPathFactory second) =>
        BothAsync(first.ConnectAsync().AsTask(), second.ConnectAsync().AsTask());

    /// <summary>Waits for two sides that are connecting to each other.</summary>
    public static async Task<IDatagramPath[]> BothAsync(Task<IDatagramPath> first, Task<IDatagramPath> second)
    {
        using var bothConnected = new CancellationTokenSource();
        var serving = new List<Task>();
        async Task<IDatagramPath> ServedAsync(Task<IDatagramPath> connecting)
        {
            IDatagramPath path = await connecting;
            lock (serving)
            {
                serving.Add(ServeAsync(path, bothConnected.Token));
            }

            return path;
        }

        try
        {
            return await Task.WhenAll(ServedAsync(first), ServedAsync(second));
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
}

internal sealed record LogEntry(string Category, LogLevel Level, int EventId, string Message);

/// <summary>Captures every log entry, for asserting event ids and that no secret is written.</summary>
internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<LogEntry> entries = new();

    public LogEntry[] Entries => [.. entries];

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, entries);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            entries.Enqueue(new LogEntry(category, logLevel, eventId.Id, formatter(state, exception)));
        }
    }
}
