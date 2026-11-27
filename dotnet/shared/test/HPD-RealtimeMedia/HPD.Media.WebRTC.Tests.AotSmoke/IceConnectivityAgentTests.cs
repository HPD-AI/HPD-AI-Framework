#nullable enable

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// End-to-end ICE over loopback: two real agents, or one agent and a raw controlling peer that
/// speaks authenticated STUN the way a browser does.
/// </summary>
public sealed class IceConnectivityAgentTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TwoAgents_ConnectAndExchangeDatagramsBothWays()
    {
        await using var controlling = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlling));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        IceCandidate controllingCandidate = LocalCandidate(controlling);
        IceCandidate controlledCandidate = LocalCandidate(controlled);
        await Introduce(controlling, controlled, controlledCandidate);
        await controlled.AddRemoteCandidateAsync(controllingCandidate);

        (IDatagramPath left, IDatagramPath right) = await ConnectBoth(controlling, controlled);
        await using (left)
        await using (right)
        {
            Assert.Equal(controlledCandidate.EndPoint, left.RemoteEndPoint);
            Assert.Equal(controllingCandidate.EndPoint, right.RemoteEndPoint);
            await AssertDatagramFlows(left, right, [0x80, 0x60, 0x00, 0x01]);
            await AssertDatagramFlows(right, left, [0x80, 0x60, 0x00, 0x02]);
        }
    }

    [Fact]
    public async Task ControlledAgent_LearnsPeerReflexiveCandidateFromAuthenticatedCheck()
    {
        await using var controlling = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlling));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        IceCandidate controllingCandidate = LocalCandidate(controlling);
        IceCandidate controlledCandidate = LocalCandidate(controlled);

        // Only the controlling side learns a candidate, as when a browser's host address is hidden by mDNS.
        await Introduce(controlling, controlled, controlledCandidate);

        (IDatagramPath left, IDatagramPath right) = await ConnectBoth(controlling, controlled);
        await using (left)
        await using (right)
        {
            Assert.Equal(controllingCandidate.EndPoint, right.RemoteEndPoint);
            IceCandidateEvent learned = await ReadCandidateEvent(controlled, IceCandidateEventKind.RemoteCandidateAccepted);
            Assert.Equal(IceCandidateType.PeerReflexive, learned.Candidate.CandidateType);
            Assert.Equal(controllingCandidate.EndPoint, learned.Candidate.EndPoint);
            Assert.Equal(1_862_270_975u, learned.Candidate.Priority);
        }
    }

    [Theory]
    [InlineData(IceRole.Controlling)]
    [InlineData(IceRole.Controlled)]
    public async Task RoleConflict_IsResolvedByTieBreaker(IceRole bothRoles)
    {
        await using var left = new PublicHostFullIceDatagramPathFactory(Options(bothRoles));
        await using var right = new PublicHostFullIceDatagramPathFactory(Options(bothRoles));
        IceCandidate leftCandidate = LocalCandidate(left);
        IceCandidate rightCandidate = LocalCandidate(right);
        await Introduce(left, right, rightCandidate);
        await right.AddRemoteCandidateAsync(leftCandidate);

        (IDatagramPath leftPath, IDatagramPath rightPath) = await ConnectBoth(left, right);
        await using (leftPath)
        await using (rightPath)
        {
            await AssertDatagramFlows(leftPath, rightPath, [0x80, 0x60, 0x00, 0x03]);
        }
    }

    [Fact]
    public async Task IceLiteAgent_AnswersChecksAndSelectsTheNominatedPairWithoutCheckingItself()
    {
        await using var controlling = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlling));
        await using var lite = new IceLiteDatagramPathFactory(Options(IceRole.Controlling, IceMode.IceLite));
        IceCandidate controllingCandidate = LocalCandidate(controlling);
        IceCandidate liteCandidate = await ReadLocalCandidateAsync(lite);
        await controlling.SetRemoteCredentialsAsync(lite.LocalCredentials);
        await lite.SetRemoteCredentialsAsync(controlling.LocalCredentials);
        await controlling.AddRemoteCandidateAsync(liteCandidate);

        Task<IDatagramPath> controllingConnect = controlling.ConnectAsync().AsTask();
        Task<IDatagramPath> liteConnect = lite.ConnectAsync().AsTask();
        IDatagramPath[] paths = await Task.WhenAll(controllingConnect, liteConnect).WaitAsync(TestTimeout);
        await using (paths[0])
        await using (paths[1])
        {
            Assert.Equal(controllingCandidate.EndPoint, paths[1].RemoteEndPoint);
            await AssertDatagramFlows(paths[1], paths[0], [0x80, 0x60, 0x00, 0x04]);
        }

        // The lite agent learned the controlling agent as peer-reflexive and never started a check.
        while (await ReadPathEventOrNull(lite) is { } pathEvent)
        {
            Assert.NotEqual(IcePathEventKind.CheckingStarted, pathEvent.Kind);
        }
    }

    [Fact]
    public async Task TrickledCandidate_JoinsConnectThatIsAlreadyRunning()
    {
        await using var controlling = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlling));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        _ = LocalCandidate(controlling);
        IceCandidate controlledCandidate = LocalCandidate(controlled);
        await controlling.SetRemoteCredentialsAsync(controlled.LocalCredentials);
        await controlled.SetRemoteCredentialsAsync(controlling.LocalCredentials);

        Task<IDatagramPath> controllingConnect = controlling.ConnectAsync().AsTask();
        Task<IDatagramPath> controlledConnect = controlled.ConnectAsync().AsTask();
        await Task.Delay(150);
        Assert.False(controllingConnect.IsCompleted);
        await controlling.AddRemoteCandidateAsync(controlledCandidate);

        IDatagramPath[] paths = await Task.WhenAll(controllingConnect, controlledConnect).WaitAsync(TestTimeout);
        await using (paths[0])
        await using (paths[1])
        {
            Assert.Equal(controlledCandidate.EndPoint, paths[0].RemoteEndPoint);
        }
    }

    [Fact]
    public async Task ControllingAgent_FallsBackPastUnresponsiveHigherPriorityCandidate()
    {
        using var silent = BindLoopbackSocket();
        await using var controlling = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlling));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        _ = LocalCandidate(controlling);
        IceCandidate controlledCandidate = LocalCandidate(controlled);
        await Introduce(controlling, controlled, controlledCandidate);
        await controlling.AddRemoteCandidateAsync(Candidate("silent", (IPEndPoint)silent.LocalEndPoint!, priority: uint.MaxValue - 1));

        (IDatagramPath left, IDatagramPath right) = await ConnectBoth(controlling, controlled);
        await using (left)
        await using (right)
        {
            Assert.Equal(controlledCandidate.EndPoint, left.RemoteEndPoint);
        }
    }

    [Fact]
    public async Task ConnectAsync_FailsAfterFailedTimeoutWhenNothingAnswers()
    {
        using var silent = BindLoopbackSocket();
        var options = new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Role = IceRole.Controlling,
            DegradedTimeout = TimeSpan.FromMilliseconds(200),
            FailedTimeout = TimeSpan.FromMilliseconds(400)
        };
        await using var factory = new PublicHostFullIceDatagramPathFactory(options);
        _ = LocalCandidate(factory);
        await factory.SetRemoteCredentialsAsync(new IceCredentials { UsernameFragment = "silentUfrag", Password = "silentPassword" });
        var silentEndPoint = (IPEndPoint)silent.LocalEndPoint!;
        await factory.AddRemoteCandidateAsync(Candidate("silent", silentEndPoint, priority: 100));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await factory.ConnectAsync());

        IcePathEvent checking = await ReadPathEvent(factory, IcePathEventKind.CheckingStarted);
        Assert.Equal(silentEndPoint, checking.RemoteEndPoint);
        _ = await ReadPathEvent(factory, IcePathEventKind.Failed);

        // The silent peer saw authenticated, fingerprinted checks.
        byte[] buffer = new byte[600];
        SocketReceiveFromResult received = await silent.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
        Assert.True(IceStunMessage.TryParse(buffer.AsSpan(0, received.ReceivedBytes), out IceStunMessageView check));
        Assert.Equal("silentUfrag:" + factory.LocalCredentials.UsernameFragment, check.Username);
        Assert.NotNull(check.IceControlling);
        Assert.True(check.HasFingerprint);
        Assert.True(IceStunMessage.VerifyIntegrity(
            buffer.AsSpan(0, received.ReceivedBytes),
            check,
            IceStunMessage.CreateShortTermKey("silentPassword")));
    }

    [Fact]
    public async Task ConnectAsync_DoesNotAnswerUnauthenticatedOrWronglyKeyedChecks()
    {
        using var attacker = BindLoopbackSocket();
        var options = new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            DegradedTimeout = TimeSpan.FromMilliseconds(400),
            FailedTimeout = TimeSpan.FromMilliseconds(800)
        };
        await using var factory = new PublicHostFullIceDatagramPathFactory(options);
        IceCandidate local = LocalCandidate(factory);
        var remote = new IceCredentials { UsernameFragment = "remoteUfrag", Password = "remotePassword" };
        await factory.SetRemoteCredentialsAsync(remote);
        Task<IDatagramPath> connect = factory.ConnectAsync().AsTask();

        byte[] plain = new byte[StunBindingMessage.HeaderLength];
        Assert.True(StunBindingMessage.TryWriteBindingRequest(plain, new byte[12], out int plainLength));
        _ = await attacker.SendToAsync(plain.AsMemory(0, plainLength), SocketFlags.None, local.EndPoint!);
        byte[] wrongUsername = RawIcePeer.WriteNomination(
            "someoneElse:" + remote.UsernameFragment,
            factory.LocalCredentials.Password);
        _ = await attacker.SendToAsync(wrongUsername, SocketFlags.None, local.EndPoint!);
        byte[] wrongPassword = RawIcePeer.WriteNomination(
            factory.LocalCredentials.UsernameFragment + ":" + remote.UsernameFragment,
            "wrongPassword");
        _ = await attacker.SendToAsync(wrongPassword, SocketFlags.None, local.EndPoint!);

        using var silence = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await attacker.ReceiveFromAsync(new byte[600], SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), silence.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await connect);
    }

    [Fact]
    public async Task ConnectedPath_ReplaysDtlsThatArrivedBeforeSelection()
    {
        using var peerSocket = BindLoopbackSocket();
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        IceCandidate local = LocalCandidate(factory);
        var peerCredentials = new IceCredentials { UsernameFragment = "peerUfrag", Password = "peerPassword" };
        await factory.SetRemoteCredentialsAsync(peerCredentials);
        await factory.AddRemoteCandidateAsync(Candidate("peer", (IPEndPoint)peerSocket.LocalEndPoint!, priority: 100));
        Task<IDatagramPath> connect = factory.ConnectAsync().AsTask();
        byte[] clientHello = [22, 0xFE, 0xFD, 0x00, 0x00, 0x01];
        await Task.Delay(50);
        _ = await peerSocket.SendToAsync(clientHello, SocketFlags.None, local.EndPoint!);

        await using (var peer = new RawIcePeer(peerSocket, peerCredentials, factory.LocalCredentials, local.EndPoint!))
        {
            peer.Start();
            await using IDatagramPath path = await connect.WaitAsync(TestTimeout);
            await peer.StopAsync();

            byte[] buffer = new byte[1500];
            DatagramReceiveResult replayed = await path.ReceiveAsync(buffer).AsTask().WaitAsync(TestTimeout);
            Assert.Equal(DatagramProtocolHint.Dtls, replayed.Hint);
            Assert.Equal(clientHello, buffer.AsSpan(0, replayed.BytesWritten).ToArray());
        }
    }

    [Fact]
    public async Task ConnectedPath_AnswersAuthenticatedChecksAndSurfacesOnlyMedia()
    {
        using var peerSocket = BindLoopbackSocket();
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        IceCandidate local = LocalCandidate(factory);
        var peerCredentials = new IceCredentials { UsernameFragment = "peerUfrag", Password = "peerPassword" };
        await factory.SetRemoteCredentialsAsync(peerCredentials);
        await factory.AddRemoteCandidateAsync(Candidate("peer", (IPEndPoint)peerSocket.LocalEndPoint!, priority: 100));
        await using IDatagramPath path = await ConnectWithRawPeer(factory, peerSocket, peerCredentials, local);

        byte[] media = new byte[1500];
        ValueTask<DatagramReceiveResult> pendingMedia = path.ReceiveAsync(media);
        byte[] plain = new byte[StunBindingMessage.HeaderLength];
        Assert.True(StunBindingMessage.TryWriteBindingRequest(plain, new byte[12], out int plainLength));
        _ = await peerSocket.SendToAsync(plain.AsMemory(0, plainLength), SocketFlags.None, local.EndPoint!);
        byte[] check = RawIcePeer.WriteNomination(
            factory.LocalCredentials.UsernameFragment + ":" + peerCredentials.UsernameFragment,
            factory.LocalCredentials.Password);
        _ = await peerSocket.SendToAsync(check, SocketFlags.None, local.EndPoint!);

        byte[] responseBuffer = new byte[600];
        using var timeout = new CancellationTokenSource(TestTimeout);
        SocketReceiveFromResult response = await peerSocket.ReceiveFromAsync(
            responseBuffer,
            SocketFlags.None,
            new IPEndPoint(IPAddress.Any, 0),
            timeout.Token);
        Assert.True(IceStunMessage.TryParse(responseBuffer.AsSpan(0, response.ReceivedBytes), out IceStunMessageView answer));
        Assert.Equal(IceStunMessageClass.SuccessResponse, answer.Class);
        Assert.Equal(peerSocket.LocalEndPoint, answer.MappedEndPoint);
        Assert.True(IceStunMessage.VerifyIntegrity(
            responseBuffer.AsSpan(0, response.ReceivedBytes),
            answer,
            IceStunMessage.CreateShortTermKey(factory.LocalCredentials.Password)));

        byte[] rtp = [0x80, 0x60, 0x00, 0x05];
        _ = await peerSocket.SendToAsync(rtp, SocketFlags.None, local.EndPoint!);
        DatagramReceiveResult received = await pendingMedia.AsTask().WaitAsync(TestTimeout);
        Assert.Equal(DatagramProtocolHint.SrtpOrSrtcp, received.Hint);
        Assert.Equal(rtp, media.AsSpan(0, received.BytesWritten).ToArray());
    }

    [Fact]
    public async Task ConnectedPath_RejectsReceiveBufferTooSmallForConnectivityChecks()
    {
        using var peerSocket = BindLoopbackSocket();
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        IceCandidate local = LocalCandidate(factory);
        var peerCredentials = new IceCredentials { UsernameFragment = "peerUfrag", Password = "peerPassword" };
        await factory.SetRemoteCredentialsAsync(peerCredentials);
        await factory.AddRemoteCandidateAsync(Candidate("peer", (IPEndPoint)peerSocket.LocalEndPoint!, priority: 100));
        await using IDatagramPath path = await ConnectWithRawPeer(factory, peerSocket, peerCredentials, local);

        await Assert.ThrowsAsync<ArgumentException>(async () => await path.ReceiveAsync(new byte[IceStunMessage.MaxMessageLength - 1]));
    }

    [Fact]
    public async Task ConnectAsync_ChecksRelayCandidateThroughTurnChannelDataAndFramesMedia()
    {
        using var relaySocket = BindLoopbackSocket();
        const ushort ChannelNumber = 0x4006;
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        IceCandidate local = LocalCandidate(factory);
        var peerCredentials = new IceCredentials { UsernameFragment = "relayUfrag", Password = "relayPassword" };
        await factory.SetRemoteCredentialsAsync(peerCredentials);
        await factory.AddRemoteCandidateAsync(new IceCandidate
        {
            Foundation = "relay",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 900,
            EndPoint = (IPEndPoint)relaySocket.LocalEndPoint!,
            CandidateType = IceCandidateType.Relay,
            ExtensionAttributes = new[]
            {
                new IceCandidateAttribute { Name = "turn-channel", Value = ChannelNumber.ToString(CultureInfo.InvariantCulture) }
            }
        });

        await using IDatagramPath path = await ConnectWithRawPeer(factory, relaySocket, peerCredentials, local, ChannelNumber);

        byte[] outbound = [0x80, 0x61, 0x00, 0x06];
        await path.SendAsync(outbound);
        byte[] framed = new byte[64];
        using var timeout = new CancellationTokenSource(TestTimeout);
        SocketReceiveFromResult sent = await relaySocket.ReceiveFromAsync(framed, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
        Assert.Equal(TurnChannelDataStatus.Success, TurnChannelDataMessage.TryParse(framed.AsSpan(0, sent.ReceivedBytes), out TurnChannelDataView view));
        Assert.Equal(ChannelNumber, view.ChannelNumber);
        Assert.True(view.Payload.SequenceEqual(outbound));

        byte[] inbound = [0x80, 0x61, 0x00, 0x07];
        byte[] inboundFrame = new byte[32];
        Assert.Equal(TurnChannelDataStatus.Success, TurnChannelDataMessage.TryWrite(ChannelNumber, inbound, inboundFrame, out int inboundLength));
        _ = await relaySocket.SendToAsync(inboundFrame.AsMemory(0, inboundLength), SocketFlags.None, local.EndPoint!);
        byte[] buffer = new byte[1500];
        DatagramReceiveResult received = await path.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(inbound, buffer.AsSpan(0, received.BytesWritten).ToArray());
        Assert.Equal(DatagramProtocolHint.SrtpOrSrtcp, received.Hint);
    }

    [Fact]
    public async Task Consent_KeepsPathReadyWhileBothAgentsAnswer()
    {
        await using var controlling = new PublicHostFullIceDatagramPathFactory(ConsentOptions(IceRole.Controlling, degraded: StableConsentDegraded));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(ConsentOptions(IceRole.Controlled, degraded: StableConsentDegraded));
        _ = LocalCandidate(controlling);
        IceCandidate controlledCandidate = LocalCandidate(controlled);
        await Introduce(controlling, controlled, controlledCandidate);
        (IDatagramPath left, IDatagramPath right) = await ConnectBoth(controlling, controlled);
        await using (left)
        await using (right)
        {
            using var reading = new CancellationTokenSource();
            Task leftReader = ReadUntilCompleted(left, reading.Token);
            Task rightReader = ReadUntilCompleted(right, reading.Token);

            // Several degraded timeouts pass; signed consent checks and responses keep both paths fresh.
            await Task.Delay(StableConsentDegraded * 3);

            Assert.Equal(PathState.Ready, left.State);
            Assert.Equal(PathState.Ready, right.State);
            await reading.CancelAsync();
            await Task.WhenAll(leftReader, rightReader);
            Assert.Equal(PathState.Ready, (await left.ReadStateChangeAsync())!.Value.State);
            using var noMoreChanges = new CancellationTokenSource();
            ValueTask<PathStateChange?> next = left.ReadStateChangeAsync(noMoreChanges.Token);
            Assert.False(next.IsCompleted);
            await noMoreChanges.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await next);
        }
    }

    [Fact]
    public async Task Consent_DegradesRecoversThenFailsAndStopsSending()
    {
        using var peerSocket = BindLoopbackSocket();
        await using var factory = new PublicHostFullIceDatagramPathFactory(ConsentOptions(IceRole.Controlled));
        IceCandidate local = LocalCandidate(factory);
        var peerCredentials = new IceCredentials { UsernameFragment = "peerUfrag", Password = "peerPassword" };
        await factory.SetRemoteCredentialsAsync(peerCredentials);
        await factory.AddRemoteCandidateAsync(Candidate("peer", (IPEndPoint)peerSocket.LocalEndPoint!, priority: 100));
        Task<IDatagramPath> connect = factory.ConnectAsync().AsTask();
        await using var peer = new RawIcePeer(peerSocket, peerCredentials, factory.LocalCredentials, local.EndPoint!);
        peer.Start();
        await using IDatagramPath path = await connect.WaitAsync(TestTimeout);
        using var reading = new CancellationTokenSource();
        Task<DatagramReceiveResult> reader = ReadUntilCompleted(path, reading.Token);
        Assert.Equal(PathState.Ready, (await path.ReadStateChangeAsync())!.Value.State);

        peer.Answering = false;
        Assert.Equal(PathState.Degraded, await ReadStateChange(path));
        Assert.Equal(PathState.Degraded, path.State);

        peer.Answering = true;
        Assert.Equal(PathState.Ready, await ReadStateChange(path));

        await peer.StopAsync();
        Assert.Equal(PathState.Degraded, await ReadStateChange(path));
        Assert.Equal(PathState.Failed, await ReadStateChange(path));

        DatagramReceiveResult final = await reader.WaitAsync(TestTimeout);
        Assert.False(final.HasDatagram);
        Assert.False((await path.ReceiveAsync(new byte[1500])).HasDatagram);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await path.SendAsync(new byte[] { 0x80, 0x60, 0x00, 0x09 }));
        _ = await ReadPathEvent(factory, IcePathEventKind.Degraded);
        _ = await ReadPathEvent(factory, IcePathEventKind.Failed);
    }

    [Fact]
    public async Task Consent_IceLitePathIsRefreshedByPeerChecksAndFailsWhenTheyStop()
    {
        using var peerSocket = BindLoopbackSocket();
        await using var lite = new IceLiteDatagramPathFactory(ConsentOptions(IceRole.Controlled, IceMode.IceLite, StableConsentDegraded));
        IceCandidate local = await ReadLocalCandidateAsync(lite);
        var peerCredentials = new IceCredentials { UsernameFragment = "peerUfrag", Password = "peerPassword" };
        await lite.SetRemoteCredentialsAsync(peerCredentials);
        Task<IDatagramPath> connect = lite.ConnectAsync().AsTask();
        await using var peer = new RawIcePeer(peerSocket, peerCredentials, lite.LocalCredentials, local.EndPoint!);
        peer.Start();
        await using IDatagramPath path = await connect.WaitAsync(TestTimeout);
        using var reading = new CancellationTokenSource();
        Task<DatagramReceiveResult> reader = ReadUntilCompleted(path, reading.Token);

        // The lite path never sends consent checks; the peer's checks keep it fresh.
        await Task.Delay(StableConsentDegraded * 3);
        Assert.Equal(PathState.Ready, path.State);

        await peer.StopAsync();
        Assert.Equal(PathState.Ready, (await path.ReadStateChangeAsync())!.Value.State);
        Assert.Equal(PathState.Degraded, await ReadStateChange(path));
        Assert.Equal(PathState.Failed, await ReadStateChange(path));
        Assert.False((await reader.WaitAsync(TestTimeout)).HasDatagram);
    }

    [Fact]
    public async Task Dispose_ReportsClosedAndCompletesStateChanges()
    {
        await using var controlling = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlling));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        _ = LocalCandidate(controlling);
        IceCandidate controlledCandidate = LocalCandidate(controlled);
        await Introduce(controlling, controlled, controlledCandidate);
        (IDatagramPath left, IDatagramPath right) = await ConnectBoth(controlling, controlled);
        await right.DisposeAsync();

        await left.DisposeAsync();

        Assert.Equal(PathState.Closed, left.State);
        Assert.Equal(PathState.Ready, (await left.ReadStateChangeAsync())!.Value.State);
        Assert.Equal(PathState.Closed, (await left.ReadStateChangeAsync())!.Value.State);
        Assert.Null(await left.ReadStateChangeAsync());
    }

    [Fact]
    public async Task RestartAsync_RotatesLocalCredentialsEmitsRestartEventsAndReconnects()
    {
        await using var controlling = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlling));
        await using var controlled = new PublicHostFullIceDatagramPathFactory(Options(IceRole.Controlled));
        _ = LocalCandidate(controlling);
        IceCandidate controlledCandidate = LocalCandidate(controlled);
        await Introduce(controlling, controlled, controlledCandidate);
        (IDatagramPath first, IDatagramPath firstPeer) = await ConnectBoth(controlling, controlled);
        await first.DisposeAsync();
        await firstPeer.DisposeAsync();
        IceCredentials originalCredentials = controlling.LocalCredentials;
        DrainPathEvents(controlling);

        // Both sides restart; the controlled side learns the controlling side's new credentials.
        Task<IDatagramPath> restart = controlling.RestartAsync(new IceRestartRequest
        {
            RemoteCredentials = controlled.LocalCredentials,
            RestartId = "restart-1"
        }).AsTask();
        await controlled.SetRemoteCredentialsAsync(controlling.LocalCredentials);
        Task<IDatagramPath> reconnect = controlled.ConnectAsync().AsTask();
        IDatagramPath[] paths = await Task.WhenAll(restart, reconnect).WaitAsync(TestTimeout);
        await using (paths[0])
        await using (paths[1])
        {
            Assert.NotEqual(originalCredentials.UsernameFragment, controlling.LocalCredentials.UsernameFragment);
            Assert.NotEqual(originalCredentials.Password, controlling.LocalCredentials.Password);
            Assert.Equal(controlledCandidate.EndPoint, paths[0].RemoteEndPoint);
            IcePathEvent started = await ReadPathEvent(controlling, IcePathEventKind.RestartStarted);
            Assert.Equal("restart-1", started.RestartId);
            IcePathEvent completed = await ReadPathEvent(controlling, IcePathEventKind.RestartCompleted);
            Assert.Equal("restart-1", completed.RestartId);
            _ = await ReadPathEvent(controlling, IcePathEventKind.Ready);
            await AssertDatagramFlows(paths[0], paths[1], [0x80, 0x60, 0x00, 0x08]);
        }
    }

    private static readonly TimeSpan ConsentDegraded = TimeSpan.FromMilliseconds(300);

    // Tests that assert a path stays Ready use a wider window so a loaded machine cannot stall
    // the loop past it; tests that wait for Degraded and Failed keep the short window.
    private static readonly TimeSpan StableConsentDegraded = TimeSpan.FromMilliseconds(750);

    private static IceDatagramPathOptions ConsentOptions(
        IceRole role,
        IceMode mode = IceMode.PublicHostFull,
        TimeSpan? degraded = null)
    {
        TimeSpan degradedTimeout = degraded ?? ConsentDegraded;
        return new IceDatagramPathOptions
        {
            Mode = mode,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Role = role,
            KeepAliveInterval = TimeSpan.FromMilliseconds(50),
            DegradedTimeout = degradedTimeout,
            FailedTimeout = degradedTimeout * 2
        };
    }

    private static async Task<DatagramReceiveResult> ReadUntilCompleted(IDatagramPath path, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1500];
        try
        {
            while (true)
            {
                DatagramReceiveResult result = await path.ReceiveAsync(buffer, cancellationToken);
                if (!result.HasDatagram)
                {
                    return result;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return default;
        }
    }

    private static async Task<PathState> ReadStateChange(IDatagramPath path)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        PathStateChange? change = await path.ReadStateChangeAsync(timeout.Token);
        Assert.NotNull(change);
        return change.Value.State;
    }

    private static async Task<IDatagramPath> ConnectWithRawPeer(
        PublicHostFullIceDatagramPathFactory factory,
        Socket peerSocket,
        IceCredentials peerCredentials,
        IceCandidate local,
        ushort? channel = null)
    {
        Task<IDatagramPath> connect = factory.ConnectAsync().AsTask();
        await using var peer = new RawIcePeer(peerSocket, peerCredentials, factory.LocalCredentials, local.EndPoint!, channel);
        peer.Start();
        IDatagramPath path = await connect.WaitAsync(TestTimeout);
        await peer.StopAsync();
        return path;
    }

    private static async Task<(IDatagramPath Controlling, IDatagramPath Controlled)> ConnectBoth(
        IIceDatagramPathFactory controlling,
        IIceDatagramPathFactory controlled)
    {
        Task<IDatagramPath> left = controlling.ConnectAsync().AsTask();
        Task<IDatagramPath> right = controlled.ConnectAsync().AsTask();
        IDatagramPath[] paths = await Task.WhenAll(left, right).WaitAsync(TestTimeout);
        return (paths[0], paths[1]);
    }

    private static async Task Introduce(
        PublicHostFullIceDatagramPathFactory controlling,
        PublicHostFullIceDatagramPathFactory controlled,
        IceCandidate controlledCandidate)
    {
        await controlling.SetRemoteCredentialsAsync(controlled.LocalCredentials);
        await controlled.SetRemoteCredentialsAsync(controlling.LocalCredentials);
        await controlling.AddRemoteCandidateAsync(controlledCandidate);
    }

    private static async Task AssertDatagramFlows(IDatagramPath sender, IDatagramPath receiver, byte[] payload)
    {
        byte[] buffer = new byte[1500];
        ValueTask<DatagramReceiveResult> pending = receiver.ReceiveAsync(buffer);
        await sender.SendAsync(payload);
        DatagramReceiveResult received = await pending.AsTask().WaitAsync(TestTimeout);
        Assert.True(received.HasDatagram);
        Assert.Equal(payload, buffer.AsSpan(0, received.BytesWritten).ToArray());
    }

    private static IceDatagramPathOptions Options(IceRole role, IceMode mode = IceMode.PublicHostFull)
    {
        return new IceDatagramPathOptions
        {
            Mode = mode,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Role = role
        };
    }

    private static IceCandidate LocalCandidate(PublicHostFullIceDatagramPathFactory factory)
    {
        Assert.True(factory.TryReadCandidateEvent(out IceCandidateEvent candidateEvent));
        Assert.Equal(IceCandidateEventKind.LocalCandidateDiscovered, candidateEvent.Kind);
        Assert.True(factory.TryReadCandidateEvent(out _));
        return candidateEvent.Candidate;
    }

    private static async Task<IceCandidate> ReadLocalCandidateAsync(IIceDatagramPathFactory factory)
    {
        IceCandidateEvent candidateEvent = await ReadCandidateEvent(factory, IceCandidateEventKind.LocalCandidateDiscovered);
        _ = await ReadCandidateEvent(factory, IceCandidateEventKind.LocalCandidateGatheringComplete);
        return candidateEvent.Candidate;
    }

    private static async Task<IceCandidateEvent> ReadCandidateEvent(IIceDatagramPathFactory factory, IceCandidateEventKind kind)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (true)
        {
            IceCandidateEvent? candidateEvent = await factory.ReadCandidateEventAsync(timeout.Token);
            Assert.NotNull(candidateEvent);
            if (candidateEvent.Value.Kind == kind)
            {
                return candidateEvent.Value;
            }
        }
    }

    private static async Task<IcePathEvent> ReadPathEvent(IIceDatagramPathFactory factory, IcePathEventKind kind)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (true)
        {
            IcePathEvent? pathEvent = await factory.ReadPathEventAsync(timeout.Token);
            Assert.NotNull(pathEvent);
            if (pathEvent.Value.Kind == kind)
            {
                return pathEvent.Value;
            }
        }
    }

    private static async Task<IcePathEvent?> ReadPathEventOrNull(IIceDatagramPathFactory factory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        try
        {
            return await factory.ReadPathEventAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static void DrainPathEvents(PublicHostFullIceDatagramPathFactory factory)
    {
        while (ReadPathEventOrNull(factory).GetAwaiter().GetResult() is not null)
        {
        }
    }

    private static IceCandidate Candidate(string foundation, IPEndPoint endPoint, uint priority)
    {
        return new IceCandidate
        {
            Foundation = foundation,
            ComponentId = 1,
            Transport = "UDP",
            Priority = priority,
            EndPoint = endPoint,
            CandidateType = IceCandidateType.Host
        };
    }

    private static Socket BindLoopbackSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    /// <summary>
    /// A controlling ICE peer over a raw socket, shaped like a browser: it answers authenticated
    /// checks and keeps sending USE-CANDIDATE checks until stopped.
    /// </summary>
    private sealed class RawIcePeer(
        Socket socket,
        IceCredentials local,
        IceCredentials remote,
        IPEndPoint target,
        ushort? channel = null) : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private Task? loop;

        /// <summary>Gets or sets a value indicating whether the peer answers checks; it keeps sending its own either way.</summary>
        public volatile bool Answering = true;

        public static byte[] WriteNomination(string username, string password)
        {
            byte[] buffer = new byte[IceStunMessage.MaxMessageLength];
            Assert.True(IceStunMessage.TryWriteBindingRequest(
                buffer,
                StunTransactionId.CreateRandom(),
                new IceBindingRequest
                {
                    Username = username,
                    Priority = 1_000,
                    Role = IceRole.Controlling,
                    TieBreaker = ulong.MaxValue,
                    UseCandidate = true
                },
                IceStunMessage.CreateShortTermKey(password),
                out int length));
            return buffer[..length];
        }

        public void Start()
        {
            loop = Task.Run(() => RunAsync(stop.Token));
        }

        public async Task StopAsync()
        {
            await stop.CancelAsync();
            if (loop is not null)
            {
                await loop;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            stop.Dispose();
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            byte[] localKey = IceStunMessage.CreateShortTermKey(local.Password);
            string inboundUsername = local.UsernameFragment + ":" + remote.UsernameFragment;
            string outboundUsername = remote.UsernameFragment + ":" + local.UsernameFragment;
            byte[] buffer = new byte[2048];
            byte[] response = new byte[IceStunMessage.MaxMessageLength];
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await SendAsync(WriteNomination(outboundUsername, remote.Password), target, cancellationToken);
                    using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    window.CancelAfter(TimeSpan.FromMilliseconds(50));
                    while (true)
                    {
                        SocketReceiveFromResult result = await socket.ReceiveFromAsync(
                            buffer,
                            SocketFlags.None,
                            new IPEndPoint(IPAddress.Any, 0),
                            window.Token);
                        ReadOnlyMemory<byte> datagram = buffer.AsMemory(0, result.ReceivedBytes);
                        if (channel is not null)
                        {
                            if (TurnChannelDataMessage.TryParse(datagram.Span, out TurnChannelDataView view) != TurnChannelDataStatus.Success)
                            {
                                continue;
                            }

                            datagram = datagram.Slice(4, view.Payload.Length);
                        }

                        if (Answering &&
                            IceStunMessage.TryParse(datagram.Span, out IceStunMessageView message) &&
                            message.Class == IceStunMessageClass.Request &&
                            message.Username == inboundUsername &&
                            IceStunMessage.VerifyIntegrity(datagram.Span, message, localKey) &&
                            IceStunMessage.TryWriteBindingSuccessResponse(
                                response,
                                message.TransactionId,
                                (IPEndPoint)result.RemoteEndPoint,
                                localKey,
                                out int responseLength))
                        {
                            await SendAsync(response[..responseLength], (IPEndPoint)result.RemoteEndPoint, cancellationToken);
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task SendAsync(byte[] payload, IPEndPoint destination, CancellationToken cancellationToken)
        {
            if (channel is not { } channelNumber)
            {
                _ = await socket.SendToAsync(payload, SocketFlags.None, destination, cancellationToken);
                return;
            }

            byte[] framed = new byte[TurnChannelDataMessage.GetEncodedLength(payload.Length)];
            Assert.Equal(TurnChannelDataStatus.Success, TurnChannelDataMessage.TryWrite(channelNumber, payload, framed, out int length));
            _ = await socket.SendToAsync(framed.AsMemory(0, length), SocketFlags.None, destination, cancellationToken);
        }
    }
}
