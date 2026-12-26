#nullable enable

using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// What the peer connection does with transceivers and descriptions on the RTP transport (design sections 5 and 13): the offer's
/// <c>extmap-allow-mixed</c>, the remote-description checks, stopping and recycling, association, codec preferences, video refusal,
/// the header-extension registry, the sender's SSRC on a clock change, the SRTP replay window and the packet size.
/// </summary>
public sealed class WebRtcPeerConnectionNegotiationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly RtpCodecCapability Opus = new()
    {
        Kind = RtpMediaKind.Audio,
        MimeType = "audio/opus",
        ClockRate = 48000,
        Channels = 2,
        PayloadType = 111,
        SdpFmtpLine = "minptime=10;useinbandfec=1"
    };

    private static readonly RtpCodecCapability Pcmu = new() { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0 };

    private static readonly RtpCodecCapability TelephoneEvent = new() { Kind = RtpMediaKind.Audio, MimeType = "audio/telephone-event", ClockRate = 8000, PayloadType = 126, SdpFmtpLine = "0-15" };

    private const string SessionHeader = "v=0\r\no=- 4611733057959812032 2 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n";

    private const string Transport = "a=ice-ufrag:remoteUfrag\r\na=ice-pwd:remotePasswordremotePassword\r\na=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF\r\na=setup:actpass\r\n";

    private static string AudioSection(string mid, string payloads, string rtpmaps, string extmaps = "", string direction = "sendrecv", string extra = "") =>
        $"m=audio 9 UDP/TLS/RTP/SAVPF {payloads}\r\nc=IN IP4 0.0.0.0\r\na=mid:{mid}\r\na={direction}\r\na=rtcp-mux\r\n{rtpmaps}{extmaps}{extra}";

    private const string OpusMap = "a=rtpmap:111 opus/48000/2\r\n";

    private static WebRtcPeerConnectionOptions Detached(IReadOnlyList<RtpCodecCapability>? audio = null) => new()
    {
        Dtls = _ => throw new InvalidOperationException("The negotiation tests never connect."),
        Srtp = new WebRtcPeerConnectionSmokeTests.PlainProtectors(),
        FormatRules = AudioSdpFormatRules.Default,
        Codecs = new RtpCodecCapabilities { Audio = audio ?? [Opus, Pcmu] },
        BindAddress = System.Net.IPAddress.Loopback
    };

    private static WebRtcTransceiver Add(WebRtcPeerConnection connection, SdpMediaDirection direction = SdpMediaDirection.SendRecv) =>
        connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = direction });

    /// <summary>Two connections with certificates that each present to the other, and a stand-in for DTLS and SRTP.</summary>
    private sealed class Pair : IAsyncDisposable
    {
        private readonly X509Certificate2 offererCertificate = WebRtcPeerConnectionSmokeTests.Certificate("CN=offerer");
        private readonly X509Certificate2 answererCertificate = WebRtcPeerConnectionSmokeTests.Certificate("CN=answerer");

        private Pair(Func<X509Certificate2, X509Certificate2, WebRtcPeerConnectionOptions> options)
        {
            Offerer = WebRtcPeerConnection.Create(options(offererCertificate, answererCertificate));
            Answerer = WebRtcPeerConnection.Create(options(answererCertificate, offererCertificate));
        }

        public WebRtcPeerConnection Offerer { get; }

        public WebRtcPeerConnection Answerer { get; }

        public static Pair Create(
            IReadOnlyList<RtpCodecCapability>? audio = null,
            Func<WebRtcPeerConnectionOptions, WebRtcPeerConnectionOptions>? configure = null) =>
            new((own, peer) =>
            {
                WebRtcPeerConnectionOptions options = WebRtcPeerConnectionSmokeTests.Options(own, peer, null) with
                {
                    Codecs = new RtpCodecCapabilities { Audio = audio ?? [Opus, Pcmu] }
                };
                return configure is null ? options : configure(options);
            });

        /// <summary>Runs one exchange, offered by <paramref name="from"/>; every transceiver the other side gains sends and receives.</summary>
        public static async Task<(WebRtcLocalOffer Offer, WebRtcRemoteOfferResult Remote, WebRtcSessionDescription Answer)> ExchangeAsync(
            WebRtcPeerConnection from,
            WebRtcPeerConnection to)
        {
            WebRtcLocalOffer offer = await from.CreateOfferAsync();
            WebRtcRemoteOfferResult remote = await to.SetRemoteOfferAsync(offer.Description.Sdp);
            Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
            foreach (WebRtcTransceiver added in remote.Added)
            {
                added.Direction = SdpMediaDirection.SendRecv;
            }

            WebRtcSessionDescription answer = await to.CreateAnswerAsync();
            Assert.Equal(WebRtcSessionStatus.Success, await from.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
            return (offer, remote, answer);
        }

        public async Task ConnectAsync()
        {
            await Task.WhenAll(Offerer.WaitForGatheringCompleteAsync(), Answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
            await ExchangeAsync(Offerer, Answerer);
            await Task.WhenAll(Offerer.WaitForConnectedAsync(), Answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
        }

        public async ValueTask DisposeAsync()
        {
            await Offerer.DisposeAsync();
            await Answerer.DisposeAsync();
            offererCertificate.Dispose();
            answererCertificate.Dispose();
        }
    }

    [Fact]
    public async Task TheOffer_CarriesExtmapAllowMixedAtSessionLevel_AndTheAnswerOnlyWhenTheOfferDid()
    {
        await using WebRtcPeerConnection offering = WebRtcPeerConnection.Create(Detached());
        Add(offering);
        string offer = (await offering.CreateOfferAsync()).Description.Sdp;
        int firstSection = offer.IndexOf("\r\nm=", StringComparison.Ordinal);
        Assert.InRange(offer.IndexOf("\r\na=extmap-allow-mixed", StringComparison.Ordinal), 1, firstSection);

        string withoutMixed = SessionHeader + "a=group:BUNDLE 0\r\n" + Transport + AudioSection("0", "111", OpusMap);
        string withMixed = SessionHeader + "a=extmap-allow-mixed\r\na=group:BUNDLE 0\r\n" + Transport + AudioSection("0", "111", OpusMap);
        Assert.DoesNotContain("extmap-allow-mixed", await AnswerAsync(withoutMixed), StringComparison.Ordinal);
        Assert.Contains("\r\na=extmap-allow-mixed", await AnswerAsync(withMixed), StringComparison.Ordinal);
    }

    private static async Task<string> AnswerAsync(string offer)
    {
        await using WebRtcPeerConnection answering = WebRtcPeerConnection.Create(Detached());
        WebRtcRemoteOfferResult remote = await answering.SetRemoteOfferAsync(offer);
        Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        return (await answering.CreateAnswerAsync()).Sdp;
    }

    [Fact]
    public async Task ARemoteOffer_ThatGivesOneExtensionIdTwoMeanings_InOneBundle_IsRefused()
    {
        string offer = SessionHeader + "a=group:BUNDLE 0 1\r\n" + Transport +
            AudioSection("0", "111", OpusMap, "a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level\r\n") +
            AudioSection("1", "111", OpusMap, "a=extmap:1 urn:ietf:params:rtp-hdrext:sdes:mid\r\n");
        await using WebRtcPeerConnection answering = WebRtcPeerConnection.Create(Detached());

        WebRtcRemoteOfferResult remote = await answering.SetRemoteOfferAsync(offer);

        Assert.Equal(WebRtcSessionStatus.InvalidDescription, remote.Status);
        Assert.Empty(answering.Transceivers);
    }

    [Fact]
    public async Task ARemoteOffer_ThatNumbersTwoCodecsTheSame_InOneBundle_IsRefused_ButDifferentFormatParametersAreNot()
    {
        string clash = SessionHeader + "a=group:BUNDLE 0 1\r\n" + Transport +
            AudioSection("0", "111", OpusMap) +
            AudioSection("1", "111", "a=rtpmap:111 PCMU/8000\r\n");
        await using (WebRtcPeerConnection answering = WebRtcPeerConnection.Create(Detached()))
        {
            Assert.Equal(WebRtcSessionStatus.InvalidDescription, (await answering.SetRemoteOfferAsync(clash)).Status);
        }

        // A server's answers carry encoder parameters per section (usedtx on the published one): the same codec, so the same number.
        string parameters = SessionHeader + "a=group:BUNDLE 0 1\r\n" + Transport +
            AudioSection("0", "111", OpusMap, extra: "a=fmtp:111 minptime=10;useinbandfec=1;usedtx=1\r\n") +
            AudioSection("1", "111", OpusMap, extra: "a=fmtp:111 minptime=10;useinbandfec=1\r\n");
        await using (WebRtcPeerConnection answering = WebRtcPeerConnection.Create(Detached()))
        {
            Assert.Equal(WebRtcSessionStatus.Success, (await answering.SetRemoteOfferAsync(parameters)).Status);
        }
    }

    [Fact]
    public async Task ARemoteAnswer_ThatChoosesACodecTheOfferDidNotMake_IsRefused()
    {
        await using Pair pair = Pair.Create();
        Add(pair.Offerer);
        await Task.WhenAll(pair.Offerer.WaitForGatheringCompleteAsync(), pair.Answerer.WaitForGatheringCompleteAsync()).WaitAsync(Timeout);
        WebRtcLocalOffer offer = await pair.Offerer.CreateOfferAsync();
        WebRtcRemoteOfferResult remote = await pair.Answerer.SetRemoteOfferAsync(offer.Description.Sdp);
        remote.Added[0].Direction = SdpMediaDirection.SendRecv;
        string answer = (await pair.Answerer.CreateAnswerAsync()).Sdp;

        string forged = Regex.Replace(answer, @"m=audio 9 UDP/TLS/RTP/SAVPF[^\r]*", "m=audio 9 UDP/TLS/RTP/SAVPF 99") + "a=rtpmap:99 G722/8000\r\n";
        Assert.NotEqual(answer, forged);

        Assert.Equal(WebRtcSessionStatus.InvalidDescription, await pair.Offerer.SetRemoteAnswerAsync(forged, offer.OfferId));
        Assert.Equal(WebRtcSessionStatus.Success, await pair.Offerer.SetRemoteAnswerAsync(answer, offer.OfferId));
    }

    [Fact]
    public async Task AStoppedTransceiver_IsRejectedByTheNextExchange_ThenItsSectionIsRecycledByANewOne()
    {
        await using Pair pair = Pair.Create();
        WebRtcTransceiver first = Add(pair.Offerer);
        WebRtcTransceiver kept = Add(pair.Offerer);
        await pair.ConnectAsync();
        WebRtcTransceiver remoteFirst = pair.Answerer.Transceivers.Single(t => t.Mid == first.Mid);

        first.Stop();
        Assert.True(first.IsStopping);
        Assert.False(first.IsStopped);

        // The exchange that rejects the section ends the transceiver on both sides.
        (WebRtcLocalOffer rejecting, _, _) = await Pair.ExchangeAsync(pair.Offerer, pair.Answerer);
        Assert.Matches(@"m=audio 0 ", rejecting.Description.Sdp);
        Assert.True(first.IsStopped);
        Assert.True(remoteFirst.IsStopped);

        // A transceiver added afterwards takes the rejected section's place: two m-sections, both live, and a new mid.
        Assert.False(kept.IsStopped);
        WebRtcTransceiver second = Add(pair.Offerer);
        WebRtcLocalOffer recycling = await pair.Offerer.CreateOfferAsync();
        Assert.Equal(2, Regex.Matches(recycling.Description.Sdp, "m=audio").Count);
        Assert.DoesNotMatch(@"m=audio 0 ", recycling.Description.Sdp);
        Assert.NotEqual(first.Mid, second.Mid);
        Assert.Contains($"a=mid:{second.Mid}", recycling.Description.Sdp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoppingATransceiverNeverOffered_RemovesItAtOnce()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Detached());
        WebRtcTransceiver kept = Add(connection);
        WebRtcTransceiver removed = Add(connection);

        removed.Stop();

        Assert.True(removed.IsStopped);
        Assert.Equal([kept], connection.Transceivers);
        string offer = (await connection.CreateOfferAsync()).Description.Sdp;
        Assert.Single(Regex.Matches(offer, "m=audio"));
        Assert.DoesNotContain($"a=mid:{removed.Mid}\r\n", offer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOfferedSection_TakesATransceiverTheApplicationAdded_InsteadOfCreatingOne()
    {
        await using WebRtcPeerConnection answering = WebRtcPeerConnection.Create(Detached());
        WebRtcTransceiver mine = Add(answering);
        Assert.Equal("0", mine.Mid);
        string offer = SessionHeader + "a=group:BUNDLE audio-7\r\n" + Transport + AudioSection("audio-7", "111", OpusMap);

        WebRtcRemoteOfferResult remote = await answering.SetRemoteOfferAsync(offer);

        Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
        Assert.Empty(remote.Added);
        Assert.Same(mine, Assert.Single(answering.Transceivers));
        Assert.Equal("audio-7", mine.Mid);
        string answer = (await answering.CreateAnswerAsync()).Sdp;
        Assert.Contains("a=mid:audio-7", answer, StringComparison.Ordinal);
        Assert.Contains("a=sendrecv", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetCodecPreferences_OrdersTheOffer_AndRefusesCodecsTheConnectionDoesNotHave()
    {
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Detached([Opus, Pcmu, TelephoneEvent]));
        WebRtcTransceiver transceiver = Add(connection);

        transceiver.SetCodecPreferences([Pcmu, Opus]);
        string offer = (await connection.CreateOfferAsync()).Description.Sdp;
        Assert.Matches(@"m=audio 9 UDP/TLS/RTP/SAVPF 0 111", offer);

        Assert.Throws<ArgumentException>(() => transceiver.SetCodecPreferences([new RtpCodecCapability { Kind = RtpMediaKind.Audio, MimeType = "audio/G722", ClockRate = 8000 }]));
        Assert.Throws<ArgumentException>(() => transceiver.SetCodecPreferences([TelephoneEvent]));
        transceiver.SetCodecPreferences([]);
    }

    [Fact]
    public async Task AVideoSection_IsAnsweredWithPortZero_AndItsTransceiverSaysWhy()
    {
        string offer = SessionHeader + "a=group:BUNDLE 0 1\r\n" + Transport +
            "m=video 9 UDP/TLS/RTP/SAVPF 96\r\nc=IN IP4 0.0.0.0\r\na=mid:0\r\na=sendrecv\r\na=rtcp-mux\r\na=rtpmap:96 VP8/90000\r\n" +
            AudioSection("1", "111", OpusMap);
        await using WebRtcPeerConnection answering = WebRtcPeerConnection.Create(Detached());

        WebRtcRemoteOfferResult remote = await answering.SetRemoteOfferAsync(offer);
        foreach (WebRtcTransceiver added in remote.Added.Where(t => t.Kind == RtpMediaKind.Audio))
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        WebRtcTransceiver video = Assert.Single(remote.Added, t => t.Kind == RtpMediaKind.Video);
        Assert.Equal(WebRtcRejectionReason.NoCommonCodec, video.RejectionReason);
        Assert.Throws<InvalidOperationException>(() => video.Sender);
        Assert.Throws<InvalidOperationException>(() => video.Receiver);

        string answer = (await answering.CreateAnswerAsync()).Sdp;
        Assert.Matches(@"m=video 0 ", answer);
        Assert.Matches(@"m=audio 9 ", answer);
        Assert.Contains("a=group:BUNDLE 1", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Video_NeedsVideoCodecs_InTheirOwnList()
    {
        RtpCodecCapability vp8 = new() { Kind = RtpMediaKind.Video, MimeType = "video/VP8", ClockRate = 90000 };
        WebRtcPeerConnectionOptions options = Detached() with { Codecs = new RtpCodecCapabilities { Audio = [Opus], Video = [vp8] } };
        await using (WebRtcPeerConnection video = WebRtcPeerConnection.Create(options))
        {
            Assert.Equal(RtpMediaKind.Video, video.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Video }).Kind);
        }

        Assert.Throws<ArgumentException>(() => WebRtcPeerConnection.Create(Detached([vp8])));

        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Detached());
        NotSupportedException refused = Assert.Throws<NotSupportedException>(() => connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Video }));
        Assert.Contains("no codecs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHeaderExtensionRegistry_RefusesAnExtensionListedTwice()
    {
        WebRtcPeerConnectionOptions options = Detached() with
        {
            HeaderExtensions =
            [
                new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.AudioLevelUri },
                new RtpHeaderExtensionCapability { Uri = RtpHeaderExtension.AudioLevelUri }
            ]
        };

        Assert.Throws<ArgumentException>(() => WebRtcPeerConnection.Create(options));
    }

    [Fact]
    public async Task HeaderExtensionIds_AreOneSpaceForTheWholeBundle_AndStayTheSameOnTheNextOffer()
    {
        await using Pair pair = Pair.Create();
        Add(pair.Offerer);
        Add(pair.Offerer);
        await pair.ConnectAsync();

        (WebRtcLocalOffer second, _, _) = await Pair.ExchangeAsync(pair.Offerer, pair.Answerer);

        string[] extmaps = [.. Regex.Matches(second.Description.Sdp, @"a=extmap:(\d+) (\S+)").Select(match => match.Value)];
        Assert.Equal(extmaps.Length, extmaps.Distinct().Count() * 2);
        Assert.Contains("a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level", extmaps);
        Assert.Contains("a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid", extmaps);
        foreach (WebRtcTransceiver transceiver in pair.Offerer.Transceivers)
        {
            Assert.Equal(1, transceiver.Negotiation!.Extensions.Single(e => e.Uri == RtpHeaderExtension.AudioLevelUri).Id);
            Assert.Equal(4, transceiver.Negotiation.Extensions.Single(e => e.Uri == RtpHeaderExtension.MidUri).Id);
        }
    }

    [Fact]
    public async Task ACodecOfAnotherClockRate_GivesTheSenderANewSsrc_OnceItHasSent()
    {
        await using Pair pair = Pair.Create();
        WebRtcTransceiver local = Add(pair.Offerer);
        await pair.ConnectAsync();
        uint before = local.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault();
        local.Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[20], Timestamp = 960 });

        // The same clock keeps the SSRC; a codec at another clock rate starts a new one (RFC 3550 section 8.2: timestamps restart).
        await Pair.ExchangeAsync(pair.Offerer, pair.Answerer);
        Assert.Equal(before, local.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        local.SetCodecPreferences([Pcmu]);

        // Audio goes on during the exchange: a packet that is still queued when the answer is applied counts too.
        using var stop = new CancellationTokenSource();
        Task sending = Task.Run(() =>
        {
            for (uint timestamp = 1920; !stop.IsCancellationRequested; timestamp += 960)
            {
                local.Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[20], Timestamp = timestamp });
                Thread.SpinWait(200);
            }
        });
        await Pair.ExchangeAsync(pair.Offerer, pair.Answerer);
        await stop.CancelAsync();
        await sending;

        Assert.NotEqual(before, local.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault());
        Assert.Equal(8000, local.Sender.NegotiatedCodec!.ClockRate);
    }

    [Fact]
    public async Task MediaIsProtectedWithAReplayWindowOf1024_AndPacketsAreAtMost1200Bytes()
    {
        var provider = new RecordingProtectors();
        await using Pair pair = Pair.Create(configure: options => options with { Srtp = provider });
        WebRtcTransceiver local = Add(pair.Offerer);
        await pair.ConnectAsync();

        Assert.NotEmpty(provider.Windows);
        Assert.All(provider.Windows, window => Assert.Equal(1024, window));
        Assert.Equal(1200, pair.Offerer.Transport.MaxPacketSize);
        Assert.InRange(local.Sender.MaxPayloadSize, 1, 1200 - 12);
    }

    private sealed class RecordingProtectors : IWebRtcPacketProtectorFactoryProvider
    {
        private readonly List<int> windows = [];

        public int[] Windows
        {
            get
            {
                lock (windows)
                {
                    return [.. windows];
                }
            }
        }

        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize)
        {
            lock (windows)
            {
                windows.Add(replayWindowSize);
            }

            return new WebRtcPeerConnectionSmokeTests.PlainProtectors();
        }
    }
}
