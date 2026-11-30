#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using HPD.Audio.Rtp;
using HPD.Audio.WebRTC;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Dtls.BouncyCastle.Tests.Logging;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Trickle ICE end to end (RFC 8838, RFC 8445): connectivity checks never wait for gathering, gathering is not stopped by
/// connecting, relays found late are trickled and paired; ICE servers replaced before a restart; and the RTCP CNAME of
/// the streams matches the description's.
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    [Fact]
    public async Task ASlowTurnServer_DoesNotDelayConnectingOverHostCandidates_AndItsRelayIsTrickledAfterwards()
    {
        // Long enough that a loaded machine still connects over host candidates well before the server answers.
        TimeSpan allocationDelay = TimeSpan.FromSeconds(3);
        await using var turn = new RelayingTurnServer(allocationDelay: allocationDelay);

        // Gathering starts when the connection is created, so the clock does too.
        var clock = Stopwatch.StartNew();
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { IceServers = new[] { turn.Options } });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver local = offerer.AddTransceiver();

        // The offer goes out at once, with the host candidate; the relay is still being allocated.
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.Contains("typ host", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("typ relay", offer.Description.Sdp, StringComparison.Ordinal);
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        Assert.Single(remote.Added).Direction = SdpMediaDirection.SendRecv;
        WebRtcSessionDescription answer = await answerer.CreateAnswerAsync();
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        TimeSpan connectedAfter = clock.Elapsed;
        bool gatheringDoneAtConnect = offerer.WaitForGatheringCompleteAsync().IsCompleted;
        output.WriteLine($"connected after {connectedAfter.TotalMilliseconds:F0} ms; gathering complete then: {gatheringDoneAtConnect}");

        // Connecting did not wait for the TURN server, which had not even answered yet.
        Assert.False(gatheringDoneAtConnect, "Gathering had completed before ICE connected.");
        Assert.True(connectedAfter < allocationDelay, $"Connecting took {connectedAfter.TotalMilliseconds:F0} ms; it waited for the TURN server.");
        Assert.DoesNotContain(offerer.LocalCandidates, candidate => candidate.CandidateType == IceCandidateType.Relay);

        // The relay still arrives: trickled after the connection, then the end of candidates.
        var events = new List<WebRtcPeerConnectionEvent>();
        WebRtcPeerConnectionEvent relay = await ReadUntilAsync(offerer, events, e =>
            e.Kind == WebRtcPeerConnectionEventKind.LocalCandidate && e.Candidate.Candidate!.Contains("typ relay", StringComparison.Ordinal));
        TimeSpan relayAfter = clock.Elapsed;
        output.WriteLine($"relay trickled after {relayAfter.TotalMilliseconds:F0} ms: {relay.Candidate.Candidate}");
        Assert.True(relayAfter >= allocationDelay, "The relay came before the TURN server answered.");
        int connectedAt = events.FindIndex(e => e.Kind == WebRtcPeerConnectionEventKind.Connected);
        Assert.InRange(connectedAt, 0, events.Count - 2);
        Assert.Equal(offerer.LocalIceCredentials.UsernameFragment, relay.Candidate.UsernameFragment);
        Assert.Equal("0", relay.Candidate.SdpMid);
        await ReadUntilAsync(offerer, events, e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidatesComplete);
        await offerer.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        Assert.Contains(offerer.LocalCandidates, candidate => candidate.CandidateType == IceCandidateType.Relay);
        await answerer.AddRemoteCandidateAsync(relay.Candidate);

        // Media keeps flowing on the host pair, and the relay is part of the next restart's description.
        WebRtcTransceiver far = Assert.Single(answerer.Transceivers);
        await local.Stream.SendRtpAsync(Pcmu(local.LocalSsrc, 1), RtpAudioLevel.None);
        await ReceiveRtpAsync(far.Stream);
        WebRtcLocalOffer restart = await offerer.CreateOfferAsync(iceRestart: true);
        Assert.Contains("typ relay", restart.Description.Sdp, StringComparison.Ordinal);
        Task<WebRtcPeerConnectionEvent> moved = WaitForEventAsync(offerer, WebRtcPeerConnectionEventKind.IceRestartCompleted);
        Assert.True((await answerer.SetRemoteOfferAsync(restart.Description.Sdp)).IceRestart);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, restart.OfferId));
        await moved.WaitAsync(Timeout);
        await local.Stream.SendRtpAsync(Pcmu(local.LocalSsrc, 2), RtpAudioLevel.None);
        await ReceiveRtpAsync(far.Stream);
    }

    [Fact]
    public async Task RelaysAllocatedWhileChecksRun_ArePairedAndCarryARelayOnlyConnection()
    {
        // Relay-only on both sides: no candidate exists when the descriptions are written, so the connection can only come
        // from relays that arrive (late) while both agents already run their checks.
        await using var turn = new RelayingTurnServer(allocationDelay: TimeSpan.FromSeconds(1));
        WebRtcPeerConnectionOptions relayOnly = Options(PcmuOnly) with { IceServers = new[] { turn.Options }, IcePolicy = IceGatheringPolicy.RelayOnly };
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(relayOnly);
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(relayOnly);
        WebRtcTransceiver local = offerer.AddTransceiver();
        using var stop = new CancellationTokenSource();
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.DoesNotContain("a=candidate:", offer.Description.Sdp, StringComparison.Ordinal);
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        Assert.Single(remote.Added).Direction = SdpMediaDirection.SendRecv;
        WebRtcSessionDescription answer = await answerer.CreateAnswerAsync();
        Assert.DoesNotContain("a=candidate:", answer.Sdp, StringComparison.Ordinal);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
        Task forward = Task.WhenAll(TrickleAsync(offerer, answerer, stop.Token), TrickleAsync(answerer, offerer, stop.Token));

        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        WebRtcTransceiver far = Assert.Single(answerer.Transceivers);
        await local.Stream.SendRtpAsync(Pcmu(local.LocalSsrc, 1), RtpAudioLevel.None);
        await ReceiveRtpAsync(far.Stream);
        Assert.NotEmpty(turn.PeerSources);
        Assert.All(turn.PeerSources, source => Assert.Contains(source, turn.RelayedEndPoints));
        stop.Cancel();
        await forward;
    }

    [Fact]
    public async Task AnUnreachableTurnServer_NeverDelaysConnecting_AndGatheringEndsAtItsTimeout()
    {
        using var blackHole = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        blackHole.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        TimeSpan gatheringTimeout = TimeSpan.FromSeconds(5);
        WebRtcPeerConnectionOptions unreachable = Options(PcmuOnly) with
        {
            GatheringTimeout = gatheringTimeout,
            IceServers = new[]
            {
                new IceServerOptions { Uri = new Uri($"turn:127.0.0.1:{((IPEndPoint)blackHole.LocalEndPoint!).Port}"), Username = "u", Credential = "turn-secret-3391" }
            }
        };
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(unreachable);
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        offerer.AddTransceiver();

        var clock = Stopwatch.StartNew();
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.Single((await answerer.SetRemoteOfferAsync(offer.Description.Sdp)).Added).Direction = SdpMediaDirection.SendRecv;
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        TimeSpan connectedAfter = clock.Elapsed;
        output.WriteLine($"connected after {connectedAfter.TotalMilliseconds:F0} ms");
        Assert.True(connectedAfter < gatheringTimeout / 2, $"Connecting took {connectedAfter.TotalMilliseconds:F0} ms behind an unreachable TURN server.");
        Assert.False(offerer.WaitForGatheringCompleteAsync().IsCompleted);

        // Gathering still ends, at its timeout, with the end of candidates trickled once.
        var events = new List<WebRtcPeerConnectionEvent>();
        await ReadUntilAsync(offerer, events, e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidatesComplete);
        Assert.InRange(clock.Elapsed, gatheringTimeout * 0.9, gatheringTimeout + TimeSpan.FromSeconds(3));
        Assert.Equal(WebRtcPeerConnectionState.Connected, offerer.State);
    }

    [Theory]
    [InlineData("udp")]
    [InlineData("tcp")]
    public async Task SetIceServers_TheNextRestartGathersWithTheNewCredentials_AndTheOldRelayIsReleased(string transport)
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using var turn = new RelayingTurnServer(streams: transport == "tcp");
        turn.AcceptCredentials("user-a", "secret-a-6610");
        IceServerOptions first = transport == "tcp" ? turn.TcpOptionsWith("user-a", "secret-a-6610") : turn.OptionsWith("user-a", "secret-a-6610");
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { IceServers = new[] { first }, LoggerFactory = logs });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver local = offerer.AddTransceiver();
        (WebRtcLocalOffer offer, _, _) = await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        IPEndPoint oldRelay = Assert.Single(offerer.LocalCandidates, candidate => candidate.CandidateType == IceCandidateType.Relay).EndPoint!;
        Assert.Contains($"{oldRelay.Address} {oldRelay.Port} typ relay", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Equal(new[] { "user-a" }, turn.AllocatedUsernames);
        _ = await DrainEventsAsync(offerer);

        // Fresh short-lived credentials arrive; over TCP the old ones have expired by then. Nothing is gathered until a restart.
        turn.AcceptCredentials("user-b", "secret-b-7720");
        if (transport == "tcp")
        {
            turn.RevokeCredentials("user-a");
        }

        IceServerOptions second = transport == "tcp" ? turn.TcpOptionsWith("user-b", "secret-b-7720") : turn.OptionsWith("user-b", "secret-b-7720");
        offerer.SetIceServers(new[] { second });
        await Task.Delay(300);
        Assert.Equal(new[] { "user-a" }, turn.AllocatedUsernames);

        WebRtcLocalOffer restart = await offerer.CreateOfferAsync(iceRestart: true);
        string ufrag = Ufrag(restart.Description.Sdp);
        Assert.True((await answerer.SetRemoteOfferAsync(restart.Description.Sdp)).IceRestart);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, restart.OfferId));

        // The restart gathers from the new server: a new relay, trickled with the restart's username fragment, then the end
        // of candidates; the old relay is released (reported removed) and the restart completes.
        var events = new List<WebRtcPeerConnectionEvent>();
        WebRtcPeerConnectionEvent added = await ReadUntilAsync(offerer, events, e =>
            e.Kind == WebRtcPeerConnectionEventKind.LocalCandidate && e.Candidate.Candidate!.Contains("typ relay", StringComparison.Ordinal));
        output.WriteLine($"new relay trickled: {added.Candidate.Candidate}");
        Assert.Equal(ufrag, added.Candidate.UsernameFragment);
        Assert.DoesNotContain($"{oldRelay.Address} {oldRelay.Port} ", added.Candidate.Candidate, StringComparison.Ordinal);
        await answerer.AddRemoteCandidateAsync(added.Candidate);
        await ReadUntilAsync(offerer, events, e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidatesComplete);
        if (!events.Exists(e => e.Kind == WebRtcPeerConnectionEventKind.IceRestartCompleted))
        {
            await ReadUntilAsync(offerer, events, e => e.Kind == WebRtcPeerConnectionEventKind.IceRestartCompleted);
        }

        if (!events.Exists(e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidateRemoved))
        {
            await ReadUntilAsync(offerer, events, e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidateRemoved);
        }

        output.WriteLine("events: " + string.Join(", ", events.Select(e => e.Kind)));
        WebRtcPeerConnectionEvent removed = events.Find(e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidateRemoved);
        Assert.Contains($"{oldRelay.Address} {oldRelay.Port} typ relay", removed.Candidate.Candidate, StringComparison.Ordinal);
        Assert.Equal(new[] { "user-a", "user-b" }, turn.AllocatedUsernames);
        IceCandidate newRelay = Assert.Single(offerer.LocalCandidates, candidate => candidate.CandidateType == IceCandidateType.Relay);
        Assert.NotEqual(oldRelay, newRelay.EndPoint);
        if (transport == "tcp")
        {
            // The old relay's connection closes, which ends its allocation on the server.
            await WaitUntilAsync(() => turn.StreamConnectionCount == 1);
        }
        else
        {
            // One allocation per 5-tuple: the old one is deleted (its credentials are still valid) before the new one.
            Assert.True(turn.Deletes >= 1);
        }

        await WaitUntilAsync(() => turn.AllocationCount == 1);
        await local.Stream.SendRtpAsync(Pcmu(local.LocalSsrc, 1), RtpAudioLevel.None);
        await ReceiveRtpAsync(Assert.Single(answerer.Transceivers).Stream);

        // Replacing the servers is logged without credentials.
        CapturedLog replaced = Assert.Single(logs.WithId(5736));
        Assert.Equal(LogLevel.Information, replaced.Level);
        Assert.Equal(1, Assert.IsType<int>(replaced["ServerCount"]));
        Assert.All(logs.Entries, entry =>
        {
            Assert.DoesNotContain("secret-a-6610", entry.AllText, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-b-7720", entry.AllText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SetIceServers_ValidatesTheServersUpFront_AndARestartWithoutNewServersGathersNothing()
    {
        await using var turn = new RelayingTurnServer();
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { IceServers = new[] { turn.Options } });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        offerer.AddTransceiver();
        Assert.Throws<ArgumentException>(() => offerer.SetIceServers(new[] { new IceServerOptions { Uri = new Uri("http://turn.example.com") } }));
        Assert.Throws<ArgumentException>(() => offerer.SetIceServers(new IceServerOptions[] { null! }));

        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(1, turn.AllocationCount);
        _ = await DrainEventsAsync(offerer);

        WebRtcLocalOffer restart = await offerer.CreateOfferAsync(iceRestart: true);
        Assert.Contains("typ relay", restart.Description.Sdp, StringComparison.Ordinal);
        Assert.True((await answerer.SetRemoteOfferAsync(restart.Description.Sdp)).IceRestart);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, restart.OfferId));
        List<WebRtcPeerConnectionEvent> events = await DrainEventsAsync(offerer, TimeSpan.FromSeconds(1));
        Assert.Contains(events, e => e.Kind == WebRtcPeerConnectionEventKind.IceRestartCompleted);
        Assert.DoesNotContain(events, e => e.Kind is WebRtcPeerConnectionEventKind.LocalCandidate or WebRtcPeerConnectionEventKind.LocalCandidateRemoved);
        Assert.Equal(1, turn.AllocationCount);
        Assert.Single(turn.AllocatedUsernames);
    }

    [Fact]
    public async Task SdesCnameOnTheWire_IsTheCnameOfTheDescription()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { CanonicalName = "hpd-cname-4417" });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver local = offerer.AddTransceiver();
        (WebRtcLocalOffer offer, _, _) = await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal("hpd-cname-4417", offerer.CanonicalName);
        Assert.Equal(offerer.CanonicalName, local.Stream.CanonicalName);
        Assert.Equal(offerer.CanonicalName, SdpCname(offer.Description.Sdp, local.LocalSsrc));

        // A session on the stream reports with the connection's CNAME; the far side reads it from SRTCP it unprotected.
        await using RtpAudioSession session = await StartPcmuSessionAsync(local);
        string onTheWire = await ReadSdesCnameAsync(Assert.Single(answerer.Transceivers).Stream, local.LocalSsrc);
        Assert.Equal("hpd-cname-4417", onTheWire);
    }

    [Fact]
    public async Task WebRtcAudioCall_ReportsTheCnameOfItsDescription_InRtcp()
    {
        WebRtcAudioCallOptions callOptions = RealtimeMediaDefaults.WebRtc with
        {
            BindAddress = IPAddress.Loopback,
            RtcpInterval = TimeSpan.FromMilliseconds(200),
            Codecs = [RtpAudioCodec.Pcmu()]
        };
        await using WebRtcAudioCall call = await WebRtcAudioCall.OfferAsync(callOptions);
        await using WebRtcPeerConnection browser = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcRemoteOfferResult remote = await browser.SetRemoteOfferAsync(call.LocalDescription);
        Assert.Single(remote.Added).Direction = SdpMediaDirection.SendRecv;
        await browser.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        await call.AcceptAnswerAsync((await browser.CreateAnswerAsync()).Sdp);
        await Task.WhenAll(call.WaitForConnectedAsync(), browser.WaitForConnectedAsync()).WaitAsync(Timeout);

        string described = call.PeerConnection.CanonicalName;
        uint ssrc = Assert.Single(call.PeerConnection.Transceivers).LocalSsrc;
        Assert.Equal(described, SdpCname(call.LocalDescription, ssrc));
        Assert.Equal(described, await ReadSdesCnameAsync(Assert.Single(browser.Transceivers).Stream, ssrc));
    }

    [Fact]
    public async Task UnusableRemoteCandidates_AreIgnored_AndTheRestOfTheAnswerApplies()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { LoggerFactory = logs });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver local = offerer.AddTransceiver();
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.Single((await answerer.SetRemoteOfferAsync(offer.Description.Sdp)).Added).Direction = SdpMediaDirection.SendRecv;
        string answer = (await answerer.CreateAnswerAsync()).Sdp;

        // As LiveKit answers with ICE-TCP on (RFC 6544): tcp passive and active candidates beside the udp one, plus a line
        // that does not parse at all.
        int first = answer.IndexOf("a=candidate:", StringComparison.Ordinal);
        Assert.True(first > 0);
        string unusable =
            "a=candidate:2 1 tcp 1671430143 127.0.0.1 7881 typ host tcptype passive\r\n" +
            "a=candidate:3 1 tcp 1671430142 127.0.0.1 9 typ host tcptype active\r\n" +
            "a=candidate:garbage\r\n";
        string withTcp = answer.Insert(first, unusable);
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(withTcp, offer.OfferId));
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(IPAddress.Loopback, offerer.RemoteEndPoint!.Address);
        Assert.NotEqual(7881, offerer.RemoteEndPoint.Port);
        await local.Stream.SendRtpAsync(Pcmu(local.LocalSsrc, 1), RtpAudioLevel.None);
        await ReceiveRtpAsync(Assert.Single(answerer.Transceivers).Stream);

        // Logged once for the description, at Debug.
        CapturedLog ignored = Assert.Single(logs.WithId(5737));
        Assert.Equal(LogLevel.Debug, ignored.Level);
        Assert.Equal(3, Assert.IsType<int>(ignored["Count"]));

        // Trickled ones are ignored the same way, not an error.
        await offerer.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = "candidate:4 1 tcp 1518280447 127.0.0.1 7881 typ host tcptype passive", SdpMid = "0" });
        await offerer.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = "candidate:nonsense", SdpMid = "0" });
        Assert.Equal(2, logs.WithId(5735).Count);
        Assert.Equal(WebRtcPeerConnectionState.Connected, offerer.State);
    }

    // ---- helpers of these tests ----

    private static async Task<RtpAudioSession> StartPcmuSessionAsync(WebRtcTransceiver transceiver)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(
            negotiated.LocalSection,
            negotiated.RemoteSection,
            negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
            negotiated.Direction,
            transceiver.Mid,
            negotiated.Generation,
            null,
            out RtpAudioMediaMap? map));
        return await RtpAudioSession.StartAsync(new RtpAudioSessionOptions
        {
            Path = transceiver.Stream,
            Keying = RtpKeying.ProtectedByPath,
            LocalSsrc = transceiver.LocalSsrc,
            MediaMap = map!,
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            RtcpInterval = TimeSpan.FromMilliseconds(200)
        });
    }

    private static string SdpCname(string sdp, uint ssrc) =>
        Regex.Match(sdp, $@"a=ssrc:{ssrc} cname:(\S+)").Groups[1].Value;

    /// <summary>Reads a stream until an RTCP compound with SDES for <paramref name="ssrc"/>, and returns its CNAME.</summary>
    private static async Task<string> ReadSdesCnameAsync(WebRtcMediaStream stream, uint ssrc)
    {
        string? cname = null;
        await ReceiveAsync(stream, packet => (packet[1] & 0x7F) is >= 64 and <= 95 && TryFindCname(packet, ssrc, out cname));
        return cname!;
    }

    /// <summary>Finds the SDES CNAME of an SSRC in a plaintext RTCP compound (RFC 3550 section 6.5).</summary>
    private static bool TryFindCname(ReadOnlySpan<byte> compound, uint ssrc, out string? cname)
    {
        cname = null;
        int offset = 0;
        while (offset + 4 <= compound.Length)
        {
            int count = compound[offset] & 0x1F;
            int length = (BinaryPrimitives.ReadUInt16BigEndian(compound[(offset + 2)..]) + 1) * 4;
            if (offset + length > compound.Length)
            {
                return false;
            }

            if (compound[offset + 1] == 202)
            {
                int end = offset + length;
                int chunk = offset + 4;
                for (int c = 0; c < count && chunk + 4 <= end; c++)
                {
                    uint source = BinaryPrimitives.ReadUInt32BigEndian(compound[chunk..]);
                    int item = chunk + 4;
                    while (item + 2 <= end && compound[item] != 0)
                    {
                        int itemLength = compound[item + 1];
                        if (compound[item] == 1 && source == ssrc)
                        {
                            cname = System.Text.Encoding.UTF8.GetString(compound.Slice(item + 2, itemLength));
                            return true;
                        }

                        item += 2 + itemLength;
                    }

                    chunk = (item + 4) & ~3;
                }
            }

            offset += length;
        }

        return false;
    }

    /// <summary>Reads events into <paramref name="seen"/> until one matches, and returns it.</summary>
    private static async Task<WebRtcPeerConnectionEvent> ReadUntilAsync(
        WebRtcPeerConnection connection,
        List<WebRtcPeerConnectionEvent> seen,
        Func<WebRtcPeerConnectionEvent, bool> wanted)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (await connection.ReadEventAsync(timeout.Token) is { } next)
        {
            seen.Add(next);
            if (wanted(next))
            {
                return next;
            }
        }

        throw new InvalidOperationException("The connection closed before the event came.");
    }

    /// <summary>Forwards every candidate <paramref name="from"/> trickles to <paramref name="to"/>, as signaling would.</summary>
    private static async Task TrickleAsync(WebRtcPeerConnection from, WebRtcPeerConnection to, CancellationToken cancellationToken)
    {
        try
        {
            while (await from.ReadEventAsync(cancellationToken) is { } next)
            {
                if (next.Kind is WebRtcPeerConnectionEventKind.LocalCandidate or WebRtcPeerConnectionEventKind.LocalCandidatesComplete)
                {
                    await to.AddRemoteCandidateAsync(next.Candidate, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
