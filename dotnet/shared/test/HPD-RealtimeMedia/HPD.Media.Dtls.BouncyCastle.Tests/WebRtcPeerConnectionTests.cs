#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The bundled peer connection (design T-S9 section 4) between two of our own connections on loopback, and against
/// recorded LiveKit-style answers: N transceivers each way with real Opus, SRTP per SSRC, header extensions on the wire,
/// NACK retransmission, ICE restart with media flowing, relay policy, and the negotiation rules (offer ids, stale answers,
/// coalesced renegotiation, glare).
/// </summary>
public sealed partial class WebRtcPeerConnectionTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const int SampleRate = 48000;

    private static readonly RtpCodecCapability[] OpusAndPcmu =
    [
        new()
        {
            Kind = RtpMediaKind.Audio,
            MimeType = "audio/opus",
            ClockRate = 48000,
            Channels = 2,
            PayloadType = 111,
            SdpFmtpLine = "minptime=10;useinbandfec=1",
            RtcpFeedback = [RtpRtcpFeedback.Nack]
        },
        new() { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0, RtcpFeedback = [RtpRtcpFeedback.Nack] }
    ];

    private static readonly RtpCodecCapability[] PcmuOnly =
    [
        new() { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0, RtcpFeedback = [RtpRtcpFeedback.Nack] }
    ];

    [OpusFact]
    public async Task ThreeTransceiversEachWay_CarryRealOpusWithTheirOwnSsrcs_AtHighSnr()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options());
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options());
        WebRtcTransceiver[] offered = [.. Enumerable.Range(0, 3).Select(_ => Add(offerer))];
        Assert.Equal(["0", "1", "2"], offered.Select(t => t.Mid));
        (WebRtcLocalOffer offer, WebRtcRemoteOfferResult remote, _) = await NegotiateAsync(offerer, answerer);
        Assert.Equal(1, offer.OfferId);
        Assert.Equal(3, remote.Added.Count);
        Assert.Contains("a=group:BUNDLE 0 1 2", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=ice-options:trickle", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(offer.Description.Sdp, "a=rtcp-mux").Count);
        Assert.Equal(3, Regex.Matches(offer.Description.Sdp, "a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level").Count);
        Assert.Equal(3, Regex.Matches(offer.Description.Sdp, " cname:").Count);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(DtlsRole.Client, answerer.Handshake!.Value.LocalRole);
        Assert.Equal(DtlsRole.Server, offerer.Handshake!.Value.LocalRole);

        WebRtcTransceiver[] answered = [.. answerer.Transceivers];
        Assert.All(answered, t => Assert.Equal(4, t.Negotiation!.Extensions.Single(e => e.Uri == RtpHeaderExtension.MidUri).Id));
        Assert.Equal(6, offered.Concat(answered).Select(t => t.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault()).Distinct().Count());

        IAudioCodecFactory codecs = RtpAudioCodec.Combine(RealtimeMediaDefaults.Codecs);
        double[] toOfferer = [500, 700, 900];
        double[] toAnswerer = [400, 600, 1100];
        var heardByOfferer = offered.Select(_ => new PcmCapture()).ToArray();
        var heardByAnswerer = answered.Select(_ => new PcmCapture()).ToArray();
        var sessions = new List<AudioPipeline>();
        try
        {
            for (int i = 0; i < 3; i++)
            {
                sessions.Add(StartPipeline(offered[i], codecs, heardByOfferer[i]));
                sessions.Add(StartPipeline(answered[i], codecs, heardByAnswerer[i]));
            }

            await Task.WhenAll(Enumerable.Range(0, 3).SelectMany(i => new[]
            {
                StreamToneAsync(sessions[i * 2].OutboundAudio!, toAnswerer[i], 75),
                StreamToneAsync(sessions[(i * 2) + 1].OutboundAudio!, toOfferer[i], 75)
            })).WaitAsync(Timeout);
            await Task.Delay(300);

            for (int i = 0; i < 6; i++)
            {
                output.WriteLine($"session {i}: received {sessions[i].ReceivedRtpPackets}, dropped {sessions[i].DroppedRtpPackets}, receiver {(i % 2 == 0 ? offered : answered)[i / 2].Receiver.Statistics.PacketsReceived}");
            }

            for (int i = 0; i < 3; i++)
            {
                double atAnswerer = Snr(heardByAnswerer[i].Samples(), toAnswerer[i]);
                double atOfferer = Snr(heardByOfferer[i].Samples(), toOfferer[i]);
                output.WriteLine($"m-line {i}: offerer -> answerer {toAnswerer[i]} Hz at {atAnswerer:F1} dB, answerer -> offerer {toOfferer[i]} Hz at {atOfferer:F1} dB");
                Assert.True(atAnswerer >= 30, $"m-line {i} at the answerer: {atAnswerer:F1} dB.");
                Assert.True(atOfferer >= 30, $"m-line {i} at the offerer: {atOfferer:F1} dB.");
            }

            Assert.Equal(0, offerer.Transport.Statistics.RejectedSrtpPackets);
            Assert.Equal(0, answerer.Transport.Statistics.RejectedSrtpPackets);
            Assert.Equal(0, offerer.Transport.Statistics.DroppedUnknownSsrcPackets);
            Assert.Equal(0, answerer.Transport.Statistics.DroppedUnknownSsrcPackets);
        }
        finally
        {
            foreach (AudioPipeline session in sessions)
            {
                await session.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Streams_SendTheNegotiatedExtensions_UnderTheirOwnSrtpContexts_BothWays()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver first = Add(offerer);
        WebRtcTransceiver second = Add(offerer);
        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        WebRtcTransceiver[] remote = [.. answerer.Transceivers];

        // Two SSRCs each way through the one SRTP association; each m-line sees only its own.
        first.Sender.Send(0, Pcmu(1, new RtpAudioLevel(30, voice: true)));
        second.Sender.Send(0, Pcmu(1, RtpAudioLevel.Silence));
        remote[1].Sender.Send(0, Pcmu(1, RtpAudioLevel.None));

        using RtpIncomingPacket atFirst = await ReceiveRtpAsync(remote[0].Receiver);
        using RtpIncomingPacket atSecond = await ReceiveRtpAsync(remote[1].Receiver);
        using RtpIncomingPacket back = await ReceiveRtpAsync(second.Receiver);
        Assert.Equal(first.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), atFirst.Header.Ssrc);
        Assert.Equal(second.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), atSecond.Header.Ssrc);
        Assert.Equal(remote[1].Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), back.Header.Ssrc);

        Assert.Equal(new RtpAudioLevel(30, voice: true), atFirst.Extensions.AudioLevel);
        Assert.True(TryFindExtension(atFirst, 1, out byte[] level));
        Assert.Equal(RtpAudioLevel.FromExtensionByte(level[0]), new RtpAudioLevel(30, true));
        Assert.True(TryFindExtension(atSecond, 4, out byte[] mid));
        Assert.Equal("1", Encoding.ASCII.GetString(mid));
        Assert.False(back.Extensions.AudioLevel.HasValue);
        Assert.Equal(0, offerer.Transport.Statistics.RejectedSrtpPackets + answerer.Transport.Statistics.RejectedSrtpPackets);
    }

    [Fact]
    public async Task Nack_IsNegotiatedForTheSendingSide_AndASendOnlyOffererReachesARecvOnlyAnswerer()
    {
        // The resend itself (once per request, throttled to 100 ms, re-protected) is the transport's and is tested there.
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver sending = Add(offerer, SdpMediaDirection.SendOnly);
        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        WebRtcTransceiver receiving = Assert.Single(answerer.Transceivers);
        Assert.Contains(RtpRtcpFeedback.Nack, sending.Negotiation!.Codec!.RtcpFeedback);
        Assert.Equal(SdpMediaDirection.RecvOnly, receiving.Negotiation!.Direction);

        for (ushort sequence = 10; sequence < 20; sequence++)
        {
            sending.Sender.Send(0, Pcmu(sequence, RtpAudioLevel.None));
        }

        for (int i = 0; i < 10; i++)
        {
            using RtpIncomingPacket packet = await ReceiveRtpAsync(receiving.Receiver);
            Assert.Equal(sending.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), packet.Header.Ssrc);
        }

        Assert.Equal(10u, sending.Sender.GetStatistics(0).PacketCount);
    }

    [Fact]
    public async Task IceRestart_FromEitherSide_KeepsMediaFlowingAndMovesToNewCredentials()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        WebRtcTransceiver local = Add(offerer);
        (WebRtcLocalOffer first, _, _) = await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        WebRtcTransceiver remote = Assert.Single(answerer.Transceivers);

        using var stop = new CancellationTokenSource();
        Task flowing = Task.WhenAll(
            PumpAsync(local.Sender, stop.Token),
            PumpAsync(remote.Sender, stop.Token));
        Task drainLocal = DrainAsync(local.Receiver, stop.Token);
        Task drainRemote = DrainAsync(remote.Receiver, stop.Token);
        await WaitUntilAsync(() => remote.Receiver.Statistics.PacketsReceived > 10 && local.Receiver.Statistics.PacketsReceived > 10);

        // Watches for the longest stretch without a new packet at the answerer while the restart runs.
        using var watching = new CancellationTokenSource();
        Task<TimeSpan> longestGap = LongestGapAsync(() => remote.Receiver.Statistics.PacketsReceived, watching.Token);
        string oldUfrag = Ufrag(first.Description.Sdp);
        WebRtcLocalOffer restart = await offerer.CreateOfferAsync(iceRestart: true);
        Assert.True(restart.IceRestart);
        Assert.NotEqual(oldUfrag, Ufrag(restart.Description.Sdp));
        Task<WebRtcPeerConnectionEvent> offererMoved = WaitForEventAsync(offerer, WebRtcPeerConnectionEventKind.IceRestartCompleted);
        Task<WebRtcPeerConnectionEvent> answererMoved = WaitForEventAsync(answerer, WebRtcPeerConnectionEventKind.IceRestartCompleted);
        WebRtcRemoteOfferResult applied = await answerer.SetRemoteOfferAsync(restart.Description.Sdp);
        Assert.True(applied.IceRestart);
        WebRtcSessionDescription answer = await answerer.CreateAnswerAsync();
        long before = remote.Receiver.Statistics.PacketsReceived;
        output.WriteLine($"before the answer: {before}");
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer.Sdp, restart.OfferId));
        await Task.WhenAll(offererMoved, answererMoved).WaitAsync(Timeout);
        Assert.NotEqual(Ufrag(first.Description.Sdp), offerer.LocalIceCredentials.UsernameFragment);

        long after = remote.Receiver.Statistics.PacketsReceived;
        long afterBack = local.Receiver.Statistics.PacketsReceived;
        output.WriteLine($"restart: {before} -> {after} at the answerer, {afterBack} at the offerer; paths {offerer.RemoteEndPoint} / {answerer.RemoteEndPoint}");
        await WaitUntilAsync(() => remote.Receiver.Statistics.PacketsReceived > after + 20 && local.Receiver.Statistics.PacketsReceived > afterBack + 20);
        watching.Cancel();
        TimeSpan gap = await longestGap;
        output.WriteLine($"longest gap at the answerer across the restart: {gap.TotalMilliseconds:F0} ms");
        Assert.True(gap < TimeSpan.FromMilliseconds(400), $"Media stopped for {gap.TotalMilliseconds:F0} ms during the restart.");
        Assert.Equal(WebRtcPeerConnectionState.Connected, offerer.State);

        // The answerer restarts too, from its own offer.
        WebRtcLocalOffer second = await answerer.CreateOfferAsync(iceRestart: true);
        offererMoved = WaitForEventAsync(offerer, WebRtcPeerConnectionEventKind.IceRestartCompleted);
        Assert.True((await offerer.SetRemoteOfferAsync(second.Description.Sdp)).IceRestart);
        Assert.Equal(WebRtcSessionStatus.Success, await answerer.SetRemoteAnswerAsync((await offerer.CreateAnswerAsync()).Sdp, second.OfferId));
        await offererMoved.WaitAsync(Timeout);
        long settled = remote.Receiver.Statistics.PacketsReceived;
        await WaitUntilAsync(() => remote.Receiver.Statistics.PacketsReceived > settled + 20);
        Assert.Equal(0, offerer.Transport.Statistics.RejectedSrtpPackets + answerer.Transport.Statistics.RejectedSrtpPackets);

        stop.Cancel();
        await Task.WhenAll(flowing, drainLocal, drainRemote);
    }

    [Theory]
    [InlineData("udp")]
    [InlineData("tcp")]
    [InlineData("tls")]
    public async Task RelayPolicy_ConnectsOnlyThroughTheTurnServer(string transport)
    {
        await using var turn = new RelayingTurnServer(streams: transport != "udp");
        IceServerOptions server = transport switch { "tcp" => turn.TcpOptions, "tls" => turn.TlsOptions, _ => turn.Options };
        WebRtcPeerConnectionOptions relayOnly = Options(PcmuOnly) with { IceServers = new[] { server }, IcePolicy = IceGatheringPolicy.RelayOnly };
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(relayOnly);
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(relayOnly);
        WebRtcTransceiver local = Add(offerer);
        (WebRtcLocalOffer offer, _, WebRtcSessionDescription answer) = await NegotiateAsync(offerer, answerer);
        Assert.DoesNotContain("typ host", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("typ host", answer.Sdp, StringComparison.Ordinal);
        Assert.Contains("typ relay", offer.Description.Sdp, StringComparison.Ordinal);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

        WebRtcTransceiver remote = Assert.Single(answerer.Transceivers);
        local.Sender.Send(0, Pcmu(1, RtpAudioLevel.None));
        using RtpIncomingPacket relayed = await ReceiveRtpAsync(remote.Receiver);
        Assert.All(turn.PeerSources, source => Assert.Contains(source, turn.RelayedEndPoints));
    }

    [Fact]
    public async Task OfferIds_IncreaseAndAnAnswerToAnOlderOfferIsIgnored()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        Add(offerer);
        (WebRtcLocalOffer first, _, WebRtcSessionDescription firstAnswer) = await NegotiateAsync(offerer, answerer);

        Add(offerer);
        WebRtcLocalOffer second = await offerer.CreateOfferAsync();
        Assert.Equal(first.OfferId + 1, second.OfferId);
        Assert.Equal(WebRtcSessionStatus.StaleAnswer, await offerer.SetRemoteAnswerAsync(firstAnswer.Sdp, first.OfferId));
        Assert.Equal(WebRtcNegotiationState.HaveLocalOffer, offerer.NegotiationState);

        await answerer.SetRemoteOfferAsync(second.Description.Sdp);
        string secondAnswer = (await answerer.CreateAnswerAsync()).Sdp;
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(secondAnswer, second.OfferId));
        Assert.Equal(WebRtcSessionStatus.DuplicateAnswer, await offerer.SetRemoteAnswerAsync(secondAnswer, second.OfferId));
        Assert.Equal(2, offerer.Transceivers.Count(t => t.Negotiation is not null));
    }

    [Fact]
    public async Task NegotiationNeeded_IsRaisedOnceForEveryRequestMadeWhileAnExchangeRuns()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        Add(offerer);
        Assert.Equal(1, await CountEventsAsync(offerer, WebRtcPeerConnectionEventKind.NegotiationNeeded));
        await NegotiateAsync(offerer, answerer);
        await DrainEventsAsync(offerer);

        WebRtcLocalOffer pending = await offerer.CreateOfferAsync();
        for (int i = 0; i < 5; i++)
        {
            offerer.RequestNegotiation();
        }

        Add(offerer, SdpMediaDirection.RecvOnly);
        Assert.Equal(0, await CountEventsAsync(offerer, WebRtcPeerConnectionEventKind.NegotiationNeeded));

        await answerer.SetRemoteOfferAsync(pending.Description.Sdp);
        await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, pending.OfferId);
        Assert.Equal(1, await CountEventsAsync(offerer, WebRtcPeerConnectionEventKind.NegotiationNeeded));

        // The re-offer covers the new transceiver; nothing is pending after it.
        WebRtcLocalOffer next = await offerer.CreateOfferAsync();
        Assert.Equal(2, Regex.Matches(next.Description.Sdp, "m=audio").Count);
        await answerer.SetRemoteOfferAsync(next.Description.Sdp);
        await offerer.SetRemoteAnswerAsync((await answerer.CreateAnswerAsync()).Sdp, next.OfferId);
        Assert.Equal(0, await CountEventsAsync(offerer, WebRtcPeerConnectionEventKind.NegotiationNeeded));
    }

    [Fact]
    public async Task Glare_APoliteSideRollsBackAndAnswers_AnImpoliteSideKeepsItsOffer()
    {
        await using WebRtcPeerConnection polite = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection impolite = WebRtcPeerConnection.Create(Options(PcmuOnly) with { Polite = false });
        Add(polite);
        await NegotiateAsync(polite, impolite);
        await DrainEventsAsync(polite);

        WebRtcLocalOffer fromPolite = await polite.CreateOfferAsync(iceRestart: false);
        WebRtcLocalOffer fromImpolite = await impolite.CreateOfferAsync();

        WebRtcRemoteOfferResult refused = await impolite.SetRemoteOfferAsync(fromPolite.Description.Sdp);
        Assert.Equal(WebRtcSessionStatus.Glare, refused.Status);
        Assert.Equal(WebRtcNegotiationState.HaveLocalOffer, impolite.NegotiationState);

        WebRtcRemoteOfferResult rolledBack = await polite.SetRemoteOfferAsync(fromImpolite.Description.Sdp);
        Assert.Equal(WebRtcSessionStatus.Success, rolledBack.Status);
        WebRtcSessionDescription answer = await polite.CreateAnswerAsync();
        Assert.Equal(WebRtcSessionStatus.Success, await impolite.SetRemoteAnswerAsync(answer.Sdp, fromImpolite.OfferId));
        Assert.Equal(WebRtcSessionStatus.StaleAnswer, await polite.SetRemoteAnswerAsync(answer.Sdp, fromPolite.OfferId));

        // The rolled-back change is negotiated again.
        Assert.Equal(1, await CountEventsAsync(polite, WebRtcPeerConnectionEventKind.NegotiationNeeded));
    }

    [Fact]
    public async Task ExtraAudioMLinesOfARemoteOffer_AreAnsweredInactiveUnlessAccepted_AndOtherKindsRejected()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly) with { EnableDataChannelSection = true });
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        Add(offerer);
        Add(offerer);
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync());
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        Assert.Contains("m=application 9 UDP/DTLS/SCTP webrtc-datachannel", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=sctp-port:5000", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=max-message-size:262144", offer.Description.Sdp, StringComparison.Ordinal);

        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        Assert.Equal(2, remote.Added.Count);
        Assert.All(remote.Added, t => Assert.True(t.CanAccept));
        remote.Added[0].Direction = SdpMediaDirection.SendRecv;
        WebRtcSessionDescription answer = await answerer.CreateAnswerAsync();
        string[] sections = answer.Sdp.Split("m=")[1..];
        Assert.StartsWith("audio 9", sections[0], StringComparison.Ordinal);
        Assert.Contains("a=sendrecv", sections[0], StringComparison.Ordinal);
        Assert.StartsWith("audio 9", sections[1], StringComparison.Ordinal);
        Assert.Contains("a=inactive", sections[1], StringComparison.Ordinal);
        Assert.StartsWith("application 0", sections[2], StringComparison.Ordinal);
        Assert.Contains("a=group:BUNDLE 0 1", answer.Sdp, StringComparison.Ordinal);

        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
        Assert.Equal(new WebRtcDataChannelSection("2", false, null, null), offerer.DataChannel);
        Assert.Equal(SdpMediaDirection.Inactive, offerer.Transceivers[1].Negotiation!.Direction);
    }

    [Fact]
    public async Task LiveKitStyleAnswer_SetsThePassiveDtlsRole_ThePublishedTracksFmtp_AndTheDownstreamSsrcs()
    {
        await using WebRtcPeerConnection client = WebRtcPeerConnection.Create(Options());
        WebRtcTransceiver publish = client.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.SendOnly, StreamIds = ["PA_local"], TrackId = "mic-cid-1" });
        WebRtcTransceiver subscribeA = Add(client, SdpMediaDirection.RecvOnly);
        WebRtcTransceiver subscribeB = Add(client, SdpMediaDirection.RecvOnly);
        await client.WaitForGatheringCompleteAsync();
        WebRtcLocalOffer offer = await client.CreateOfferAsync();

        // The server matches the published m-line by a=msid trackid = cid (findings 3.3).
        Assert.Contains("a=msid:PA_local mic-cid-1", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains($"a=ssrc:{publish.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault()} msid:PA_local mic-cid-1", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=rtcp-fb:111 nack", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Contains("a=setup:actpass", offer.Description.Sdp, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(offer.Description.Sdp, @"a=ssrc:\d+ cname:"));

        WebRtcSessionStatus status = await client.SetRemoteAnswerAsync(LiveKitAnswer(), offer.OfferId);
        Assert.Equal(WebRtcSessionStatus.Success, status);
        Assert.Equal(DtlsRole.Client, client.LocalDtlsRole);
        Assert.Equal(IceRole.Controlling, client.LocalIceRole);

        WebRtcTransceiverNegotiation published = publish.Negotiation!;
        Assert.Equal(SdpMediaDirection.SendOnly, published.Direction);
        Assert.Equal(1, published.Extensions.Single(e => e.Uri == RtpHeaderExtension.AudioLevelUri).Id);
        Assert.Equal(4, published.Extensions.Single(e => e.Uri == RtpHeaderExtension.MidUri).Id);
        Assert.Contains(RtpRtcpFeedback.Nack, published.Codec!.RtcpFeedback);
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(published.LocalSection), RtpAudioMediaMapSide.FromSdp(published.RemoteSection), RtpAudioNegotiationRole.Offerer, published.Direction, publish.Mid, published.Generation, null, out RtpAudioMediaMap? map));
        Assert.True(map!.SendFormats.TryGetFormat(111, out RtpAudioFormatBinding binding));
        Assert.True(binding.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.OpusDtx, out EncodedAudioFormatParameter dtx) && dtx.BooleanValue);

        Assert.Equal(SdpMediaDirection.RecvOnly, subscribeA.Negotiation!.Direction);
        Assert.DoesNotContain(subscribeA.Negotiation.Extensions, e => e.Uri == RtpHeaderExtension.MidUri);
        Assert.Equal([new RtpRemoteSource(1111u)], subscribeA.Negotiation.RemoteSources.ToArray());
        Assert.Empty(subscribeB.Negotiation!.RemoteSources.ToArray());

        // mid_to_track_id resolved to the mid and the track's SSRC by the room engine.
        Assert.True(client.MapRemoteSsrc(2222, subscribeB.Mid));
        Assert.False(client.MapRemoteSsrc(3333, "9"));
    }

    [Fact]
    public async Task AFidGroupOfTheRemoteSection_PairsTheRtxSsrcWithItsMediaSsrc_AndTheRtxSsrcIsNoMediaSource()
    {
        // RFC 5576 section 4.2: a=ssrc-group:FID <media> <rtx>. The RTX SSRC (1112) belongs to the source it repairs; it is never routed as media.
        await using WebRtcPeerConnection client = WebRtcPeerConnection.Create(Options());
        client.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.SendOnly, StreamIds = ["PA_local"], TrackId = "mic-cid-1" });
        WebRtcTransceiver subscribe = Add(client, SdpMediaDirection.RecvOnly);
        Add(client, SdpMediaDirection.RecvOnly);
        await client.WaitForGatheringCompleteAsync();
        WebRtcLocalOffer offer = await client.CreateOfferAsync();
        string answer = LiveKitAnswer().Replace(
            "a=ssrc:1111 cname:PA_remote\r\n",
            "a=ssrc-group:FID 1111 1112\r\na=ssrc:1111 cname:PA_remote\r\na=ssrc:1112 cname:PA_remote\r\n",
            StringComparison.Ordinal);

        Assert.Equal(WebRtcSessionStatus.Success, await client.SetRemoteAnswerAsync(answer, offer.OfferId));

        Assert.Equal([new RtpRemoteSource(1111u, 1112u)], subscribe.Negotiation!.RemoteSources.ToArray());
        Assert.Equal([1111u], subscribe.Receiver.RemoteSsrcs.ToArray());
    }

    [Fact]
    public async Task AFidGroupThatIsNotAPair_PairsNothing_AndEverySsrcIsAMediaSource()
    {
        await using WebRtcPeerConnection client = WebRtcPeerConnection.Create(Options());
        client.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.SendOnly, StreamIds = ["PA_local"], TrackId = "mic-cid-1" });
        WebRtcTransceiver subscribe = Add(client, SdpMediaDirection.RecvOnly);
        Add(client, SdpMediaDirection.RecvOnly);
        await client.WaitForGatheringCompleteAsync();
        WebRtcLocalOffer offer = await client.CreateOfferAsync();
        string answer = LiveKitAnswer().Replace(
            "a=ssrc:1111 cname:PA_remote\r\n",
            "a=ssrc-group:FID 1111 1112 1113\r\na=ssrc:1111 cname:PA_remote\r\na=ssrc:1112 cname:PA_remote\r\n",
            StringComparison.Ordinal);

        Assert.Equal(WebRtcSessionStatus.Success, await client.SetRemoteAnswerAsync(answer, offer.OfferId));

        Assert.Equal([new RtpRemoteSource(1111u), new RtpRemoteSource(1112u)], subscribe.Negotiation!.RemoteSources.ToArray());
    }

    [Fact]
    public async Task RemoteIceLiteAnswer_MakesTheOffererControllingAndItNominates()
    {
        using var peer = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        peer.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using WebRtcPeerConnection client = WebRtcPeerConnection.Create(Options(PcmuOnly));
        Add(client);
        await client.WaitForGatheringCompleteAsync();
        WebRtcLocalOffer offer = await client.CreateOfferAsync();
        const string PeerUfrag = "lite";
        const string PeerPassword = "lite-peer-password-0123";
        string answer = string.Join("\r\n",
            "v=0", "o=- 1 1 IN IP4 127.0.0.1", "s=-", "t=0 0", "a=ice-lite", "a=group:BUNDLE 0",
            "m=audio 9 UDP/TLS/RTP/SAVPF 0", "c=IN IP4 0.0.0.0", "a=mid:0", "a=recvonly", "a=rtcp-mux", "a=rtpmap:0 PCMU/8000",
            $"a=ice-ufrag:{PeerUfrag}", $"a=ice-pwd:{PeerPassword}",
            "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AB", 32)), "a=setup:passive",
            $"a=candidate:1 1 udp 2130706431 127.0.0.1 {((IPEndPoint)peer.LocalEndPoint!).Port} typ host", "a=end-of-candidates", string.Empty);
        Assert.Equal(WebRtcSessionStatus.Success, await client.SetRemoteAnswerAsync(answer, offer.OfferId));

        byte[] key = HPD.Media.WebRTC.IceStunMessage.CreateShortTermKey(PeerPassword);
        byte[] buffer = new byte[2048];
        byte[] response = new byte[HPD.Media.WebRTC.IceStunMessage.MaxMessageLength];
        using var timeout = new CancellationTokenSource(Timeout);
        while (true)
        {
            System.Net.Sockets.SocketReceiveFromResult received = await peer.ReceiveFromAsync(buffer, System.Net.Sockets.SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
            ReadOnlySpan<byte> packet = buffer.AsSpan(0, received.ReceivedBytes);
            if (!HPD.Media.WebRTC.IceStunMessage.TryParse(packet, out HPD.Media.WebRTC.IceStunMessageView check) ||
                check.Username != PeerUfrag + ":" + offer.Description.Sdp.Split("a=ice-ufrag:")[1].Split("\r\n")[0])
            {
                continue;
            }

            Assert.NotNull(check.IceControlling);
            Assert.True(HPD.Media.WebRTC.IceStunMessage.TryWriteBindingSuccessResponse(response, check.TransactionId, (IPEndPoint)received.RemoteEndPoint, key, out int length));
            await peer.SendToAsync(response.AsMemory(0, length), System.Net.Sockets.SocketFlags.None, received.RemoteEndPoint);
            if (check.UseCandidate)
            {
                break;
            }
        }
    }

    [Fact]
    public async Task AFingerprintThatDoesNotMatch_FailsTheConnectionWithDtlsFailed()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        await using WebRtcPeerConnection stranger = WebRtcPeerConnection.Create(Options(PcmuOnly));
        Add(offerer);
        Add(stranger);
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync(), stranger.WaitForGatheringCompleteAsync());
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        string other = (await stranger.CreateOfferAsync()).Description.Sdp;
        await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        answerer.Transceivers[0].Direction = SdpMediaDirection.SendRecv;
        string answer = (await answerer.CreateAnswerAsync()).Sdp;
        string Fingerprint(string sdp) => sdp.Split("\r\n").First(line => line.StartsWith("a=fingerprint:", StringComparison.Ordinal));
        await offerer.SetRemoteAnswerAsync(answer.Replace(Fingerprint(answer), Fingerprint(other), StringComparison.Ordinal), offer.OfferId);

        var failure = await Assert.ThrowsAsync<WebRtcPeerConnectionException>(() => offerer.WaitForConnectedAsync().WaitAsync(Timeout));
        Assert.Equal(WebRtcPeerConnectionFailure.DtlsFailed, failure.Failure);
        Assert.Equal(WebRtcPeerConnectionState.Failed, offerer.State);
    }

    [Fact]
    public async Task TrickledCandidates_CarryTheMidAndUsernameFragment_AndEndOnce()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options(PcmuOnly));
        Add(offerer);

        // The offer is written before gathering completes: what comes after is trickled.
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        List<WebRtcPeerConnectionEvent> events = await DrainEventsAsync(offerer, TimeSpan.FromSeconds(2));
        var trickled = events.Where(e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidate).ToList();
        int inOffer = Regex.Matches(offer.Description.Sdp, "a=candidate:").Count;
        Assert.Equal(offerer.LocalCandidates.Count, inOffer + trickled.Count);
        Assert.All(trickled, e =>
        {
            Assert.Equal("0", e.Candidate.SdpMid);
            Assert.Equal(offerer.LocalIceCredentials.UsernameFragment, e.Candidate.UsernameFragment);
            Assert.StartsWith("candidate:", e.Candidate.Candidate, StringComparison.Ordinal);
        });
        Assert.Single(events, e => e.Kind == WebRtcPeerConnectionEventKind.LocalCandidatesComplete);
    }

    // ---- helpers ----

    private static WebRtcPeerConnectionOptions Options(IReadOnlyList<RtpCodecCapability>? audio = null) => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Srtp = new SrtpProvider(),
        FormatRules = AudioSdpFormatRules.Default,
        Codecs = new RtpCodecCapabilities { Audio = audio ?? OpusAndPcmu },
        BindAddress = IPAddress.Loopback
    };

    private static async Task<(WebRtcLocalOffer Offer, WebRtcRemoteOfferResult Remote, WebRtcSessionDescription Answer)> NegotiateAsync(
        WebRtcPeerConnection offerer,
        WebRtcPeerConnection answerer)
    {
        await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(), answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.CreateOfferAsync();
        WebRtcRemoteOfferResult remote = await answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        WebRtcSessionDescription answer = await answerer.CreateAnswerAsync();
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
        return (offer, remote, answer);
    }

    private static WebRtcTransceiver Add(WebRtcPeerConnection connection, SdpMediaDirection direction = SdpMediaDirection.SendRecv) =>
        connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = direction });

    private static AudioPipeline StartPipeline(WebRtcTransceiver transceiver, IAudioCodecFactory codecs, IAudioFrameViewSink sink)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(
            RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
            RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
            negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
            negotiated.Direction,
            transceiver.Mid,
            negotiated.Generation,
            null,
            out RtpAudioMediaMap? map));
        return AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = transceiver.Sender,
            Receivers = [transceiver.Receiver],
            MediaMap = map!,
            Codecs = codecs,
            InboundAudioSink = sink,
            JitterBuffer = new RtpJitterBufferOptions()
        });
    }

    private static async Task StreamToneAsync(IAudioSink sink, double frequency, int frames)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames; frame++)
        {
            await timer.WaitForNextTickAsync();
            byte[] pcm = new byte[samples * format.ChannelCount * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            Assert.True(sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }));
        }
    }

    /// <summary>
    /// The median SNR of a tone over the loud 20 ms frames of a capture, each a least-squares fit of the tone against the rest, with its
    /// own phase. The jitter buffer adapts by dropping, concealing, or silencing whole frames, which moves the phase of what follows: on a
    /// loaded machine it does so every few frames, and a fit across such a step reads near 0 dB (or below) however clean the audio is.
    /// Within a frame the phase is one, so this measures what arrived; when it was played is the jitter buffer's tests' subject. A capture
    /// must hold at least a second of loud frames, so audio that mostly did not arrive still fails.
    /// </summary>
    private static double Snr(short[] samples, double frequency)
    {
        const int Frame = SampleRate / 50;
        var snrs = new List<double>();
        for (int start = 0; start + Frame <= samples.Length; start += Frame)
        {
            ReadOnlySpan<short> frame = samples.AsSpan(start, Frame);
            int peak = 0;
            foreach (short sample in frame)
            {
                peak = Math.Max(peak, Math.Abs((int)sample));
            }

            if (peak > 2000)
            {
                snrs.Add(BlockSnr(frame, frequency));
            }
        }

        Assert.True(snrs.Count >= 50, $"Only {snrs.Count} loud frames arrived.");
        snrs.Sort();
        return snrs[snrs.Count / 2];
    }

    private static double BlockSnr(ReadOnlySpan<short> steady, double frequency)
    {
        double ss = 0, cc = 0, sc = 0, xs = 0, xc = 0;
        for (int i = 0; i < steady.Length; i++)
        {
            double s = Math.Sin(2 * Math.PI * frequency * i / SampleRate);
            double c = Math.Cos(2 * Math.PI * frequency * i / SampleRate);
            ss += s * s;
            cc += c * c;
            sc += s * c;
            xs += steady[i] * s;
            xc += steady[i] * c;
        }

        double det = (ss * cc) - (sc * sc);
        double a = ((xs * cc) - (xc * sc)) / det;
        double b = ((xc * ss) - (xs * sc)) / det;
        double signal = 0, noise = 0;
        for (int i = 0; i < steady.Length; i++)
        {
            double fit = (a * Math.Sin(2 * Math.PI * frequency * i / SampleRate)) + (b * Math.Cos(2 * Math.PI * frequency * i / SampleRate));
            signal += fit * fit;
            noise += (steady[i] - fit) * (steady[i] - fit);
        }

        return 10 * Math.Log10(signal / Math.Max(noise, 1e-9));
    }

    private static RtpOutgoingPayload Pcmu(ushort sequence, RtpAudioLevel level) => new()
    {
        Payload = Enumerable.Repeat((byte)0xFF, 160).ToArray(),
        Timestamp = sequence * 160u,
        Extensions = new RtpExtensionValues { AudioLevel = level }
    };

    /// <summary>Finds a header extension element of the packet as it arrived, by id.</summary>
    private static bool TryFindExtension(in RtpIncomingPacket packet, int id, out byte[] data)
    {
        var elements = new RtpHeaderExtensionEnumerator(packet.ExtensionData.Span);
        while (elements.MoveNext())
        {
            if (elements.Current.Id == id)
            {
                data = elements.Current.Data.ToArray();
                return true;
            }
        }

        data = [];
        return false;
    }

    private static async Task<RtpIncomingPacket> ReceiveRtpAsync(RtpReceiver receiver)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        RtpIncomingPacket? packet = await receiver.ReadAsync(timeout.Token);
        Assert.NotNull(packet);
        return packet.Value;
    }

    private static async Task PumpAsync(RtpSender sender, CancellationToken cancellationToken)
    {
        ushort sequence = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                sender.Send(0, Pcmu(++sequence, RtpAudioLevel.Silence));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task DrainAsync(RtpReceiver receiver, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                RtpIncomingPacket? packet = await receiver.ReadAsync(cancellationToken);
                if (packet is not { } next)
                {
                    return;
                }

                next.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<TimeSpan> LongestGapAsync(Func<long> count, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long last = count();
        TimeSpan lastChange = TimeSpan.Zero;
        TimeSpan longest = TimeSpan.Zero;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            long now = count();
            if (now != last)
            {
                last = now;
                longest = clock.Elapsed - lastChange > longest ? clock.Elapsed - lastChange : longest;
                lastChange = clock.Elapsed;
            }
        }

        return longest;
    }

    private static string Ufrag(string sdp) => Regex.Match(sdp, @"a=ice-ufrag:(\S+)").Groups[1].Value;

    private static async Task<WebRtcPeerConnectionEvent> WaitForEventAsync(WebRtcPeerConnection connection, WebRtcPeerConnectionEventKind kind)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (await connection.ReadEventAsync(timeout.Token) is { } next)
        {
            if (next.Kind == kind)
            {
                return next;
            }
        }

        throw new InvalidOperationException($"The connection closed before {kind}.");
    }

    private static async Task<List<WebRtcPeerConnectionEvent>> DrainEventsAsync(WebRtcPeerConnection connection, TimeSpan? quiet = null)
    {
        var events = new List<WebRtcPeerConnectionEvent>();
        while (true)
        {
            using var wait = new CancellationTokenSource(quiet ?? TimeSpan.FromMilliseconds(300));
            try
            {
                if (await connection.ReadEventAsync(wait.Token) is not { } next)
                {
                    return events;
                }

                events.Add(next);
            }
            catch (OperationCanceledException)
            {
                return events;
            }
        }
    }

    private static async Task<int> CountEventsAsync(WebRtcPeerConnection connection, WebRtcPeerConnectionEventKind kind) =>
        (await DrainEventsAsync(connection)).Count(e => e.Kind == kind);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not hold in time.");
            await Task.Delay(20);
        }
    }

    /// <summary>An answer as LiveKit's pion writes it to the offer above (rtc/transport.go, participant_sdp.go).</summary>
    private static string LiveKitAnswer() => string.Join("\r\n",
        "v=0",
        "o=- 4215775240449105457 2 IN IP4 0.0.0.0",
        "s=-",
        "t=0 0",
        "a=msid-semantic:WMS*",
        "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("3C", 32)),
        "a=extmap-allow-mixed",
        "a=group:BUNDLE 0 1 2",
        "m=audio 9 UDP/TLS/RTP/SAVPF 111",
        "c=IN IP4 0.0.0.0",
        "a=setup:passive",
        "a=mid:0",
        "a=ice-ufrag:WqzvTfLgPrSmkHDO",
        "a=ice-pwd:MhnOjMLsLqmIkFzKzxnqSQDOXIvGqtDZ",
        "a=rtcp-mux",
        "a=rtcp-rsize",
        "a=rtpmap:111 opus/48000/2",
        "a=fmtp:111 minptime=10;useinbandfec=1;usedtx=1",
        "a=rtcp-fb:111 nack",
        "a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level",
        "a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid",
        "a=recvonly",
        "m=audio 9 UDP/TLS/RTP/SAVPF 111",
        "c=IN IP4 0.0.0.0",
        "a=setup:passive",
        "a=mid:1",
        "a=ice-ufrag:WqzvTfLgPrSmkHDO",
        "a=ice-pwd:MhnOjMLsLqmIkFzKzxnqSQDOXIvGqtDZ",
        "a=rtcp-mux",
        "a=rtcp-rsize",
        "a=rtpmap:111 opus/48000/2",
        "a=fmtp:111 minptime=10;useinbandfec=1",
        "a=rtcp-fb:111 nack",
        "a=ssrc:1111 cname:PA_remote",
        "a=ssrc:1111 msid:PA_remote TR_AMremote1",
        "a=msid:PA_remote TR_AMremote1",
        "a=sendonly",
        "m=audio 9 UDP/TLS/RTP/SAVPF 111",
        "c=IN IP4 0.0.0.0",
        "a=setup:passive",
        "a=mid:2",
        "a=ice-ufrag:WqzvTfLgPrSmkHDO",
        "a=ice-pwd:MhnOjMLsLqmIkFzKzxnqSQDOXIvGqtDZ",
        "a=rtcp-mux",
        "a=rtcp-rsize",
        "a=rtpmap:111 opus/48000/2",
        "a=fmtp:111 minptime=10;useinbandfec=1",
        "a=rtcp-fb:111 nack",
        "a=sendonly",
        string.Empty);

    private sealed class SrtpProvider : IWebRtcPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions { ReplayWindowSize = replayWindowSize });
    }

    /// <summary>Keeps the first channel of decoded frames.</summary>
    private sealed class PcmCapture : IAudioFrameViewSink
    {
        private readonly List<short> samples = [];

        public short[] Samples()
        {
            lock (samples)
            {
                return [.. samples];
            }
        }

        public bool TryWrite(in AudioFrameView frame)
        {
            int stride = frame.Format.ChannelCount * 2;
            ReadOnlySpan<byte> data = frame.Data;
            lock (samples)
            {
                for (int offset = 0; offset + 1 < data.Length; offset += stride)
                {
                    samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
                }
            }

            return true;
        }
    }
}
