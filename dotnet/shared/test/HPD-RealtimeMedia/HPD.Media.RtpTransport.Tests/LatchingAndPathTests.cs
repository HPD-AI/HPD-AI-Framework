#nullable enable

using System.Net;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>Symmetric-RTP latching, the media timeout, and moving the transport to a new path (design section 3.7).</summary>
public sealed class LatchingAndPathTests
{
    private static readonly IPEndPoint Signaled = new(IPAddress.Parse("192.0.2.10"), 4000);
    private static readonly IPEndPoint Natted = new(IPAddress.Parse("198.51.100.7"), 5000);
    private static readonly IPEndPoint Other = new(IPAddress.Parse("203.0.113.9"), 6000);
    private const long Frequency = TimeSpan.TicksPerSecond;

    private static RtpLatch Plain(RtpLatchingMode mode, IPEndPoint? rtp = null, IPEndPoint? rtcp = null, bool keyed = false, bool separateRtcp = false) =>
        new(new RtpLatchingOptions { Mode = mode }, keyed, separateRtcp, Frequency, rtp ?? Signaled, rtcp);

    private static RtpLatchVerdict Observe(RtpLatch latch, IPEndPoint source, ushort seq, long seconds, bool valid = true, uint ssrc = 7) =>
        latch.OnRtp(source, valid, ssrc, seq, seconds * Frequency, out _, out _);

    [Fact]
    public void Off_AcceptsEverythingAndNeverMoves()
    {
        RtpLatch latch = new(null, keyed: true, separateRtcp: false, Frequency, Signaled, null);

        Assert.False(latch.Enabled);
        Assert.Equal(RtpLatchVerdict.Accept, Observe(latch, Natted, 1, 0));
        Assert.Equal(Signaled, latch.RtpRemote);
    }

    [Fact]
    public void Keyed_OneAuthenticatedPacket_LatchesTheNewAddress()
    {
        RtpLatch latch = Plain(RtpLatchingMode.Follow, keyed: true);

        RtpLatchVerdict verdict = latch.OnRtp(Natted, valid: true, 7, 1, 0, out RtpRemoteChange? change, out _);

        Assert.Equal(RtpLatchVerdict.Accept, verdict);
        Assert.Equal(new RtpRemoteChange(Signaled, Natted, IsRtcp: false, RtpRemoteChangeReason.InitialLatch), change);
        Assert.Equal(Natted, latch.RtpRemote);
        Assert.Equal(1, latch.RemoteSwitches);
    }

    [Fact]
    public void Plain_NeedsTwoInSequencePackets_BeforeItLatches()
    {
        RtpLatch latch = Plain(RtpLatchingMode.Follow);

        latch.OnRtp(Natted, true, 7, 10, 0, out RtpRemoteChange? first, out _);
        latch.OnRtp(Natted, true, 7, 12, 0, out RtpRemoteChange? skipped, out _);       // not in sequence: the run restarts
        latch.OnRtp(Natted, true, 7, 13, 0, out RtpRemoteChange? second, out _);

        Assert.Null(first);
        Assert.Null(skipped);
        Assert.NotNull(second);
        Assert.Equal(Natted, latch.RtpRemote);
    }

    [Fact]
    public void InitialMode_LocksAfterTheFirstLatch_AndDropsOtherAddresses()
    {
        RtpLatch latch = Plain(RtpLatchingMode.Initial, keyed: true);
        Observe(latch, Natted, 1, 0);

        Assert.Equal(RtpLatchVerdict.Drop, Observe(latch, Other, 2, 5));
        Assert.Equal(Natted, latch.RtpRemote);
        Assert.Equal(2, latch.PacketsFromUnexpectedSource);      // the first packet of the new address, and the other one
    }

    [Fact]
    public void FollowMode_SwitchesOnlyAfterTheProbation_WhenTheCurrentRemoteIsSilent_AndNotTooOften()
    {
        RtpLatch latch = Plain(RtpLatchingMode.Follow, keyed: true);
        Observe(latch, Natted, 1, 0);

        // While the current remote is live (a valid packet within 1 s), a new address never takes over.
        for (ushort i = 2; i < 30; i++)
        {
            Observe(latch, Natted, i, 0);
            Assert.Equal(RtpLatchVerdict.Accept, Observe(latch, Other, (ushort)(100 + i), 0));
        }

        Assert.Equal(Natted, latch.RtpRemote);

        // Silent for more than the live window and the minimum switch interval: ten valid packets of the same SSRC switch.
        RtpRemoteChange? change = null;
        for (ushort i = 0; i < 10; i++)
        {
            latch.OnRtp(Other, true, 7, (ushort)(200 + i), 10 * Frequency, out RtpRemoteChange? step, out _);
            change ??= step;
        }

        Assert.NotNull(change);
        Assert.Equal(RtpRemoteChangeReason.Switch, change!.Value.Reason);
        Assert.Equal(Other, latch.RtpRemote);
    }

    [Fact]
    public void FollowMode_DropsAnotherSsrcFromAnotherAddress_WhileLatched()
    {
        RtpLatch latch = Plain(RtpLatchingMode.Follow, keyed: true);
        Observe(latch, Natted, 1, 0);

        Assert.Equal(RtpLatchVerdict.Drop, Observe(latch, Other, 1, 1, ssrc: 99));
    }

    [Fact]
    public void AnInvalidPacketFromAnotherAddress_IsDropped_AndNeverLatches()
    {
        RtpLatch latch = Plain(RtpLatchingMode.Follow, keyed: true);

        Assert.Equal(RtpLatchVerdict.Drop, Observe(latch, Natted, 1, 0, valid: false));
        Assert.Equal(Signaled, latch.RtpRemote);
    }

    [Fact]
    public void TheSeparateRtcpPath_LatchesOnItsOwn_AfterThreeValidPackets()
    {
        var rtcpSignaled = new IPEndPoint(Signaled.Address, 4001);
        RtpLatch latch = Plain(RtpLatchingMode.Follow, rtcp: rtcpSignaled, separateRtcp: true);
        RtpRemoteChange? change = null;

        for (int i = 0; i < 3; i++)
        {
            latch.OnRtcp(Natted, valid: true, 0, out change);
        }

        Assert.Equal(RtpRemoteChangeReason.InitialLatch, change!.Value.Reason);
        Assert.True(change.Value.IsRtcp);
        Assert.Equal(Natted, latch.RtcpRemote);
    }

    [Fact]
    public void RtcpFollowsRtp_ToThePortPlusOne_WhenNoRtcpWasHeardYet()
    {
        var rtcpSignaled = new IPEndPoint(Signaled.Address, 4001);
        RtpLatch latch = Plain(RtpLatchingMode.Follow, rtcp: rtcpSignaled, keyed: true, separateRtcp: true);

        latch.OnRtp(Natted, true, 7, 1, 0, out _, out RtpRemoteChange? rtcpChange);

        Assert.Equal(RtpRemoteChangeReason.RtcpFollowsRtp, rtcpChange!.Value.Reason);
        Assert.Equal(new IPEndPoint(Natted.Address, Natted.Port + 1), latch.RtcpRemote);
    }

    [Fact]
    public void Normalize_TreatsAnUnspecifiedAddressOrPortZeroAsAHold()
    {
        Assert.Null(RtpLatch.Normalize(new IPEndPoint(IPAddress.Any, 4000)));
        Assert.Null(RtpLatch.Normalize(new IPEndPoint(IPAddress.IPv6Any, 4000)));
        Assert.Null(RtpLatch.Normalize(new IPEndPoint(IPAddress.Loopback, 0)));
        Assert.Null(RtpLatch.Normalize(null));
        Assert.Equal(Signaled, RtpLatch.Normalize(Signaled));
        Assert.True(RtpLatch.Same(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 4000), new IPEndPoint(IPAddress.Parse("192.0.2.10").MapToIPv6(), 4000)));
    }

    [Fact]
    public async Task Transport_LatchesOntoTheSourceOfTheFirstAuthenticatedPacket_AndReportsTheChange()
    {
        (_, RtpKeying right) = Keys.Pair();
        (RtpKeying left, _) = Keys.Pair();
        var path = new LatchingFakePath();
        var changes = new List<RtpRemoteChange>();
        await using TransportKit kit = TransportKit.Create(
            right,
            path: path,
            ssrc: Wire.PeerSsrc,
            configure: o => o with { Latching = new RtpLatchingOptions(), RemoteChanged = changes.Add });
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver, peerSsrc: Wire.LocalSsrc));
        byte[] datagram = KeyingTestsAccess.Protect(left, Wire.LocalSsrc, 1);

        kit.Process(datagram, source: Natted);

        Assert.Equal(Natted, kit.Transport.RemoteEndPoint);
        Assert.Equal([Natted], path.Remotes.Where(static r => r is not null).TakeLast(1));
        RtpRemoteChange change = Assert.Single(changes);
        Assert.Equal(RtpRemoteChangeReason.InitialLatch, change.Reason);
        Assert.Equal(1, kit.Transport.Statistics.RemoteSwitches);
        Assert.Equal(1, kit.Receiver.Statistics.PacketsReceived);
    }

    [Fact]
    public async Task UpdateRemote_SetsTheSignaledRemote_RestartsLatching_AndReportsTheChange()
    {
        var path = new LatchingFakePath();
        var changes = new List<RtpRemoteChange>();
        await using TransportKit kit = TransportKit.Create(path: path, configure: o => o with { Latching = new RtpLatchingOptions(), RemoteChanged = changes.Add });

        Assert.True(kit.Transport.UpdateRemote(Signaled, null));
        Assert.Equal(Signaled, path.CurrentRemoteEndPoint);
        Assert.Equal(Signaled, kit.Transport.RemoteEndPoint);
        Assert.Equal(RtpRemoteChangeReason.Signaled, changes.Last().Reason);

        // A hold (c=0.0.0.0) suspends sending.
        Assert.True(kit.Transport.UpdateRemote(new IPEndPoint(IPAddress.Any, 0), null));
        Assert.Null(path.CurrentRemoteEndPoint);
        Assert.Null(kit.Transport.RemoteEndPoint);
        Assert.Null(changes.Last().New);
    }

    [Fact]
    public async Task UpdateRemote_ReturnsFalse_WhenThePathCannotLatch_OrTheTransportIsDisposed()
    {
        await using TransportKit plain = TransportKit.Create();
        Assert.False(plain.Transport.UpdateRemote(Signaled, null));

        TransportKit latching = TransportKit.Create(path: new LatchingFakePath(), configure: o => o with { Latching = new RtpLatchingOptions() });
        await latching.DisposeAsync();
        Assert.False(latching.Transport.UpdateRemote(Signaled, null));
    }

    [Fact]
    public void Latching_NeedsALatchingPath()
    {
        Assert.Throws<ArgumentException>(() => RtpTransport.Create(new RtpTransportOptions { Path = new FakePath(), Latching = new RtpLatchingOptions() }));
        Assert.Throws<ArgumentException>(() => RtpTransport.Create(new RtpTransportOptions
        {
            Path = new LatchingFakePath(),
            RtcpPath = new FakePath(),
            Latching = new RtpLatchingOptions()
        }));
        Assert.Throws<ArgumentException>(() => RtpTransport.Create(new RtpTransportOptions { Path = new FakePath(), RtcpPath = new FakePath(), ReadPath = false }));
        var shared = new FakePath();
        Assert.Throws<ArgumentException>(() => RtpTransport.Create(new RtpTransportOptions { Path = shared, RtcpPath = shared }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RtpTransport.Create(new RtpTransportOptions { Path = new LatchingFakePath(), Latching = new RtpLatchingOptions { SwitchProbationPackets = 0 } }));
    }

    // Inactivity --------------------------------------------------------------------------------------------

    [Fact]
    public async Task MediaTimeout_FiresAfterTheInitialTimeout_WhenNoRtpArrives_OnceOnly()
    {
        var alerts = new List<RtpTransportAlert>();
        await using TransportKit kit = TransportKit.Create(configure: o => o with { Inactivity = new RtpInactivityOptions(), Alert = alerts.Add });

        kit.Time.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(alerts);
        kit.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal([RtpTransportAlert.MediaTimeout], alerts);
        kit.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.Single(alerts);
    }

    [Fact]
    public async Task MediaTimeout_UsesTheShorterOngoingTimeout_OnceMediaHasFlowed_AndRtpResetsIt()
    {
        var alerts = new List<RtpTransportAlert>();
        await using TransportKit kit = TransportKit.Create(configure: o => o with { Inactivity = new RtpInactivityOptions(), Alert = alerts.Add });
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 960));

        kit.Time.Advance(TimeSpan.FromSeconds(14));
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 2, 1920));
        kit.Time.Advance(TimeSpan.FromSeconds(14));
        Assert.Empty(alerts);
        kit.Time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal([RtpTransportAlert.MediaTimeout], alerts);

        // Media resumes: the condition clears, and a later silence is reported again.
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 3, 2880));
        kit.Time.Advance(TimeSpan.FromSeconds(16));
        Assert.Equal(2, alerts.Count);
    }

    [Fact]
    public async Task MediaTimeout_IsSuspendedWhileNoReceiverReceives_AndRestartsWhenItDoes()
    {
        var alerts = new List<RtpTransportAlert>();
        await using TransportKit kit = TransportKit.Create(configure: o => o with { Inactivity = new RtpInactivityOptions(), Alert = alerts.Add });
        kit.Transport.Apply(new RtpTransportParameters
        {
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, CanReceive = false, Codecs = [Codecs.Opus()] }]
        });

        kit.Time.Advance(TimeSpan.FromSeconds(120));
        Assert.Empty(alerts);

        kit.Transport.Apply(new RtpTransportParameters
        {
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, CanReceive = true, Codecs = [Codecs.Opus()] }]
        });
        kit.Time.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(alerts);
        kit.Time.Advance(TimeSpan.FromSeconds(8));

        Assert.Equal([RtpTransportAlert.MediaTimeout], alerts);
    }

    [Fact]
    public async Task UpdateRemote_RestartsTheMediaTimeoutAtItsInitialLength()
    {
        var alerts = new List<RtpTransportAlert>();
        await using TransportKit kit = TransportKit.Create(
            path: new LatchingFakePath(),
            configure: o => o with { Inactivity = new RtpInactivityOptions(), Latching = new RtpLatchingOptions(), Alert = alerts.Add });
        kit.Process(Wire.Rtp(Wire.PeerSsrc, 1, 960));
        kit.Time.Advance(TimeSpan.FromSeconds(14));

        kit.Transport.UpdateRemote(Signaled, null);
        kit.Time.Advance(TimeSpan.FromSeconds(20));

        Assert.Empty(alerts);
        kit.Time.Advance(TimeSpan.FromSeconds(12));
        Assert.Single(alerts);
    }

    [Fact]
    public async Task MediaTimeout_StartsWhenKeysExist_NotBefore()
    {
        var alerts = new List<RtpTransportAlert>();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        (RtpKeying left, _) = Keys.Pair();
        await using RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = new FakePath(),
            ReadPath = false,
            TimeProvider = time,
            Inactivity = new RtpInactivityOptions(),
            Alert = alerts.Add
        });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        transport.Apply(new RtpTransportParameters { Receivers = [new RtpReceiverParameters { Receiver = receiver, Codecs = [Codecs.Opus()] }] });

        time.Advance(TimeSpan.FromSeconds(100));
        Assert.Empty(alerts);
        await transport.UpdateKeyingAsync(left);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(alerts);
        time.Advance(TimeSpan.FromSeconds(8));

        Assert.Single(alerts);
    }

    // Paths -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ReadPath_TheTransportReadsTheRtpPath_IgnoresDtls_AndReadsTheRtcpPath()
    {
        var path = new FakePath();
        var rtcp = new FakePath();
        await using TransportKit kit = TransportKit.Create(path: path, configure: o => o with { ReadPath = true, RtcpPath = rtcp });
        kit.Transport.Apply(TransportKit.Parameters(kit.Sender, kit.Receiver) with { RtcpMux = false });

        path.Inject(new byte[] { 22, 254, 253, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });           // a DTLS record (RFC 7983): not the transport's
        path.Inject(Wire.Rtp(Wire.PeerSsrc, 1, 960));
        rtcp.Inject(Wire.Join(Wire.ReceiverReport(Wire.PeerSsrc, Wire.Block(Wire.LocalSsrc, highest: 5150))));
        await SendPathTests.WaitUntilAsync(() => kit.Receiver.Statistics.PacketsReceived == 1 && kit.Sender.GetStatistics(0).RemoteReport is not null);

        Assert.Equal(5150u, kit.Sender.GetStatistics(0).RemoteReport!.Value.ExtendedHighestSequenceNumberReceived);
        Assert.Equal(1, kit.Transport.Statistics.ReceivedRtpPackets);
    }

    [Fact]
    public async Task ReplacePath_MovesSending_AndReadingToTheNewPath_AndDisposesTheOldOne()
    {
        var oldPath = new FakePath();
        var newPath = new FakePath();
        await using TransportKit kit = TransportKit.Create(path: oldPath, configure: o => o with { ReadPath = true });
        await kit.SendAsync(0);
        await oldPath.WaitForSentAsync(1);

        bool moved = await kit.Transport.ReplacePathAsync(_ => ValueTask.FromResult<IDatagramPath>(newPath));
        await kit.SendAsync(960);
        await newPath.WaitForSentAsync(1);
        newPath.Inject(Wire.Rtp(Wire.PeerSsrc, 1, 960));
        await SendPathTests.WaitUntilAsync(() => kit.Receiver.Statistics.PacketsReceived == 1);

        Assert.True(moved);
        Assert.True(oldPath.Disposed);
        Assert.Same(newPath, kit.Transport.Path);
        Assert.Equal(1, oldPath.SentCount);
        Assert.Equal(1, newPath.SentCount);
        Assert.Equal(Wire.LocalSsrc, kit.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
    }

    [Fact]
    public async Task ReplacePath_WhenConnectingFails_KeepsTheOldPath_AndReturnsFalse()
    {
        var oldPath = new FakePath();
        await using TransportKit kit = TransportKit.Create(path: oldPath, logs: true);

        bool moved = await kit.Transport.ReplacePathAsync(_ => throw new InvalidOperationException("no pair"));
        await kit.SendAsync(0);
        await oldPath.WaitForSentAsync(1);

        Assert.False(moved);
        Assert.Same(oldPath, kit.Transport.Path);
        Assert.False(oldPath.Disposed);
        Assert.Contains(kit.Logs!.Logs, static log => log.Id.Id == 5803);
    }

    [Fact]
    public async Task ASendThatFailsBecauseThePathWasReplacedMeanwhile_GoesOnTheNewPath()
    {
        // An ICE restart replaces and disposes the path under a packet in flight: the stream never stops.
        var gate = new TaskCompletionSource();
        var oldPath = new FakePath { SendGate = gate.Task, SendFailure = new ObjectDisposedException("path") };
        var newPath = new FakePath();
        await using TransportKit kit = TransportKit.Create(path: oldPath);

        await kit.SendAsync(0);
        await Task.Delay(50);
        Assert.True(await kit.Transport.ReplacePathAsync(_ => ValueTask.FromResult<IDatagramPath>(newPath)));
        gate.SetResult();
        await newPath.WaitForSentAsync(1);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets == 1);

        Assert.Equal(0, kit.Transport.Statistics.SendDroppedPackets);
        Assert.Equal(0, oldPath.SentCount);
    }

    [Fact]
    public async Task APathThatRefusesToSend_DropsAndCountsEachPacket_LogsOnce_AndRecoversWhenItSendsAgain()
    {
        var path = new FakePath { SendFailure = new InvalidOperationException("consent expired") };
        await using TransportKit kit = TransportKit.Create(path: path, logs: true);

        for (uint i = 0; i < 3; i++)
        {
            await kit.SendAsync(i * 960);
        }

        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SendDroppedPackets == 3);
        Assert.Single(kit.Logs!.Logs, static log => log.Id.Id == 5808);

        path.SendFailure = null;
        await kit.SendAsync(9999);
        await path.WaitForSentAsync(1);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.SentRtpPackets == 1);
        Assert.Equal(3, kit.Transport.Statistics.SendDroppedPackets);
    }
}

/// <summary>Protects one RTP packet as the peer would, for the tests of other classes.</summary>
internal static class KeyingTestsAccess
{
    public static byte[] Protect(RtpKeying keys, uint ssrc, ushort seq, byte payloadType = 111)
    {
        IPacketProtector protector = keys.Factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, ssrc);
        byte[] plain = Wire.Rtp(ssrc, seq, seq * 960u, payloadType);
        byte[] buffer = new byte[plain.Length + 32];
        plain.CopyTo(buffer, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(buffer, plain.Length, out int length));
        return buffer[..length];
    }
}
