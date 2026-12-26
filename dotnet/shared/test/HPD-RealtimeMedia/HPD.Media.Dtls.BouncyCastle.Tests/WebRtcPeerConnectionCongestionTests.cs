#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Net;
using System.Text.RegularExpressions;
using HPD.Audio.Codecs;
using HPD.Audio.Rtp;
using HPD.Media.Congestion;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The peer connection's congestion feedback, extension and RTX negotiation (design sections 7, 8 and 11 items 1 and 2): what it offers
/// (<c>transport-cc</c> and the draft-01 sequence number, or RFC 8888 on each codec), what it answers (one mechanism, draft-01 over -02,
/// <c>abs-send-time</c>, RTX for a chosen primary, never RED), and the loops running on a real connection pair.
/// </summary>
public sealed partial class WebRtcPeerConnectionTests
{
    private const string Draft01Uri = "http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01";
    private const string V2Uri = "http://www.webrtc.org/experiments/rtp-hdrext/transport-wide-cc-02";
    private const string AbsSendTimeUri = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time";
    private const string AudioLevelUri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";
    private const string MidUri = "urn:ietf:params:rtp-hdrext:sdes:mid";

    private static readonly RtpCodecCapability[] OpusWithTransportCc =
    [
        new()
        {
            Kind = RtpMediaKind.Audio,
            MimeType = "audio/opus",
            ClockRate = 48000,
            Channels = 2,
            PayloadType = 111,
            SdpFmtpLine = "minptime=10;useinbandfec=1",
            RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc]
        },
        new() { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0, RtcpFeedback = [RtpRtcpFeedback.Nack, RtpRtcpFeedback.TransportCc] }
    ];

    private static WebRtcPeerConnectionOptions CongestionOptions(WebRtcFeedbackMechanism mechanism = WebRtcFeedbackMechanism.TransportCc, RtpCongestionOptions? congestion = null) => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Srtp = new SrtpProvider(),
        FormatRules = AudioSdpFormatRules.WithRtx,
        Codecs = new RtpCodecCapabilities { Audio = OpusWithTransportCc },
        BindAddress = IPAddress.Loopback,
        Transport = new WebRtcTransportOptions { FeedbackMechanism = mechanism, Congestion = congestion ?? new RtpCongestionOptions() }
    };

    /// <summary>A remote offer: Chrome's shape (an Opus section with the media lines given), for the answer rules.</summary>
    private static string RemoteOffer(int version, string payloads, params string[] mediaLines) => string.Join(
        "\r\n",
        [
            "v=0",
            "o=- 4611733057959812032 " + version + " IN IP4 127.0.0.1",
            "s=-",
            "t=0 0",
            "a=group:BUNDLE 0",
            "a=ice-ufrag:remoteUfrag",
            "a=ice-pwd:remotePasswordremotePassword",
            "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Range(0, 32).Select(i => i.ToString("X2", System.Globalization.CultureInfo.InvariantCulture))),
            "a=setup:actpass",
            "m=audio 9 UDP/TLS/RTP/SAVPF " + payloads,
            "c=IN IP4 0.0.0.0",
            "a=mid:0",
            "a=sendrecv",
            "a=rtcp-mux",
            "a=rtpmap:111 opus/48000/2",
            "a=fmtp:111 minptime=10;useinbandfec=1",
            "a=rtpmap:63 red/48000/2",
            "a=fmtp:63 111/111",
            .. mediaLines,
            "a=ssrc:3735928559 cname:chrome",
            "a=msid:- chromeTrack",
            string.Empty
        ]);

    private static async Task<(WebRtcPeerConnection Connection, string Answer)> AnswerAsync(string offer, WebRtcPeerConnectionOptions? options = null)
    {
        WebRtcPeerConnection connection = WebRtcPeerConnection.Create(options ?? CongestionOptions());
        WebRtcRemoteOfferResult remote = await connection.SetRemoteOfferAsync(offer);
        Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        return (connection, (await connection.CreateAnswerAsync()).Sdp);
    }

    // Only the lines that could name them: the CNAME and the ICE credentials are random, and now and then spell "Rtx".
    private static bool IsRtx(string line) => Regex.IsMatch(line, "^a=(rtpmap:[0-9]+ rtx/|fmtp:.*(rtx-time|apt)=)", RegexOptions.IgnoreCase);

    private static bool IsCcfb(string line) => Regex.IsMatch(line, "^a=rtcp-fb:.* ccfb");

    private static string[] Lines(string sdp) => sdp.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task TheOffer_CarriesTransportCcOnOpusAndTheDraft01Number_AndOffersNoOtherCongestionExtension()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(CongestionOptions());
        Add(connection);
        WebRtcLocalOffer offer = await connection.CreateOfferAsync();
        string[] lines = Lines(offer.Description.Sdp);

        Assert.Contains("a=rtcp-fb:111 transport-cc", lines);
        Assert.Contains("a=extmap:3 " + Draft01Uri, lines);

        // The connection answers -02 and abs-send-time, and RTX, but never asks for them; HPD keeps nack in its offer.
        Assert.Contains("a=rtcp-fb:111 nack", lines);
        Assert.DoesNotContain(lines, line => line.Contains(V2Uri, StringComparison.Ordinal) || line.Contains(AbsSendTimeUri, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => IsRtx(line) || IsCcfb(line) || line.StartsWith("a=ssrc-group", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithRfc8888_TheOfferCarriesAckCcfbOnEachCodecInstead_AndNoTransportCcOrSequenceNumber()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(CongestionOptions(WebRtcFeedbackMechanism.CongestionControlFeedback));
        Add(connection);
        WebRtcLocalOffer offer = await connection.CreateOfferAsync();
        string[] lines = Lines(offer.Description.Sdp);

        Assert.Contains("a=rtcp-fb:111 ack ccfb", lines);
        Assert.Contains("a=rtcp-fb:0 ack ccfb", lines);
        Assert.Contains("a=rtcp-fb:111 nack", lines);
        Assert.DoesNotContain(lines, line => line.Contains("transport-cc", StringComparison.Ordinal) || line.Contains(Draft01Uri, StringComparison.Ordinal) || line.Contains(V2Uri, StringComparison.Ordinal));
        Assert.Contains("a=extmap:1 " + AudioLevelUri, lines);
    }

    [Fact]
    public async Task TheCongestionOptions_ReachTheTransport()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(CongestionOptions(congestion: new RtpCongestionOptions { StartBitrate = 77_000, MaxBitrate = 90_000 }));
        Add(connection);

        // With a start rate and a maximum set, the target cannot exceed the maximum, and nothing has been measured.
        RtpBandwidthEstimate estimate = connection.Transport.Bandwidth;
        Assert.Equal(BandwidthState.NoFeedback, estimate.State);
        Assert.InRange(estimate.TargetBitrate, 1, 90_000);
        Assert.Null(connection.AvailableOutgoingBitrate);
    }

    [Fact]
    public async Task ADraft01Offer_IsAnsweredWithTransportCcAndTheOffersIds_AndAbsSendTimeWhenOffered()
    {
        string offer = RemoteOffer(
            2,
            "111 63",
            "a=rtcp-fb:111 transport-cc",
            "a=rtcp-fb:111 nack",
            "a=extmap:9 " + AudioLevelUri,
            "a=extmap:2 " + AbsSendTimeUri,
            "a=extmap:6 " + Draft01Uri,
            "a=extmap:12 " + MidUri);

        (WebRtcPeerConnection connection, string answer) = await AnswerAsync(offer);
        await using (connection)
        {
            string[] lines = Lines(answer);

            // RFC 8285 section 6: the answerer keeps the offerer's numbers, wherever its own default would be; RED stays unanswered.
            Assert.Contains("a=extmap:9 " + AudioLevelUri, lines);
            Assert.Contains("a=extmap:12 " + MidUri, lines);
            Assert.Contains("a=extmap:6 " + Draft01Uri, lines);
            Assert.Contains("a=extmap:2 " + AbsSendTimeUri, lines);
            Assert.Contains("a=rtcp-fb:111 transport-cc", lines);
            Assert.DoesNotContain(lines, line => line.StartsWith("a=rtpmap:63", StringComparison.Ordinal));
            Assert.StartsWith("m=audio 9 UDP/TLS/RTP/SAVPF 111", lines.Single(line => line.StartsWith("m=audio", StringComparison.Ordinal)), StringComparison.Ordinal);

            RtpHeaderExtension[] negotiated = [.. connection.Transceivers[0].Negotiation!.Extensions];
            Assert.Equal(6, negotiated.Single(e => e.Uri == Draft01Uri).Id);
            Assert.Equal(2, negotiated.Single(e => e.Uri == AbsSendTimeUri).Id);
        }
    }

    [Fact]
    public async Task ATransportWideCc02Offer_IsAnsweredWhenItIsOfferedAlone_AndDraft01WinsWhenBothAreOffered()
    {
        string alone = RemoteOffer(2, "111 63", "a=rtcp-fb:111 transport-cc", "a=extmap:5 " + V2Uri, "a=extmap:1 " + AudioLevelUri);
        (WebRtcPeerConnection first, string answerToV2) = await AnswerAsync(alone);
        await using (first)
        {
            Assert.Contains("a=extmap:5 " + V2Uri, Lines(answerToV2));
            Assert.DoesNotContain(Lines(answerToV2), line => line.Contains(Draft01Uri, StringComparison.Ordinal));
            Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumberV2, first.Transceivers[0].Negotiation!.Extensions.Single(e => e.Uri == V2Uri).Kind);
        }

        string both = RemoteOffer(2, "111 63", "a=rtcp-fb:111 transport-cc", "a=extmap:5 " + V2Uri, "a=extmap:3 " + Draft01Uri, "a=extmap:1 " + AudioLevelUri);
        (WebRtcPeerConnection second, string answerToBoth) = await AnswerAsync(both);
        await using (second)
        {
            Assert.Contains("a=extmap:3 " + Draft01Uri, Lines(answerToBoth));
            Assert.DoesNotContain(Lines(answerToBoth), line => line.Contains(V2Uri, StringComparison.Ordinal));
            Assert.DoesNotContain(second.Transceivers[0].Negotiation!.Extensions, e => e.Uri == V2Uri);
        }
    }

    [Fact]
    public async Task WhenBothMechanismsAreOffered_TheAnswerHasTransportCc_AndAReOfferKeepsWhatWasChosen()
    {
        string both = RemoteOffer(2, "111 63", "a=rtcp-fb:111 transport-cc", "a=rtcp-fb:111 ack ccfb", "a=extmap:3 " + Draft01Uri, "a=extmap:1 " + AudioLevelUri);
        (WebRtcPeerConnection first, string answer) = await AnswerAsync(both);
        await using (first)
        {
            Assert.Contains("a=rtcp-fb:111 transport-cc", Lines(answer));
            Assert.DoesNotContain(Lines(answer), IsCcfb);
        }

        // A connection whose first exchange settled on RFC 8888 stays with it when the re-offer adds transport-cc.
        string ccfbOnly = RemoteOffer(2, "111 63", "a=rtcp-fb:111 ack ccfb", "a=extmap:1 " + AudioLevelUri);
        (WebRtcPeerConnection kept, string firstAnswer) = await AnswerAsync(ccfbOnly);
        await using (kept)
        {
            Assert.Contains("a=rtcp-fb:111 ack ccfb", Lines(firstAnswer));
            Assert.DoesNotContain(Lines(firstAnswer), line => line.Contains("transport-cc", StringComparison.Ordinal));

            WebRtcRemoteOfferResult again = await kept.SetRemoteOfferAsync(RemoteOffer(3, "111 63", "a=rtcp-fb:111 transport-cc", "a=rtcp-fb:111 ack ccfb", "a=extmap:3 " + Draft01Uri, "a=extmap:1 " + AudioLevelUri));
            Assert.Equal(WebRtcSessionStatus.Success, again.Status);
            string[] second = Lines((await kept.CreateAnswerAsync()).Sdp);

            Assert.Contains("a=rtcp-fb:111 ack ccfb", second);
            Assert.DoesNotContain(second, line => line.Contains("transport-cc", StringComparison.Ordinal) || line.Contains(Draft01Uri, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ExtensionDirectionQualifiers_AreAnsweredAndDriveWhatTheTransceiverCanSendAndReceive()
    {
        string offer = RemoteOffer(
            2,
            "111 63",
            "a=rtcp-fb:111 transport-cc",
            "a=extmap:3/sendonly " + Draft01Uri,
            "a=extmap:1/recvonly " + AudioLevelUri,
            "a=extmap:4 " + MidUri);

        (WebRtcPeerConnection connection, string answer) = await AnswerAsync(offer);
        await using (connection)
        {
            string[] lines = Lines(answer);
            Assert.Contains("a=extmap:3/recvonly " + Draft01Uri, lines);
            Assert.Contains("a=extmap:1/sendonly " + AudioLevelUri, lines);

            RtpHeaderExtension[] negotiated = [.. connection.Transceivers[0].Negotiation!.Extensions];
            RtpHeaderExtension sequence = negotiated.Single(e => e.Uri == Draft01Uri);
            RtpHeaderExtension level = negotiated.Single(e => e.Uri == AudioLevelUri);
            Assert.Equal(RtpHeaderExtensionDirection.ReceiveOnly, sequence.Direction);
            Assert.Equal(RtpHeaderExtensionDirection.SendOnly, level.Direction);
            Assert.Equal(RtpHeaderExtensionDirection.SendReceive, negotiated.Single(e => e.Uri == MidUri).Direction);
        }
    }

    [Fact]
    public async Task AnOfferedRtx_IsAnsweredForAChosenPrimary_AndDroppedForAnotherOne_AndOurOfferHasNone()
    {
        string offer = RemoteOffer(
            2,
            "111 63 112 113 9",
            "a=rtcp-fb:111 nack",
            "a=rtpmap:112 rtx/48000/2",
            "a=fmtp:112 apt=111;rtx-time=3000",
            "a=rtpmap:9 G722/8000",
            "a=rtpmap:113 rtx/8000",
            "a=fmtp:113 apt=9",
            "a=extmap:1 " + AudioLevelUri);

        (WebRtcPeerConnection connection, string answer) = await AnswerAsync(offer);
        await using (connection)
        {
            string[] lines = Lines(answer);
            Assert.Contains("a=rtpmap:112 rtx/48000/2", lines);
            Assert.Contains("a=fmtp:112 apt=111;rtx-time=3000", lines);
            Assert.DoesNotContain(lines, line => line.StartsWith("a=rtpmap:113", StringComparison.Ordinal) || line.StartsWith("a=rtpmap:9 ", StringComparison.Ordinal));

            // The answer that negotiates RTX already names the stream it will be sent on (RFC 5576 section 4.2): the FID group and both sources.
            WebRtcTransceiver transceiver = connection.Transceivers[0];
            uint rtxSsrc = transceiver.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault();
            Assert.NotEqual(0u, rtxSsrc);
            Assert.NotEqual(transceiver.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), rtxSsrc);
            Assert.Equal(rtxSsrc, transceiver.Sender.GetParameters().Encodings[0].RtxSsrc);
            Assert.Contains("a=ssrc-group:FID " + transceiver.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault() + " " + rtxSsrc, lines);
            Assert.Contains(lines, line => Regex.IsMatch(line, "^a=ssrc:" + transceiver.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault() + " cname:"));
            Assert.Contains(lines, line => Regex.IsMatch(line, "^a=ssrc:" + rtxSsrc + " cname:"));

            // A re-answer is the same in those lines, byte for byte.
            WebRtcRemoteOfferResult again = await connection.SetRemoteOfferAsync(offer.Replace(" 2 IN IP4", " 3 IN IP4", StringComparison.Ordinal));
            Assert.Equal(WebRtcSessionStatus.Success, again.Status);
            string[] reanswer = Lines((await connection.CreateAnswerAsync()).Sdp);
            Assert.Equal(SourceLines(lines), SourceLines(reanswer));
            Assert.Equal(rtxSsrc, transceiver.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
        }

        // Audio offers carry no RTX, and the group is never written without it.
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(CongestionOptions());
        Add(offerer);
        string[] ours = Lines((await offerer.CreateOfferAsync()).Description.Sdp);
        Assert.DoesNotContain(ours, line => IsRtx(line) || line.StartsWith("a=ssrc-group", StringComparison.Ordinal));
    }

    private static string[] SourceLines(string[] lines) =>
        [.. lines.Where(static line => line.StartsWith("a=ssrc", StringComparison.Ordinal) || line.StartsWith("a=msid", StringComparison.Ordinal))];

    [Fact]
    public async Task TheFirstAnswerThatNegotiatesRtx_NamesBothSourcesWithTheirCnameAndMsid()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(CongestionOptions());
        WebRtcTransceiver added = connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.SendRecv, StreamIds = ["stream"], TrackId = "track" });
        string offer = RemoteOffer(2, "111 63 112", "a=rtcp-fb:111 nack", "a=rtpmap:112 rtx/48000/2", "a=fmtp:112 apt=111", "a=extmap:1 " + AudioLevelUri);
        Assert.Equal(WebRtcSessionStatus.Success, (await connection.SetRemoteOfferAsync(offer)).Status);

        string[] lines = Lines((await connection.CreateAnswerAsync()).Sdp);

        Assert.Same(added, connection.Transceivers[0]);
        uint media = added.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault();
        uint rtx = added.Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault();
        Assert.NotEqual(0u, rtx);
        Assert.Contains("a=ssrc-group:FID " + media + " " + rtx, lines);
        foreach (uint ssrc in new[] { media, rtx })
        {
            Assert.Contains(lines, line => Regex.IsMatch(line, "^a=ssrc:" + ssrc + " cname:"));
            Assert.Contains("a=ssrc:" + ssrc + " msid:stream track", lines);
        }
    }

    [Theory]
    [InlineData("a=rtcp-fb:111 nack", false)]          // RTX is not offered
    [InlineData("a=rtcp-fb:111 transport-cc", true)]   // RTX is offered, but the codec has no nack: it would never be sent
    public async Task AnAnswerWithoutNegotiatedRtx_CarriesNeitherTheGroupNorTheRtxSource(string feedback, bool offerRtx)
    {
        string offer = offerRtx
            ? RemoteOffer(2, "111 63 112", feedback, "a=extmap:3 " + Draft01Uri, "a=rtpmap:112 rtx/48000/2", "a=fmtp:112 apt=111")
            : RemoteOffer(2, "111 63", feedback, "a=extmap:1 " + AudioLevelUri);

        (WebRtcPeerConnection connection, string answer) = await AnswerAsync(offer);
        await using (connection)
        {
            string[] lines = Lines(answer);
            Assert.Equal(0u, connection.Transceivers[0].Sender.CurrentEncoding(0).RtxSsrc.GetValueOrDefault());
            Assert.DoesNotContain(lines, line => line.StartsWith("a=ssrc-group", StringComparison.Ordinal));
            Assert.Single(lines, line => line.StartsWith("a=ssrc:", StringComparison.Ordinal) && line.Contains("cname:", StringComparison.Ordinal));
        }
    }

    [OpusFact]
    public async Task TransportCcFeedbackFlowsBothWays_ForOpus_AndTheEstimateLeavesNoFeedback_WithoutPaddingOrProbes()
    {
        await using WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(CongestionOptions());
        await using WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(CongestionOptions());
        WebRtcTransceiver offered = Add(offerer);

        // Nothing is measured before feedback arrives: availableOutgoingBitrate is absent.
        Assert.Equal(BandwidthState.NoFeedback, offerer.Transport.Bandwidth.State);
        Assert.Null(offerer.AvailableOutgoingBitrate);

        await NegotiateAsync(offerer, answerer);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        WebRtcTransceiver answered = answerer.Transceivers[0];
        Assert.Equal(RtpHeaderExtensionKind.TransportSequenceNumber, offered.Negotiation!.Extensions.Single(e => e.Uri == Draft01Uri).Kind);

        IAudioCodecFactory codecs = RtpAudioCodec.Combine(RealtimeMediaDefaults.Codecs);
        var heardByOfferer = new PcmCapture();
        var heardByAnswerer = new PcmCapture();
        await using AudioPipeline first = StartPipeline(offered, codecs, heardByOfferer);
        await using AudioPipeline second = StartPipeline(answered, codecs, heardByAnswerer);
        Task toAnswerer = StreamToneAsync(first.OutboundAudio!, 500, 150);
        Task toOfferer = StreamToneAsync(second.OutboundAudio!, 700, 150);
        await Task.WhenAll(toAnswerer, toOfferer).WaitAsync(Timeout);
        await WaitUntilAsync(() => offerer.AvailableOutgoingBitrate is not null && answerer.AvailableOutgoingBitrate is not null);

        foreach (WebRtcPeerConnection side in new[] { offerer, answerer })
        {
            RtpBandwidthEstimate estimate = side.Transport.Bandwidth;
            RtpTransportStatistics statistics = side.Transport.Statistics;
            Assert.NotEqual(BandwidthState.NoFeedback, estimate.State);
            Assert.Equal(RtpFeedbackMechanism.TransportCc, estimate.FeedbackMechanism);
            Assert.Equal(estimate.TargetBitrate, side.AvailableOutgoingBitrate);
            Assert.True(statistics.FeedbackPacketsSent > 0, "no feedback was sent");
            Assert.True(statistics.FeedbackPacketsReceived > 0, "no feedback arrived");

            // An audio-only transport sends nothing but audio: no padding and no probes.
            Assert.Equal(0, statistics.PaddingPacketsSent);
            Assert.Equal(0, statistics.PaddingBytesSent);
            Assert.Equal(0, statistics.ProbeClustersSent);
        }

        Assert.True(Snr(heardByAnswerer.Samples(), 500) >= 30);
        Assert.True(Snr(heardByOfferer.Samples(), 700) >= 30);
    }
}
