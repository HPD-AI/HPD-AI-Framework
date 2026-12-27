#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The session's transport behavior for SIP media (design T-S5 2.4, 2.5, 2.7): a separate RTCP path with BYE,
/// symmetric RTP latching through a NAT-like relay and against forged sources, SDES rekeying mid-stream, and the
/// media timeout.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class MediaSessionTransportTests(ITestOutputHelper output)
{
    private const uint PeerSsrc = 0x0BADCAFE;

    [Fact]
    public async Task SeparateRtcpPair_GivesRoundTripTimesBothWays_AndSendsByeOnDispose()
    {
        var sockets = new Socket[4];
        for (int i = 0; i < sockets.Length; i++)
        {
            sockets[i] = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sockets[i].Bind(new IPEndPoint(IPAddress.Loopback, 0));
        }

        IPEndPoint End(int index) => (IPEndPoint)sockets[index].LocalEndPoint!;
        var offererRtp = new RecordingPath(new UdpDatagramPath(sockets[0], End(2)));
        var offererRtcp = new RtcpRecordingPath(new UdpDatagramPath(sockets[1], End(3)));
        var answererRtp = new RecordingPath(new UdpDatagramPath(sockets[2], End(0)));
        var answererRtcp = new RtcpRecordingPath(new UdpDatagramPath(sockets[3], End(1)));
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        RtpAudioMediaMap map = InboundKit.MapOf(section, section);

        MediaSessionOptions Options(IDatagramPath rtp, IDatagramPath rtcp) => new()
        {
            Path = rtp,
            RtcpPath = rtcp,
            Keying = RtpKeying.None,
            MediaMap = map,
            Codecs = RtpAudioCodec.Pcmu().Factory,
            InboundAudioSink = new CountingFrameSink(),
            RtcpInterval = TimeSpan.FromMilliseconds(200)
        };

        MediaSession offerer = await MediaSession.StartAsync(Options(offererRtp, offererRtcp));
        await using MediaSession answerer = await MediaSession.StartAsync(Options(answererRtp, answererRtcp));
        try
        {
            await Task.WhenAll(Tone.StreamAsync(offerer.OutboundAudio!, 440, 60), Tone.StreamAsync(answerer.OutboundAudio!, 880, 60));
            await InboundKit.WaitUntilAsync(() => offerer.RoundTripTime is not null && answerer.RoundTripTime is not null, "No round-trip time on both sides.");
            output.WriteLine($"RTT {offerer.RoundTripTime} / {answerer.RoundTripTime}");
            Assert.True(offerer.ReceivedRtcpPackets > 0 && answerer.ReceivedRtcpPackets > 0);

            // RTCP went only on the RTCP pair.
            Assert.Empty(offererRtp.SenderReports());
            Assert.Empty(answererRtp.SenderReports());
            Assert.True(answererRtcp.Count > 0);
            Assert.False(answererRtcp.SawBye);
        }
        finally
        {
            await offerer.DisposeAsync();
        }

        await InboundKit.WaitUntilAsync(() => answererRtcp.SawBye, "No RTCP BYE arrived after the offerer was disposed.", TimeSpan.FromSeconds(5));
        foreach (IDatagramPath path in new IDatagramPath[] { offererRtp, offererRtcp, answererRtp, answererRtcp })
        {
            await path.DisposeAsync();
        }
    }

    [Fact]
    public async Task Latching_ThroughANatLikeRelay_SendsAudioBackOnlyOnceLatched()
    {
        // The peer is behind a "NAT": it signals its own address, but its packets reach the session from the relay,
        // and it accepts packets only from the relay. Audio flows back only after the session latches onto the relay.
        using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var relaySocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var sessionSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        peerSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        relaySocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        sessionSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var peerEnd = (IPEndPoint)peerSocket.LocalEndPoint!;
        var relayEnd = (IPEndPoint)relaySocket.LocalEndPoint!;
        var sessionEnd = (IPEndPoint)sessionSocket.LocalEndPoint!;
        using var relayStop = new CancellationTokenSource();
        Task relay = RelayAsync(relaySocket, peerEnd, sessionEnd, relayStop.Token);

        SdpMediaSection section = InboundKit.PcmuWithEvents();
        RtpAudioMediaMap map = InboundKit.MapOf(section, section);
        var changes = new List<RtpRemoteChange>();
        var sessionPath = new UdpDatagramPath(sessionSocket, peerEnd, new UdpDatagramPathOptions { AcceptAnySource = true }, ownsSocket: false);
        var peerPath = new UdpDatagramPath(peerSocket, relayEnd, new UdpDatagramPathOptions(), ownsSocket: false);
        var heardAtPeer = new CountingFrameSink();
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = sessionPath,
            Keying = RtpKeying.None,
            MediaMap = map,
            Codecs = RtpAudioCodec.Pcmu().Factory,
            InboundAudioSink = new CountingFrameSink(),
            Latching = new RtpLatchingOptions(),
            RemoteChanged = change =>
            {
                lock (changes)
                {
                    changes.Add(change);
                }
            }
        });
        await using MediaSession peer = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = peerPath,
            Keying = RtpKeying.None,
            MediaMap = map,
            Codecs = RtpAudioCodec.Pcmu().Factory,
            InboundAudioSink = heardAtPeer
        });

        // Before the peer speaks, the session sends to the signaled address, which the NAT drops.
        await Tone.StreamAsync(session.OutboundAudio!, 440, 10);
        await Task.Delay(100);
        Assert.Equal(0, heardAtPeer.Frames);
        Assert.Equal(peerEnd, session.RemoteRtpEndPoint);

        await Task.WhenAll(Tone.StreamAsync(peer.OutboundAudio!, 880, 30), Tone.StreamAsync(session.OutboundAudio!, 440, 30));
        await InboundKit.WaitUntilAsync(() => heardAtPeer.Frames > 20, $"Frames heard behind the NAT: {heardAtPeer.Frames}.");
        Assert.Equal(relayEnd, session.RemoteRtpEndPoint);
        Assert.Equal(1, session.RemoteSwitches);
        lock (changes)
        {
            Assert.Equal(new RtpRemoteChange(peerEnd, relayEnd, false, RtpRemoteChangeReason.InitialLatch), Assert.Single(changes));
        }

        await relayStop.CancelAsync();
        relaySocket.Dispose();
        await relay.ContinueWith(_ => { });
        await sessionPath.DisposeAsync();
        await peerPath.DisposeAsync();
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task InitialLatch_NeedsTwoPlainPacketsOrOneAuthenticatedSrtpPacket(bool srtp, int needed)
    {
        SrtpProtectionMaterial material = InboundKit.Material();
        await using LatchingHarness harness = await LatchingHarness.StartAsync(srtp ? material : null);
        await using var natted = new RawRtpPeer(PeerSsrc, srtp ? InboundKit.Swap(material) : null) { Destination = harness.SessionEnd };

        for (int i = 1; i <= needed; i++)
        {
            Assert.Equal(harness.Signaled, harness.Session.RemoteRtpEndPoint);
            natted.SendAudio(0, new byte[160], 160);
            await InboundKit.WaitUntilAsync(() => harness.Session.ReceivedRtpPackets == i, $"Accepted: {harness.Session.ReceivedRtpPackets}.");
        }

        Assert.Equal(natted.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        Assert.Equal(1, harness.Session.RemoteSwitches);

        // Audio now goes to the latched address.
        Assert.True(harness.Session.OutboundAudio!.TryWrite(Tone.Frame(harness.Session.OutboundAudio.PreferredFormat!.Value, 440, 0)));
        await natted.WaitForReceivedAsync(1, InboundKit.Timeout);
    }

    [Fact]
    public async Task LiveSwitch_NeedsTenPacketsOfTheSameSsrc_RespectsTheRateLimit_AndIgnoresForgedSources()
    {
        await using LatchingHarness harness = await LatchingHarness.StartAsync(srtp: null);
        await using var first = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionEnd };
        await using var moved = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionEnd };
        await using var third = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionEnd };
        await using var forger = new RawRtpPeer(0xF0F0F0F0) { Destination = harness.SessionEnd };

        await SendAsync(harness, first, 3);
        Assert.Equal(first.LocalEndPoint, harness.Session.RemoteRtpEndPoint);

        // A forged stream (another SSRC) from another address is dropped and never latched, even with the current silent.
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        long dropped = harness.Session.DroppedRtpPackets;
        for (int i = 0; i < 20; i++)
        {
            forger.SendAudio(0, new byte[160], 160);
        }

        await InboundKit.WaitUntilAsync(() => harness.Session.DroppedRtpPackets == dropped + 20, $"Dropped: {harness.Session.DroppedRtpPackets}.");
        Assert.Equal(first.LocalEndPoint, harness.Session.RemoteRtpEndPoint);

        // The real stream moves (a NAT rebinding): the same SSRC and sequence space from a new address.
        moved.Sequence = first.Sequence;
        moved.Timestamp = first.Timestamp;
        await SendAsync(harness, moved, 9);
        Assert.Equal(first.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        await SendAsync(harness, moved, 1);
        Assert.Equal(moved.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        Assert.Equal(2, harness.Session.RemoteSwitches);

        // Another move 1.5 s later: the moved address is silent long enough, but the 2 s rate limit holds the switch.
        harness.Clock.Advance(TimeSpan.FromSeconds(1.5));
        third.Sequence = moved.Sequence;
        third.Timestamp = moved.Timestamp;
        await SendAsync(harness, third, 12);
        Assert.Equal(moved.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        harness.Clock.Advance(TimeSpan.FromSeconds(0.5));
        await SendAsync(harness, third, 1);
        Assert.Equal(third.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        Assert.True(harness.Session.PacketsFromUnexpectedSource >= 20 + 10 + 13);
    }

    [Fact]
    public async Task ForgedSrtpFromAnotherAddress_IsDroppedAndNeverLatched()
    {
        SrtpProtectionMaterial material = InboundKit.Material();
        await using LatchingHarness harness = await LatchingHarness.StartAsync(material);
        await using var genuine = new RawRtpPeer(PeerSsrc, InboundKit.Swap(material)) { Destination = harness.SessionEnd };
        await using var forger = new RawRtpPeer(PeerSsrc, InboundKit.Material()) { Destination = harness.SessionEnd };

        await SendAsync(harness, genuine, 2);
        Assert.Equal(genuine.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        forger.Sequence = genuine.Sequence;
        for (int i = 0; i < 30; i++)
        {
            forger.SendAudio(0, new byte[160], 160);
        }

        await InboundKit.WaitUntilAsync(() => harness.Session.DroppedRtpPackets == 30, $"Dropped: {harness.Session.DroppedRtpPackets}.");
        Assert.Equal(genuine.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        Assert.Equal(2, harness.Session.ReceivedRtpPackets);
    }

    [Fact]
    public async Task InitialMode_LocksAfterTheFirstLatch()
    {
        await using LatchingHarness harness = await LatchingHarness.StartAsync(srtp: null, mode: RtpLatchingMode.Initial);
        await using var first = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionEnd };
        await using var moved = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionEnd };

        await SendAsync(harness, first, 2);
        Assert.Equal(first.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        moved.Sequence = first.Sequence;
        for (int i = 0; i < 40; i++)
        {
            moved.SendAudio(0, new byte[160], 160);
        }

        await InboundKit.WaitUntilAsync(() => harness.Session.DroppedRtpPackets == 40, $"Dropped: {harness.Session.DroppedRtpPackets}.");
        Assert.Equal(first.LocalEndPoint, harness.Session.RemoteRtpEndPoint);

        // A new signaled remote re-learns.
        Assert.True(harness.Session.UpdateRemote(harness.Signaled, harness.SignaledRtcp));
        await SendAsync(harness, moved, 2);
        Assert.Equal(moved.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
    }

    [Fact]
    public async Task Rtcp_FollowsRtpToPortPlusOne_ThenLatchesIndependently()
    {
        await using LatchingHarness harness = await LatchingHarness.StartAsync(srtp: null, separateRtcp: true);
        await using var natted = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionEnd };
        await using var rtcpSource = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionRtcpEnd };

        await SendAsync(harness, natted, 2);
        Assert.Equal(natted.LocalEndPoint, harness.Session.RemoteRtpEndPoint);
        Assert.Equal(new IPEndPoint(natted.LocalEndPoint.Address, natted.LocalEndPoint.Port + 1), harness.Session.RemoteRtcpEndPoint);

        byte[] report = InboundKit.ReceiverReport(PeerSsrc);
        for (int i = 1; i <= 3; i++)
        {
            Assert.NotEqual(rtcpSource.LocalEndPoint, harness.Session.RemoteRtcpEndPoint);
            rtcpSource.SendRaw(report);
            await InboundKit.WaitUntilAsync(() => harness.Session.ReceivedRtcpPackets == i, $"RTCP accepted: {harness.Session.ReceivedRtcpPackets}.");
        }

        Assert.Equal(rtcpSource.LocalEndPoint, harness.Session.RemoteRtcpEndPoint);
        Assert.Equal(natted.LocalEndPoint, harness.Session.RemoteRtpEndPoint);

        // The RTP latch and the RTCP latch; following RTP to port + 1 is not a latch of its own.
        Assert.Equal(2, harness.Session.RemoteSwitches);
    }

    [Fact]
    public async Task UpdateRemote_WithAZeroAddressHold_SuspendsSending_ThenResumes()
    {
        await using LatchingHarness harness = await LatchingHarness.StartAsync(srtp: null);
        await using var peer = new RawRtpPeer(PeerSsrc) { Destination = harness.SessionEnd };

        Assert.True(harness.Session.UpdateRemote(new IPEndPoint(IPAddress.Any, 4000), null));
        Assert.Null(harness.Session.RemoteRtpEndPoint);
        Assert.True(harness.Session.OutboundAudio!.TryWrite(Tone.Frame(harness.Session.OutboundAudio.PreferredFormat!.Value, 440, 0)));

        // Media from a held remote is still received, but never latched onto.
        await SendAsync(harness, peer, 3);
        Assert.Null(harness.Session.RemoteRtpEndPoint);

        Assert.True(harness.Session.UpdateRemote(peer.LocalEndPoint, null));
        Assert.True(harness.Session.OutboundAudio.TryWrite(Tone.Frame(harness.Session.OutboundAudio.PreferredFormat!.Value, 440, 1)));
        await peer.WaitForReceivedAsync(1, InboundKit.Timeout);
        RtpRemoteChange[] changes = harness.Changes;
        Assert.Equal(2, changes.Length);
        Assert.Equal(new RtpRemoteChange(harness.Signaled, null, false, RtpRemoteChangeReason.Signaled), changes[0]);
        Assert.Equal(new RtpRemoteChange(null, peer.LocalEndPoint, false, RtpRemoteChangeReason.Signaled), changes[1]);
    }

    [Fact]
    public async Task SdesRekeyMidStream_LosesNothingAfterTheGracePeriod()
    {
        SrtpProtectionMaterial offererKeys = InboundKit.Material();
        await using SdesPair pair = await SdesPair.StartAsync(offererKeys);

        Task speaking = Task.WhenAll(Tone.StreamAsync(pair.Offerer.OutboundAudio!, 440, 200), Tone.StreamAsync(pair.Answerer.OutboundAudio!, 880, 200));
        await Task.Delay(600);

        // A re-offer with new keys on both sides (RFC 4568 section 7.1.4), applied by each side as signaling delivers it.
        SrtpProtectionMaterial rekeyed = InboundKit.Material();
        await Task.WhenAll(
            pair.Offerer.UpdateKeyingAsync(RtpKeying.Sdes(rekeyed)).AsTask(),
            pair.Answerer.UpdateKeyingAsync(RtpKeying.Sdes(InboundKit.Swap(rekeyed))).AsTask());
        await Task.Delay(2200);
        long offererDropped = pair.Offerer.DroppedRtpPackets;
        long answererDropped = pair.Answerer.DroppedRtpPackets;
        long offererReceived = pair.Offerer.ReceivedRtpPackets;
        output.WriteLine($"Dropped around the rekey: {offererDropped} / {answererDropped}.");

        await speaking;
        await Task.Delay(200);
        Assert.Equal(offererDropped, pair.Offerer.DroppedRtpPackets);
        Assert.Equal(answererDropped, pair.Answerer.DroppedRtpPackets);
        Assert.True(pair.Offerer.ReceivedRtpPackets > offererReceived + 10, "Audio stopped after the rekey.");
        Assert.InRange(offererDropped + answererDropped, 0, 4);
        Assert.True(pair.OffererHeard.Frames >= 190 && pair.AnswererHeard.Frames >= 190, $"Frames: {pair.OffererHeard.Frames} / {pair.AnswererHeard.Frames}.");
    }

    [Fact]
    public async Task KeyLifetime_RaisesKeyExpiredOnce_UntilNewKeysArrive()
    {
        var alerts = new List<RtpTransportAlert>();
        SrtpProtectionMaterial material = InboundKit.Material() with { OutboundKeyLifetime = 5 };
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using var peer = new RawRtpPeer(PeerSsrc);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var path = new UdpDatagramPath(socket, peer.LocalEndPoint, new UdpDatagramPathOptions(), ownsSocket: false);
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = RtpKeying.Sdes(material),
            MediaMap = InboundKit.MapOf(section, section),
            Codecs = RtpAudioCodec.Pcmu().Factory,
            RtcpInterval = TimeSpan.FromSeconds(30),
            Alert = alert =>
            {
                lock (alerts)
                {
                    alerts.Add(alert);
                }
            }
        });

        AudioFormat format = session.OutboundAudio!.PreferredFormat!.Value;
        for (int i = 0; i < 10; i++)
        {
            Assert.True(session.OutboundAudio.TryWrite(Tone.Frame(format, 440, i)));
        }

        // Five packets went out under the key; the rest were dropped and reported once.
        await peer.WaitForReceivedAsync(5, InboundKit.Timeout);
        await Task.Delay(100);
        Assert.Equal(5, peer.ReceivedCount);
        Assert.Equal(new[] { RtpTransportAlert.KeyExpired }, Snapshot(alerts));

        await session.UpdateKeyingAsync(RtpKeying.Sdes(InboundKit.Material()));
        for (int i = 0; i < 3; i++)
        {
            Assert.True(session.OutboundAudio.TryWrite(Tone.Frame(format, 440, 10 + i)));
        }

        await peer.WaitForReceivedAsync(8, InboundKit.Timeout);
        Assert.Single(Snapshot(alerts));
    }

    [Fact]
    public async Task MediaTimeout_FiresAfterTheInitialAndOngoingWindows()
    {
        var clock = new ManualClock();
        var alerts = new List<RtpTransportAlert>();
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using var peer = new RawRtpPeer(PeerSsrc);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        peer.Destination = (IPEndPoint)socket.LocalEndPoint!;
        await using var path = new UdpDatagramPath(socket, peer.LocalEndPoint, new UdpDatagramPathOptions(), ownsSocket: false);
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = InboundKit.MapOf(section, section),
            Codecs = RtpAudioCodec.Pcmu().Factory,
            InboundAudioSink = new CountingFrameSink(),
            Inactivity = new RtpInactivityOptions(),
            TimeProvider = clock,
            Alert = alert =>
            {
                lock (alerts)
                {
                    alerts.Add(alert);
                }
            }
        });

        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(Snapshot(alerts));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal(new[] { RtpTransportAlert.MediaTimeout }, Snapshot(alerts));
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Single(Snapshot(alerts));

        // Media resumes: the ongoing window (15 s) applies from the last packet.
        peer.SendAudio(0, new byte[160], 160);
        await InboundKit.WaitUntilAsync(() => session.ReceivedRtpPackets == 1, "The packet was not received.");
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.Single(Snapshot(alerts));
        clock.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal(2, Snapshot(alerts).Length);
    }

    [Theory]
    [InlineData(SdpMediaDirection.SendOnly)]
    [InlineData(SdpMediaDirection.Inactive)]
    public async Task MediaTimeout_IsSuspendedWhileTheLocalDirectionDoesNotReceive(SdpMediaDirection held)
    {
        var clock = new ManualClock();
        var alerts = new List<RtpTransportAlert>();
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        RtpAudioMediaMap holdMap = InboundKit.MapOf(section, section, direction: held);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var path = new UdpDatagramPath(socket, new IPEndPoint(IPAddress.Loopback, 9), new UdpDatagramPathOptions(), ownsSocket: false);
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = holdMap,
            SenderUpFront = true,    // the resume sends, which needs the pipeline to have its sender
            Codecs = RtpAudioCodec.Pcmu().Factory,
            Inactivity = new RtpInactivityOptions(),
            TimeProvider = clock,
            Alert = alert =>
            {
                lock (alerts)
                {
                    alerts.Add(alert);
                }
            }
        });

        clock.Advance(TimeSpan.FromSeconds(120));
        Assert.Empty(Snapshot(alerts));

        // Resumed (a re-INVITE back to sendrecv): the initial window starts again from the resume.
        Assert.True(session.UpdateMediaMap(InboundKit.MapOf(section, section, previous: holdMap)));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Empty(Snapshot(alerts));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { RtpTransportAlert.MediaTimeout }, Snapshot(alerts));
    }

    [Fact]
    public async Task Options_AreValidatedUpFront()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        RtpAudioMediaMap map = InboundKit.MapOf(section, section);
        var plain = new PlainPath();
        MediaSessionOptions Valid() => new() { Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory };

        await Assert.ThrowsAsync<ArgumentException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory, Latching = new RtpLatchingOptions()
        }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory, Latching = new RtpLatchingOptions { SwitchProbationPackets = 0 }
        }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory, Inactivity = new RtpInactivityOptions { Ongoing = TimeSpan.Zero }
        }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory, Dtmf = new RtpDtmfOptions { EndPacketCount = 6 }
        }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory, Dtmf = new RtpDtmfOptions { Volume = 64 }
        }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory, SendPacketTime = TimeSpan.FromMilliseconds(25)
        }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory, IdleFill = (RtpIdleFill)7
        }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = plain, RtcpPath = plain, Keying = RtpKeying.None, MediaMap = map, Codecs = RtpAudioCodec.Pcmu().Factory
        }).AsTask());

        // A plain path cannot take a new remote.
        await using MediaSession session = await MediaSession.StartAsync(Valid());
        Assert.False(session.UpdateRemote(new IPEndPoint(IPAddress.Loopback, 5000), null));
    }

    private static RtpTransportAlert[] Snapshot(List<RtpTransportAlert> alerts)
    {
        lock (alerts)
        {
            return [.. alerts];
        }
    }

    private static async Task SendAsync(LatchingHarness harness, RawRtpPeer peer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            long before = harness.Session.ReceivedRtpPackets;
            peer.SendAudio(0, new byte[160], 160);
            await InboundKit.WaitUntilAsync(() => harness.Session.ReceivedRtpPackets == before + 1, $"Accepted: {harness.Session.ReceivedRtpPackets}.");
        }
    }

    private static async Task RelayAsync(Socket relay, IPEndPoint peer, IPEndPoint session, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[2048];
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await relay.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            IPEndPoint target = ((IPEndPoint)result.RemoteEndPoint).Equals(peer) ? session : peer;
            try
            {
                await relay.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, target, cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
        }
    }

    /// <summary>A session with latching on a UDP path that accepts any source, on a manual clock, signaled to a silent address.</summary>
    private sealed class LatchingHarness : IAsyncDisposable
    {
        private readonly Socket socket;
        private readonly Socket? rtcpSocket;
        private readonly Socket signaledSocket;
        private readonly IDatagramPath path;
        private readonly IDatagramPath? rtcpPath;

        private LatchingHarness(Socket socket, Socket? rtcpSocket, Socket signaledSocket, IDatagramPath path, IDatagramPath? rtcpPath, MediaSession session, ManualClock clock, List<RtpRemoteChange> changes)
        {
            this.socket = socket;
            this.rtcpSocket = rtcpSocket;
            this.signaledSocket = signaledSocket;
            this.path = path;
            this.rtcpPath = rtcpPath;
            Session = session;
            Clock = clock;
            ChangeList = changes;
        }

        public MediaSession Session { get; }

        public ManualClock Clock { get; }

        public IPEndPoint SessionEnd => (IPEndPoint)socket.LocalEndPoint!;

        public IPEndPoint SessionRtcpEnd => (IPEndPoint)rtcpSocket!.LocalEndPoint!;

        public IPEndPoint Signaled => (IPEndPoint)signaledSocket.LocalEndPoint!;

        public IPEndPoint SignaledRtcp => new(Signaled.Address, Signaled.Port + 1);

        public RtpRemoteChange[] Changes
        {
            get
            {
                lock (ChangeList)
                {
                    return [.. ChangeList];
                }
            }
        }

        private List<RtpRemoteChange> ChangeList { get; }

        public static async Task<LatchingHarness> StartAsync(SrtpProtectionMaterial? srtp, RtpLatchingMode mode = RtpLatchingMode.Follow, bool separateRtcp = false)
        {
            Socket Bound()
            {
                var created = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                created.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                return created;
            }

            Socket socket = Bound();
            Socket signaled = Bound();
            Socket? rtcp = separateRtcp ? Bound() : null;
            var signaledEnd = (IPEndPoint)signaled.LocalEndPoint!;
            var path = new UdpDatagramPath(socket, signaledEnd, new UdpDatagramPathOptions { AcceptAnySource = true }, ownsSocket: true);
            UdpDatagramPath? rtcpPath = rtcp is null
                ? null
                : new UdpDatagramPath(rtcp, new IPEndPoint(signaledEnd.Address, signaledEnd.Port + 1), new UdpDatagramPathOptions { AcceptAnySource = true }, ownsSocket: true);
            var clock = new ManualClock();
            var changes = new List<RtpRemoteChange>();
            SdpMediaSection section = InboundKit.PcmuWithEvents();
            MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
            {
                Path = path,
                RtcpPath = rtcpPath,
                Keying = srtp is { } keys ? RtpKeying.Sdes(keys) : RtpKeying.None,
                MediaMap = InboundKit.MapOf(section, section),
                Codecs = RtpAudioCodec.Pcmu().Factory,
                InboundAudioSink = new CountingFrameSink(),
                Latching = new RtpLatchingOptions { Mode = mode },
                TimeProvider = clock,
                RtcpInterval = TimeSpan.FromSeconds(30),
                RemoteChanged = change =>
                {
                    lock (changes)
                    {
                        changes.Add(change);
                    }
                }
            });
            return new LatchingHarness(socket, rtcp, signaled, path, rtcpPath, session, clock, changes);
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await path.DisposeAsync();
            if (rtcpPath is not null)
            {
                await rtcpPath.DisposeAsync();
            }

            signaledSocket.Dispose();
        }
    }

    /// <summary>Two SDES-keyed PCMU sessions on loopback UDP that count the frames each hears.</summary>
    private sealed class SdesPair : IAsyncDisposable
    {
        private readonly IDatagramPath[] paths;

        private SdesPair(MediaSession offerer, MediaSession answerer, CountingFrameSink offererHeard, CountingFrameSink answererHeard, IDatagramPath[] paths)
        {
            Offerer = offerer;
            Answerer = answerer;
            OffererHeard = offererHeard;
            AnswererHeard = answererHeard;
            this.paths = paths;
        }

        public MediaSession Offerer { get; }

        public MediaSession Answerer { get; }

        public CountingFrameSink OffererHeard { get; }

        public CountingFrameSink AnswererHeard { get; }

        public static async Task<SdesPair> StartAsync(SrtpProtectionMaterial offererKeys)
        {
            var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            IDatagramPath leftPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!);
            IDatagramPath rightPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!);
            SdpMediaSection section = InboundKit.PcmuWithEvents();
            RtpAudioMediaMap map = InboundKit.MapOf(section, section);
            var offererHeard = new CountingFrameSink();
            var answererHeard = new CountingFrameSink();
            MediaSessionOptions Options(IDatagramPath path, SrtpProtectionMaterial keys, IAudioFrameViewSink sink) => new()
            {
                Path = path,
                Keying = RtpKeying.Sdes(keys),
                MediaMap = map,
                Codecs = RtpAudioCodec.Pcmu().Factory,
                InboundAudioSink = sink,
                RtcpInterval = TimeSpan.FromMilliseconds(200)
            };

            MediaSession offerer = await MediaSession.StartAsync(Options(leftPath, offererKeys, offererHeard));
            MediaSession answerer = await MediaSession.StartAsync(Options(rightPath, InboundKit.Swap(offererKeys), answererHeard));
            return new SdesPair(offerer, answerer, offererHeard, answererHeard, [leftPath, rightPath]);
        }

        public async ValueTask DisposeAsync()
        {
            await Offerer.DisposeAsync();
            await Answerer.DisposeAsync();
            foreach (IDatagramPath path in paths)
            {
                await path.DisposeAsync();
            }
        }
    }

    /// <summary>Counts the RTCP datagrams a path receives and notices a BYE among them.</summary>
    private sealed class RtcpRecordingPath(IDatagramPath inner) : IDatagramPath
    {
        private int count;
        private int sawBye;

        public int Count => Volatile.Read(ref count);

        public bool SawBye => Volatile.Read(ref sawBye) != 0;

        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            inner.ReadStateChangeAsync(cancellationToken);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken);
            if (result.HasDatagram)
            {
                Interlocked.Increment(ref count);
                if (InboundKit.ContainsBye(destination.Span[..result.BytesWritten]))
                {
                    Volatile.Write(ref sawBye, 1);
                }
            }

            return result;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
            inner.SendAsync(payload, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>A path that is not an <see cref="ILatchingDatagramPath"/> and never delivers anything.</summary>
    private sealed class PlainPath : IDatagramPath
    {
        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 1);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 2);

        public PathState State => PathState.Ready;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => new((PathStateChange?)null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new DatagramReceiveResult { HasDatagram = false };
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
