#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Net;
using HPD.Audio.Rtp;
using HPD.Calls.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sdp;
using static HPD.Calls.Sip.Tests.SipTestKit;

namespace HPD.Calls.Sip.Tests;

/// <summary>
/// The SIP SDP profile against real-world and RFC offers: SIPSorcery's captured PBX and phone samples
/// (<c>sipsorcery/test/unit/net/SDP/SDPUnitTests.cs</c>), the RFC 3264 section 10 and RFC 4317 offers exactly as
/// the RFCs print them (answered as Bob, like the Bob's-view cases of <c>pjmedia/src/test/sdp_neg_test.c</c>), every hold form, offer-less
/// INVITE, early media, versioning, address types, and RTCP.
/// </summary>
public sealed class SipSdpProfileTests
{
    private static readonly SipMediaOptions Plain = new() { Sdes = SdesMode.Off };

    [Fact]
    public void Offer_WithSdes_AddsCryptoLinesInPreferenceOrder()
    {
        string offer = Negotiator(WithSdes).CreateOffer();

        Assert.Contains("m=audio 40000 RTP/AVP 0 8 101", BodyLines(offer));
        string[] crypto = CryptoLines(offer);
        Assert.Equal(3, crypto.Length);
        Assert.StartsWith("a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:", crypto[0], StringComparison.Ordinal);
        Assert.StartsWith("a=crypto:2 AES_256_CM_HMAC_SHA1_80 inline:", crypto[1], StringComparison.Ordinal);
        Assert.StartsWith("a=crypto:3 AES_CM_128_HMAC_SHA1_32 inline:", crypto[2], StringComparison.Ordinal);
        Assert.Equal(crypto, BodyLines(offer)[^3..]);
        ParseStrict(offer);
    }

    [Fact]
    public void Offer_HasTheSipShape()
    {
        SipSdpNegotiator negotiator = Negotiator();

        string offer = negotiator.CreateOffer();

        string[] lines = BodyLines(offer);
        Assert.Equal("v=0", lines[0]);
        Assert.Equal(
            [
                "s=HPD",
                "c=IN IP4 192.0.2.10",
                "t=0 0",
                "m=audio 40000 RTP/AVP 0 8 101",
                "a=sendrecv",
                "a=rtpmap:0 PCMU/8000",
                "a=rtpmap:8 PCMA/8000",
                "a=rtpmap:101 telephone-event/8000",
                "a=fmtp:101 0-15",
                "a=ptime:20",
                "a=rtcp:40001"
            ],
            lines[1..]);
        Assert.Empty(CryptoLines(offer));
        Assert.DoesNotContain(lines, line => line.StartsWith("a=mid", StringComparison.Ordinal) || line == "a=rtcp-mux");

        string origin = Origin(offer);
        Assert.Matches(@"^o=- \d+ 1 IN IP4 192\.0\.2\.10$", origin);
        Assert.Equal(negotiator.SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture), origin.Split(' ')[1]);
        Assert.True(negotiator.SessionId is > 0 and <= long.MaxValue);
        Assert.Equal(offer, negotiator.LocalDescription);
        ParseStrict(offer);
    }

    [Fact]
    public void Offer_RequiredUsesSavpAndOptionalExtrasAreWritten()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions
        {
            Sdes = SdesMode.Required,
            ComfortNoise = true,
            MaxPacketTime = TimeSpan.FromMilliseconds(40),
            OfferRtcpMux = true,
            OriginUserName = "hpd",
            SessionName = "Call Media"
        });

        string offer = negotiator.CreateOffer();

        Assert.Equal(["m=audio 40000 RTP/SAVP 0 8 101 13"], MediaLines(offer));
        Assert.Contains("a=rtpmap:13 CN/8000", Lines(offer));
        Assert.Contains("a=maxptime:40", Lines(offer));
        Assert.Contains("a=rtcp:40001", Lines(offer));
        Assert.Contains("a=rtcp-mux", Lines(offer));
        Assert.Contains("s=Call Media", Lines(offer));
        Assert.StartsWith("o=hpd ", Origin(offer), StringComparison.Ordinal);
        ParseStrict(offer);
    }

    [Fact]
    public void Offer_WithL16_AddsClockMatchedTelephoneEvents()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions
        {
            Sdes = SdesMode.Off,
            Codecs = [RtpAudioCodec.L16(16000), RtpAudioCodec.Pcmu()]
        });

        string offer = negotiator.CreateOffer();

        Assert.Equal(["m=audio 40000 RTP/AVP 96 0 101 97"], MediaLines(offer));
        Assert.Contains("a=rtpmap:96 L16/16000", Lines(offer));
        Assert.Contains("a=rtpmap:101 telephone-event/8000", Lines(offer));
        Assert.Contains("a=rtpmap:97 telephone-event/16000", Lines(offer));
        Assert.Contains("a=fmtp:97 0-15", Lines(offer));
    }

    [Fact]
    public void Offer_LeavesOutUnavailableCodecsAndFailsWithoutAny()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions
        {
            Sdes = SdesMode.Off,
            Codecs = [RtpAudioCodec.Pcmu() with { IsAvailable = static () => false }, RtpAudioCodec.Pcma()]
        });
        Assert.Equal(["m=audio 40000 RTP/AVP 8 101"], MediaLines(negotiator.CreateOffer()));

        SipSdpNegotiator none = Negotiator(new SipMediaOptions { Codecs = [RtpAudioCodec.Pcmu() with { IsAvailable = static () => false }] });
        Assert.Throws<InvalidOperationException>(() => none.CreateOffer());
    }

    // SIPSorcery SDPUnitTests.cs:44 (Asterisk): PCMU + telephone-event 0-16, silenceSupp, ptime:20.
    [Fact]
    public async Task Answer_AsteriskStyleOffer()
    {
        string offer = Sdp(
            "v=0",
            "o=root 3285 3285 IN IP4 10.0.0.4",
            "s=session",
            "c=IN IP4 10.0.0.4",
            "t=0 0",
            "m=audio 12228 RTP/AVP 0 101",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-16",
            "a=silenceSupp:off - - - -",
            "a=ptime:20",
            "a=sendrecv");
        SipSdpNegotiator negotiator = Negotiator(Plain);

        (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Equal(
            [
                "v=0",
                "s=HPD",
                "c=IN IP4 192.0.2.10",
                "t=0 0",
                "m=audio 40000 RTP/AVP 0 101",
                "a=sendrecv",
                "a=rtpmap:0 PCMU/8000",
                "a=rtpmap:101 telephone-event/8000",
                "a=fmtp:101 0-15",
                "a=ptime:20",
                "a=rtcp:40001"
            ],
            BodyLines(answer));
        ParseStrict(answer);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.4"), 12228), media.RemoteRtp);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.4"), 12229), media.RemoteRtcp);
        Assert.False(media.RtcpMux);
        Assert.Null(media.Srtp);
        Assert.Null(media.Suite);
        Assert.False(media.RemoteLegacyHold);
        Assert.Equal(TimeSpan.FromMilliseconds(20), media.SendPacketTime);
        Assert.Equal(0, media.MediaMap.PrimarySendPayloadType);
        Assert.Equal((byte)101, media.MediaMap.SendTelephoneEvent!.Value.PayloadType);
        Assert.Equal(SdpMediaDirection.SendRecv, media.MediaMap.LocalDirection);
        Assert.Equal(RtpAudioNegotiationRole.Answerer, media.MediaMap.Role);
        Assert.Equal(
            SipMediaChange.Remote | SipMediaChange.Direction | SipMediaChange.Codecs | SipMediaChange.Keys | SipMediaChange.Rtcp,
            media.Changes);
        Assert.Equal("session", negotiator.RemoteDescription!.Value.SessionName);
    }

    // SIPSorcery SDPUnitTests.cs:88 (Bria, indented lines, static payload types without rtpmap).
    [Fact]
    public async Task Answer_BriaOfferWithIndentedLines()
    {
        string offer = " v=0\r\no=- 5 2 IN IP4 10.1.1.2\r\n s=CounterPath Bria\r\nc=IN IP4 144.137.16.240\r\nt=0 0\r\n m=audio 34640 RTP/AVP 0 8 101\r\na=sendrecv\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-15\r\na=alt:1 1 : STu/ZtOu 7hiLQmUp 10.1.1.2 34640\r\n";

        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0 101"], MediaLines(answer));
        Assert.Contains("a=rtpmap:0 PCMU/8000", Lines(answer));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("144.137.16.240"), 34640), media.RemoteRtp);
    }

    // SIPSorcery SDPUnitTests.cs:168 (Cisco): media-level c=, a disabled video line, and a text line.
    [Fact]
    public async Task Answer_CiscoOfferRejectsVideoAndText()
    {
        string offer = Sdp(
            "v=0",
            "o=Cisco-SIPUA 6396 0 IN IP4 101.180.234.134",
            "s=SIP Call",
            "t=0 0",
            "m=audio 19586 RTP/AVP 0",
            "c=IN IP4 101.180.234.134",
            "a=rtpmap:0 PCMU/8000",
            "a=sendrecv",
            "m=video 0 RTP/AVP 96",
            "c=IN IP4 10.0.0.10",
            "m=text 11000 RTP/AVP 98 100",
            "a=rtpmap:98 t140/1000",
            "a=fmtp:100 98/98");

        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0", "m=video 0 RTP/AVP 96", "m=text 0 RTP/AVP 98 100"], MediaLines(answer));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("101.180.234.134"), 19586), media.RemoteRtp);
        Assert.Null(media.MediaMap.SendTelephoneEvent);
        Assert.Equal(3, Parse(answer).MediaSections.Length);
    }

    // SIPSorcery SDPUnitTests.cs:189: a fax call offers only T.38.
    [Fact]
    public async Task Answer_T38OnlyOfferIsNoAudio()
    {
        string offer = Sdp(
            "v=0",
            "o=OfficeMasterDirectSIP 806542878 806542879 IN IP4 10.2.0.110",
            "s=FOIP Call",
            "c=IN IP4 10.2.0.110",
            "t=0 0",
            "m=image 50594 udptl t38",
            "a=T38FaxRateManagement:transferredTCF",
            "a=T38FaxVersion:0");

        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator().AnswerAsync(offer));

        Assert.Equal(SipSdpFailure.NoAudio, failure.Failure);
    }

    [Fact]
    public async Task Answer_AudioWithT38RejectsTheImageLineKeepingItsToken()
    {
        string offer = PbxOffer() + "m=image 50594 udptl t38\r\na=T38FaxVersion:0\r\n";

        (string answer, _) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0 101", "m=image 0 udptl t38"], MediaLines(answer));
        string[] lines = Lines(answer);
        Assert.Equal(["m=image 0 udptl t38", "a=inactive"], lines[^2..]);
        SdpMediaSection image = ParseStrict(answer).MediaSections.Span[1];
        Assert.Equal(SdpMediaKind.Unknown, image.Kind);
        Assert.Equal("image", image.MediaToken);
    }

    // RFC 3264 section 10.1, Bob's view: Alice's offer exactly as the RFC prints it. The RFC's Bob accepts the
    // second video stream; this side has no video, so both video lines are rejected and keep their formats.
    [Fact]
    public async Task Answer_Rfc3264Section10_1()
    {
        string offer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844526 IN IP4 host.anywhere.com",
            "s=",
            "c=IN IP4 host.anywhere.com",
            "t=0 0",
            "m=audio 49170 RTP/AVP 0",
            "a=rtpmap:0 PCMU/8000",
            "m=video 51372 RTP/AVP 31",
            "a=rtpmap:31 H261/90000",
            "m=video 53000 RTP/AVP 32",
            "a=rtpmap:32 MPV/90000");
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off, ResolveHost = Resolver("host.anywhere.com", "198.51.100.7") });

        (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0", "m=video 0 RTP/AVP 31", "m=video 0 RTP/AVP 32"], MediaLines(answer));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 49170), media.RemoteRtp);
        ulong firstVersion = OriginVersion(answer);

        // The RFC's second offer, which moves the first audio stream to 65422 and adds a receive-only stream of
        // events. In the RFC Bob sends it; here the peer re-offers the same change (o= version 2890844527).
        string reOffer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844527 IN IP4 host.anywhere.com",
            "s=",
            "c=IN IP4 host.anywhere.com",
            "t=0 0",
            "m=audio 65422 RTP/AVP 0",
            "a=rtpmap:0 PCMU/8000",
            "m=video 0 RTP/AVP 31",
            "m=video 53000 RTP/AVP 32",
            "a=rtpmap:32 MPV/90000",
            "m=audio 51434 RTP/AVP 110",
            "a=rtpmap:110 telephone-events/8000",
            "a=recvonly");

        (string reAnswer, SipNegotiatedMedia reMedia) = await negotiator.AnswerAsync(reOffer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0", "m=video 0 RTP/AVP 31", "m=video 0 RTP/AVP 32", "m=audio 0 RTP/AVP 110"], MediaLines(reAnswer));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 65422), reMedia.RemoteRtp);
        Assert.Equal(SipMediaChange.Remote, reMedia.Changes);
        Assert.Equal(firstVersion + 1, OriginVersion(reAnswer));
    }

    // RFC 3264 section 10.2 (one of N codec selection), Bob's view: Alice's inactive offer and her updated offer
    // exactly as the RFC prints them. The RFC's Bob answers PCMU and G.723; this side has no G.723, so it answers
    // PCMU alone, and the updated offer, which locks the session to G.723, fails without touching the session.
    [Fact]
    public async Task Answer_Rfc3264Section10_2()
    {
        string offer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844526 IN IP4 host.anywhere.com",
            "s=",
            "c=IN IP4 host.anywhere.com",
            "t=0 0",
            "m=audio 62986 RTP/AVP 0 4 18",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:4 G723/8000",
            "a=rtpmap:18 G729/8000",
            "a=inactive");
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off, ResolveHost = Resolver("host.anywhere.com", "198.51.100.7") });

        (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0"], MediaLines(answer));
        Assert.Equal("a=inactive", Direction(answer));
        Assert.Equal(SdpMediaDirection.Inactive, media.MediaMap.LocalDirection);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.7"), 62986), media.RemoteRtp);

        string reOffer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844527 IN IP4 host.anywhere.com",
            "s=",
            "c=IN IP4 host.anywhere.com",
            "t=0 0",
            "m=audio 62986 RTP/AVP 4",
            "a=rtpmap:4 G723/8000",
            "a=sendrecv");
        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await negotiator.AnswerAsync(reOffer));

        Assert.Equal(SipSdpFailure.NoCommonCodec, failure.Failure);
        Assert.Same(media, negotiator.CurrentMedia);
        Assert.Equal(answer, negotiator.LocalDescription);
    }

    // RFC 4317 section 2.1 (Audio and Video 1), Bob's view: Alice's offer exactly as the RFC prints it. Like the
    // RFC's Bob, this side answers PCMU alone; it has no video, so the video line is rejected with its formats.
    [Fact]
    public async Task Answer_Rfc4317Section2_1()
    {
        string offer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844526 IN IP4 host.atlanta.example.com",
            "s=",
            "c=IN IP4 host.atlanta.example.com",
            "t=0 0",
            "m=audio 49170 RTP/AVP 0 8 97",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:8 PCMA/8000",
            "a=rtpmap:97 iLBC/8000",
            "m=video 51372 RTP/AVP 31 32",
            "a=rtpmap:31 H261/90000",
            "a=rtpmap:32 MPV/90000");
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off, ResolveHost = Resolver("host.atlanta.example.com", "192.0.2.101") });

        (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0", "m=video 0 RTP/AVP 31 32"], MediaLines(answer));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.101"), 49170), media.RemoteRtp);
    }

    // RFC 4317 section 2.4 (Two Audio Streams), Bob's view: Alice's offer exactly as the RFC prints it. The RFC's
    // Bob accepts both streams with iLBC; this side has no iLBC, accepts the first stream with PCMU, and rejects the
    // separate send-only telephone-event stream (one audio stream per call).
    [Fact]
    public async Task Answer_Rfc4317Section2_4RejectsTheSecondAudioLine()
    {
        string offer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844526 IN IP4 host.atlanta.example.com",
            "s=",
            "c=IN IP4 host.atlanta.example.com",
            "t=0 0",
            "m=audio 49170 RTP/AVP 0 97",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:97 iLBC/8000",
            "m=audio 49172 RTP/AVP 98",
            "a=rtpmap:98 telephone-event/8000",
            "a=sendonly");
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off, ResolveHost = Resolver("host.atlanta.example.com", "192.0.2.101") });

        (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0", "m=audio 0 RTP/AVP 98"], MediaLines(answer));
        Assert.Equal(SdpMediaDirection.SendRecv, media.MediaMap.LocalDirection);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.101"), 49170), media.RemoteRtp);
    }

    // RFC 4317 section 2.6 (Audio Only 1), Bob's view: Alice's offer exactly as the RFC prints it, PCMU on one
    // stream and iLBC with telephone-event on another. The RFC's Bob declines the first and accepts the second; this
    // side has no iLBC, so it accepts the first (PCMU, without telephone-event, which that stream does not offer)
    // and rejects the second, keeping its formats.
    [Fact]
    public async Task Answer_Rfc4317Section2_6AcceptsThePcmuStream()
    {
        string offer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844526 IN IP4 host.atlanta.example.com",
            "s=",
            "c=IN IP4 host.atlanta.example.com",
            "t=0 0",
            "m=audio 49170 RTP/AVP 0",
            "a=rtpmap:0 PCMU/8000",
            "m=audio 51372 RTP/AVP 97 101",
            "a=rtpmap:97 iLBC/8000",
            "a=rtpmap:101 telephone-event/8000");
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off, ResolveHost = Resolver("host.atlanta.example.com", "192.0.2.101") });

        (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0", "m=audio 0 RTP/AVP 97 101"], MediaLines(answer));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.101"), 49170), media.RemoteRtp);
        Assert.Null(media.MediaMap.SendTelephoneEvent);
    }

    // An offer that numbers telephone-event 98 (pjmedia sdp_neg_test.c:889-935 offers iLBC first, as here): the
    // answer and the media map use the remote's payload type.
    [Fact]
    public async Task Answer_UsesTheOfferedEventPayloadType()
    {
        string offer = Sdp(
            "v=0",
            "o=alice 2890844526 2890844526 IN IP4 192.0.2.101",
            "s=alice",
            "c=IN IP4 192.0.2.101",
            "t=0 0",
            "m=audio 49170 RTP/AVP 97 0 98",
            "a=rtpmap:97 iLBC/8000",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:98 telephone-event/8000");

        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/AVP 0 98"], MediaLines(answer));
        Assert.Contains("a=rtpmap:98 telephone-event/8000", Lines(answer));
        Assert.Contains("a=fmtp:98 0-15", Lines(answer));
        Assert.Equal((byte)98, media.MediaMap.SendTelephoneEvent!.Value.PayloadType);
    }

    [Fact]
    public async Task Answer_SingleCodecWithMatchingAuxiliaryFormats()
    {
        string offer = PbxOffer("RTP/AVP").Replace("m=audio 30000 RTP/AVP 0 8 101", "m=audio 30000 RTP/AVP 8 0 101 13", StringComparison.Ordinal);

        (string answer, _) = await Negotiator(Plain).AnswerAsync(offer);
        Assert.Equal(["m=audio 40000 RTP/AVP 0 101"], MediaLines(answer));

        (string withNoise, SipNegotiatedMedia media) = await Negotiator(Plain with { ComfortNoise = true }).AnswerAsync(offer);
        Assert.Equal(["m=audio 40000 RTP/AVP 0 101 13"], MediaLines(withNoise));
        Assert.Equal((byte)13, media.MediaMap.SendComfortNoisePayloadType);

        (string remoteOrder, _) = await Negotiator(Plain with { PreferRemoteCodecOrder = true }).AnswerAsync(offer);
        Assert.Equal(["m=audio 40000 RTP/AVP 8 101"], MediaLines(remoteOrder));

        (string multiple, _) = await Negotiator(Plain with { AnswerWithSingleCodec = false }).AnswerAsync(offer);
        Assert.Equal(["m=audio 40000 RTP/AVP 0 8 101"], MediaLines(multiple));

        (string noEvents, SipNegotiatedMedia noEventsMedia) = await Negotiator(Plain with { TelephoneEvents = false }).AnswerAsync(offer);
        Assert.Equal(["m=audio 40000 RTP/AVP 0"], MediaLines(noEvents));
        Assert.Null(noEventsMedia.MediaMap.SendTelephoneEvent);
    }

    [Fact]
    public async Task Answer_NoCommonCodecAndTelephoneEventAloneFail()
    {
        string g729 = PbxOffer().Replace("RTP/AVP 0 8 101", "RTP/AVP 18 101", StringComparison.Ordinal);
        SipSdpException noCodec = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(Plain).AnswerAsync(g729));
        Assert.Equal(SipSdpFailure.NoCommonCodec, noCodec.Failure);

        string eventsOnly = PbxOffer().Replace("RTP/AVP 0 8 101", "RTP/AVP 101", StringComparison.Ordinal);
        SipSdpException events = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(Plain).AnswerAsync(eventsOnly));
        Assert.Equal(SipSdpFailure.NoCommonCodec, events.Failure);
    }

    [Theory]
    [InlineData("RTP/AVP")]
    [InlineData("RTP/AVPF")]
    [InlineData("RTP/SAVP")]
    [InlineData("RTP/SAVPF")]
    public async Task Answer_KeepsTheOfferedProfile(string protocol)
    {
        string offer = protocol.Contains('S', StringComparison.Ordinal)
            ? PbxOffer(protocol, "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80))
            : PbxOffer(protocol);

        (string answer, _) = await Negotiator(WithSdes).AnswerAsync(offer);

        Assert.Equal([$"m=audio 40000 {protocol} 0 101"], MediaLines(answer));
    }

    [Theory]
    [InlineData("UDP/TLS/RTP/SAVP")]
    [InlineData("UDP/TLS/RTP/SAVPF")]
    [InlineData("TCP/RTP/AVP")]
    public async Task Answer_RejectsTransportsItDoesNotRun(string protocol)
    {
        string offer = PbxOffer(protocol);

        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator().AnswerAsync(offer));
        Assert.Equal(SipSdpFailure.UnsupportedTransport, failure.Failure);

        // With a usable audio line after it, the line is rejected with port 0 and the next one accepted.
        string both = offer + "m=audio 30010 RTP/AVP 0\r\nc=IN IP4 203.0.113.5\r\na=sendrecv\r\n";
        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(both);
        Assert.Equal([$"m=audio 0 {protocol} 0 8 101", "m=audio 40000 RTP/AVP 0"], MediaLines(answer));
        Assert.Equal(30010, media.RemoteRtp!.Port);
    }

    [Theory]
    [InlineData("c=IN IP4 233.252.0.1/127")]
    [InlineData("c=IN IP4 233.252.0.1")]
    [InlineData("c=IN IP6 ff15::101/3")]
    public async Task Answer_RejectsMulticast(string connection)
    {
        string offer = PbxOffer().Replace("c=IN IP4 203.0.113.5", connection, StringComparison.Ordinal);

        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(Plain).AnswerAsync(offer));

        Assert.Equal(SipSdpFailure.UnsupportedTransport, failure.Failure);
    }

    [Fact]
    public async Task Answer_MalformedAndMissingConnection()
    {
        SipSdpException malformed = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator().AnswerAsync("not sdp"));
        Assert.Equal(SipSdpFailure.Malformed, malformed.Failure);

        string noConnection = PbxOffer().Replace("c=IN IP4 203.0.113.5\r\n", string.Empty, StringComparison.Ordinal);
        SipSdpException missing = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(Plain).AnswerAsync(noConnection));
        Assert.Equal(SipSdpFailure.Malformed, missing.Failure);
    }

    public static TheoryData<string, string, SdpMediaDirection, bool> HoldForms => new()
    {
        // offer lines added, expected answer direction, expected local direction, legacy hold
        { "a=sendonly", "a=recvonly", SdpMediaDirection.RecvOnly, false },
        { "a=recvonly", "a=sendonly", SdpMediaDirection.SendOnly, false },
        { "a=inactive", "a=inactive", SdpMediaDirection.Inactive, false },
        { "a=sendrecv", "a=sendrecv", SdpMediaDirection.SendRecv, false }
    };

    [Theory]
    [MemberData(nameof(HoldForms))]
    public async Task Answer_MapsEveryHoldDirection(string offered, string answered, SdpMediaDirection local, bool legacyHold)
    {
        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(PbxOffer("RTP/AVP", offered));

        Assert.Equal(answered, Direction(answer));
        Assert.Equal(local, media.MediaMap.LocalDirection);
        Assert.Equal(legacyHold, media.RemoteLegacyHold);
        Assert.NotNull(media.RemoteRtp);
    }

    // SIPSorcery SDPUnitTests.cs:306-342: a session-level direction is inherited, and a media-level one overrides it.
    [Fact]
    public async Task Answer_SessionLevelDirectionIsInheritedAndOverridden()
    {
        string inherited = PbxOffer().Replace("t=0 0\r\n", "t=0 0\r\na=sendonly\r\n", StringComparison.Ordinal).Replace("a=sendrecv\r\n", string.Empty, StringComparison.Ordinal);
        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(inherited);
        Assert.Equal("a=recvonly", Direction(answer));
        Assert.Equal(SdpMediaDirection.RecvOnly, media.MediaMap.LocalDirection);

        string overridden = PbxOffer("RTP/AVP", "a=inactive").Replace("t=0 0\r\n", "t=0 0\r\na=recvonly\r\n", StringComparison.Ordinal);
        (string overriddenAnswer, _) = await Negotiator(Plain).AnswerAsync(overridden);
        Assert.Equal("a=inactive", Direction(overriddenAnswer));
    }

    [Theory]
    [InlineData("a=sendrecv", "a=recvonly", SdpMediaDirection.RecvOnly)]
    [InlineData("a=sendonly", "a=recvonly", SdpMediaDirection.RecvOnly)]
    [InlineData("a=recvonly", "a=inactive", SdpMediaDirection.Inactive)]
    [InlineData("a=inactive", "a=inactive", SdpMediaDirection.Inactive)]
    public async Task Answer_ZeroAddressHoldSuspendsSendingWhateverTheAttribute(string offered, string answered, SdpMediaDirection local)
    {
        string offer = PbxOffer("RTP/AVP", offered).Replace("c=IN IP4 203.0.113.5", "c=IN IP4 0.0.0.0", StringComparison.Ordinal);

        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(answered, Direction(answer));
        Assert.Contains("c=IN IP4 192.0.2.10", Lines(answer));
        Assert.Equal(local, media.MediaMap.LocalDirection);
        Assert.True(media.RemoteLegacyHold);
        Assert.Null(media.RemoteRtp);
        Assert.Null(media.RemoteRtcp);
    }

    [Fact]
    public async Task ReOffer_HoldAndResumeReportDirectionAndRemoteChanges()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        (string first, SipNegotiatedMedia active) = await negotiator.AnswerAsync(PbxOffer());

        (string held, SipNegotiatedMedia hold) = await negotiator.AnswerAsync(PbxOffer("RTP/AVP", "a=sendonly"));
        Assert.Equal(SipMediaChange.Direction, hold.Changes);
        Assert.Equal(OriginVersion(first) + 1, OriginVersion(held));

        string zero = PbxOffer().Replace("c=IN IP4 203.0.113.5", "c=IN IP4 0.0.0.0", StringComparison.Ordinal);
        (_, SipNegotiatedMedia legacy) = await negotiator.AnswerAsync(zero);
        Assert.Equal(SipMediaChange.Remote | SipMediaChange.Direction, legacy.Changes);

        (string resumed, SipNegotiatedMedia resume) = await negotiator.AnswerAsync(PbxOffer());
        Assert.Equal(SipMediaChange.Remote | SipMediaChange.Direction, resume.Changes);
        Assert.Equal(active.RemoteRtp, resume.RemoteRtp);
        Assert.Equal(BodyLines(first), BodyLines(resumed));
    }

    [Fact]
    public async Task ReOffer_PortZeroRemovesTheStream()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        (_, SipNegotiatedMedia active) = await negotiator.AnswerAsync(PbxOffer());

        string removedOffer = PbxOffer().Replace("m=audio 30000", "m=audio 0", StringComparison.Ordinal);
        (string answer, SipNegotiatedMedia removed) = await negotiator.AnswerAsync(removedOffer);

        Assert.Equal(["m=audio 0 RTP/AVP 0 8 101"], MediaLines(answer));
        Assert.Equal(SipMediaChange.Removed | SipMediaChange.Remote, removed.Changes);
        Assert.Null(removed.RemoteRtp);
        Assert.Same(active.MediaMap, removed.MediaMap);

        // An initial offer whose only audio line is disabled has no audio.
        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(Plain).AnswerAsync(removedOffer));
        Assert.Equal(SipSdpFailure.NoAudio, failure.Failure);
    }

    [Fact]
    public async Task ReOffer_UnchangedIsByteIdenticalWithNoChanges()
    {
        string offer = PbxOffer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80));
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        (string first, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        (string second, SipNegotiatedMedia again) = await negotiator.AnswerAsync(offer);

        Assert.Equal(first, second);
        Assert.Equal(SipMediaChange.None, again.Changes);
        Assert.True(media.Srtp!.Value.OutboundMasterKey.Span.SequenceEqual(again.Srtp!.Value.OutboundMasterKey.Span));
        Assert.Equal(media.MediaMap.Version, again.MediaMap.Version);
        Assert.Same(media.MediaMap.ReceiveFormats, again.MediaMap.ReceiveFormats);

        // A refresh with a new o= version but the same content still gets the same answer.
        string refreshed = offer.Replace("o=asterisk 1000 1000", "o=asterisk 1000 1001", StringComparison.Ordinal);
        (string third, SipNegotiatedMedia refresh) = await negotiator.AnswerAsync(refreshed);
        Assert.Equal(first, third);
        Assert.Equal(SipMediaChange.None, refresh.Changes);
    }

    [Fact]
    public void Offer_HoldFormsAndVersioning()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        string initial = negotiator.CreateOffer();
        Assert.Equal(1UL, OriginVersion(initial));
        Assert.Equal(1UL, OriginVersion(negotiator.CreateOffer()));
        Assert.Equal(initial, negotiator.CreateOffer());

        string hold = negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        Assert.Equal(2UL, OriginVersion(hold));
        Assert.Contains("c=IN IP4 192.0.2.10", Lines(hold));
        Assert.Equal("a=sendonly", Direction(hold));
        Assert.Equal(Origin(initial).Split(' ')[1], Origin(hold).Split(' ')[1]);

        string resume = negotiator.CreateOffer();
        Assert.Equal(3UL, OriginVersion(resume));
        Assert.Equal(BodyLines(initial), BodyLines(resume));

        SipSdpNegotiator legacy = Negotiator(Plain with { HoldStyle = SipHoldStyle.LegacyZeroAddress });
        legacy.CreateOffer();
        string legacyHold = legacy.CreateOffer(SdpMediaDirection.SendOnly);
        Assert.Contains("c=IN IP4 0.0.0.0", Lines(legacyHold));
        Assert.EndsWith("IN IP4 192.0.2.10", Origin(legacyHold), StringComparison.Ordinal);
        Assert.Equal("a=sendonly", Direction(legacyHold));
        Assert.Contains("c=IN IP4 0.0.0.0", Lines(legacy.CreateOffer(SdpMediaDirection.Inactive)));
        Assert.Contains("c=IN IP4 192.0.2.10", Lines(legacy.CreateOffer()));
    }

    [Fact]
    public async Task ApplyAnswer_HoldOfferAnsweredRecvOnly()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        negotiator.CreateOffer();
        await negotiator.ApplyAnswerAsync(PeerAnswer());

        negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        SipNegotiatedMedia hold = await negotiator.ApplyAnswerAsync(PeerAnswer("a=recvonly"));

        Assert.Equal(SdpMediaDirection.SendOnly, hold.MediaMap.LocalDirection);
        Assert.Equal(SipMediaChange.Direction, hold.Changes);

        // A peer that answers a sendonly offer with sendrecv still gets only what was offered.
        negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        SipNegotiatedMedia narrowed = await negotiator.ApplyAnswerAsync(PeerAnswer("a=sendrecv"));
        Assert.Equal(SdpMediaDirection.SendOnly, narrowed.MediaMap.LocalDirection);

        // Our legacy hold offer (c=0.0.0.0) means we receive nothing.
        SipSdpNegotiator legacy = Negotiator(Plain with { HoldStyle = SipHoldStyle.LegacyZeroAddress });
        legacy.CreateOffer(SdpMediaDirection.SendOnly);
        SipNegotiatedMedia legacyHold = await legacy.ApplyAnswerAsync(PeerAnswer("a=recvonly"));
        Assert.Equal(SdpMediaDirection.SendOnly, legacyHold.MediaMap.LocalDirection);
    }

    [Fact]
    public async Task ApplyAnswer_ZeroAddressAndPortZero()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        negotiator.CreateOffer();
        SipNegotiatedMedia zero = await negotiator.ApplyAnswerAsync(PeerAnswer().Replace("c=IN IP4 198.51.100.20", "c=IN IP4 0.0.0.0", StringComparison.Ordinal));
        Assert.True(zero.RemoteLegacyHold);
        Assert.Null(zero.RemoteRtp);
        Assert.Equal(SdpMediaDirection.RecvOnly, zero.MediaMap.LocalDirection);

        negotiator.CreateOffer();
        SipNegotiatedMedia removed = await negotiator.ApplyAnswerAsync(PeerAnswer().Replace("m=audio 50000", "m=audio 0", StringComparison.Ordinal));
        Assert.True((removed.Changes & SipMediaChange.Removed) != 0);

        SipSdpNegotiator fresh = Negotiator(Plain);
        fresh.CreateOffer();
        SipSdpException rejected = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await fresh.ApplyAnswerAsync(PeerAnswer().Replace("m=audio 50000", "m=audio 0", StringComparison.Ordinal)));
        Assert.Equal(SipSdpFailure.NoAudio, rejected.Failure);
    }

    [Fact]
    public async Task ApplyAnswer_MismatchedShapesAndNoOutstandingOffer()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await negotiator.ApplyAnswerAsync(PeerAnswer()));

        negotiator.CreateOffer();
        SipSdpException twoLines = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(PeerAnswer() + "m=video 0 RTP/AVP 96\r\n"));
        Assert.Equal(SipSdpFailure.AnswerMismatch, twoLines.Failure);

        SipSdpException video = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(PeerAnswer().Replace("m=audio", "m=video", StringComparison.Ordinal)));
        Assert.Equal(SipSdpFailure.AnswerMismatch, video.Failure);

        SipSdpException codec = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(PeerAnswer().Replace("RTP/AVP 0 101", "RTP/AVP 18", StringComparison.Ordinal)));
        Assert.Equal(SipSdpFailure.NoCommonCodec, codec.Failure);

        // The offer is still outstanding after failures; a good answer completes it.
        SipNegotiatedMedia media = await negotiator.ApplyAnswerAsync(PeerAnswer());
        Assert.Equal(RtpAudioNegotiationRole.Offerer, media.MediaMap.Role);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await negotiator.ApplyAnswerAsync(PeerAnswer()));
    }

    [Fact]
    public async Task OfferlessInvite_200OfferAndAckAnswer()
    {
        // The INVITE had no SDP: this side offers in the 200 OK and the peer answers in the ACK.
        SipSdpNegotiator callee = Negotiator(Plain);
        SipSdpNegotiator caller = Negotiator(Plain, "198.51.100.20", 50000);

        string offerIn200 = callee.CreateOffer();
        (string answerInAck, SipNegotiatedMedia callerMedia) = await caller.AnswerAsync(offerIn200);
        SipNegotiatedMedia calleeMedia = await callee.ApplyAnswerAsync(answerInAck);

        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.20"), 50000), calleeMedia.RemoteRtp);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 40000), callerMedia.RemoteRtp);
        Assert.Equal(RtpAudioNegotiationRole.Offerer, calleeMedia.MediaMap.Role);
        Assert.Equal(0, calleeMedia.MediaMap.PrimarySendPayloadType);
        Assert.Equal((byte)101, calleeMedia.MediaMap.SendTelephoneEvent!.Value.PayloadType);
    }

    [Fact]
    public async Task EarlyMedia_183Then200WithoutSdpKeepsTheProvisionalMedia()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        negotiator.CreateOffer();

        SipNegotiatedMedia early = await negotiator.ApplyAnswerAsync(PeerAnswer(), provisional: true);

        Assert.True(early.Provisional);
        Assert.Same(early, negotiator.CurrentMedia);

        // The 200 OK carries no SDP: the signaling does not call ApplyAnswerAsync, and the early media stays.
        // A later re-offer (hold) builds on it.
        string hold = negotiator.CreateOffer(SdpMediaDirection.SendOnly);
        Assert.Equal(2UL, OriginVersion(hold));
        SipNegotiatedMedia held = await negotiator.ApplyAnswerAsync(PeerAnswer("a=recvonly"));
        Assert.Equal(SipMediaChange.Direction, held.Changes);
        Assert.False(held.Provisional);
    }

    [Fact]
    public async Task EarlyMedia_183Then200WithTheSameSdpChangesNothing()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        negotiator.CreateOffer();
        await negotiator.ApplyAnswerAsync(PeerAnswer(), provisional: true);

        SipNegotiatedMedia final = await negotiator.ApplyAnswerAsync(PeerAnswer());

        Assert.False(final.Provisional);
        Assert.Equal(SipMediaChange.None, final.Changes);
    }

    [Fact]
    public async Task EarlyMedia_183Then200WithDifferentSdpReplacesIt()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain);
        negotiator.CreateOffer();
        SipNegotiatedMedia early = await negotiator.ApplyAnswerAsync(PeerAnswer(), provisional: true);

        // SIPSorcery issue 414: the 200 OK answers from another media server.
        string different = PeerAnswer()
            .Replace("c=IN IP4 198.51.100.20", "c=IN IP4 198.51.100.30", StringComparison.Ordinal)
            .Replace("RTP/AVP 0 101", "RTP/AVP 8 101", StringComparison.Ordinal)
            .Replace("a=rtpmap:0 PCMU/8000", "a=rtpmap:8 PCMA/8000", StringComparison.Ordinal);
        SipNegotiatedMedia final = await negotiator.ApplyAnswerAsync(different);

        Assert.Equal(SipMediaChange.Remote | SipMediaChange.Codecs, final.Changes);
        Assert.Equal(IPAddress.Parse("198.51.100.30"), final.RemoteRtp!.Address);
        Assert.Equal(8, final.MediaMap.PrimarySendPayloadType);
        Assert.NotEqual(early.MediaMap.Version, final.MediaMap.Version);
    }

    [Fact]
    public async Task ReOffer_KeepsTheNegotiatedPayloadTypeNumbers()
    {
        // The peer's offer numbered telephone-event 96; our later re-offer keeps 96 (RFC 3264 section 8.3.2).
        string offer = PbxOffer()
            .Replace("RTP/AVP 0 8 101", "RTP/AVP 0 96", StringComparison.Ordinal)
            .Replace("a=rtpmap:101 telephone-event/8000", "a=rtpmap:96 telephone-event/8000", StringComparison.Ordinal)
            .Replace("a=fmtp:101 0-16", "a=fmtp:96 0-15", StringComparison.Ordinal);
        SipSdpNegotiator negotiator = Negotiator(Plain);
        await negotiator.AnswerAsync(offer);

        string reOffer = negotiator.CreateOffer(SdpMediaDirection.SendOnly);

        Assert.Equal(["m=audio 40000 RTP/AVP 0 8 96"], MediaLines(reOffer));
        Assert.Contains("a=rtpmap:96 telephone-event/8000", Lines(reOffer));
    }

    [Theory]
    [InlineData(null, null, 20)]
    [InlineData("a=ptime:30", null, 30)]
    [InlineData("a=ptime:25", null, 30)]
    [InlineData("a=ptime:5", null, 10)]
    [InlineData("a=ptime:30", "a=maxptime:20", 20)]
    [InlineData("a=ptime:20.0", null, 20)]
    [InlineData("a=ptime:400", null, 170)]
    public async Task SendPacketTime_FollowsThePeerClamped(string? ptime, string? maxptime, int expected)
    {
        string offer = PbxOffer().Replace("a=ptime:20\r\n", string.Empty, StringComparison.Ordinal);
        foreach (string? line in new[] { ptime, maxptime })
        {
            if (line is not null)
            {
                offer = offer.Replace("a=sendrecv", line + "\r\na=sendrecv", StringComparison.Ordinal);
            }
        }

        (_, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(TimeSpan.FromMilliseconds(expected), media.SendPacketTime);
    }

    [Fact]
    public async Task SendPacketTime_SessionLevelPtimeApplies()
    {
        string offer = PbxOffer().Replace("a=ptime:20\r\n", string.Empty, StringComparison.Ordinal).Replace("t=0 0\r\n", "t=0 0\r\na=ptime:40\r\n", StringComparison.Ordinal);

        (_, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(TimeSpan.FromMilliseconds(40), media.SendPacketTime);
    }

    [Fact]
    public async Task Fqdn_ConnectionIsResolvedThroughResolveHost()
    {
        var asked = new List<string>();
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions
        {
            Sdes = SdesMode.Off,
            ResolveHost = (host, _) =>
            {
                asked.Add(host);
                return ValueTask.FromResult(new[] { IPAddress.Parse("2001:db8::5"), IPAddress.Parse("203.0.113.77") });
            }
        });
        string offer = PbxOffer().Replace("c=IN IP4 203.0.113.5", "c=IN IP4 pbx.example.net", StringComparison.Ordinal);

        (_, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Equal(["pbx.example.net"], asked);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.77"), 30000), media.RemoteRtp);

        SipSdpNegotiator failing = Negotiator(new SipMediaOptions
        {
            Sdes = SdesMode.Off,
            ResolveHost = (_, _) => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)
        });
        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await failing.AnswerAsync(offer));
        Assert.Equal(SipSdpFailure.UnsupportedTransport, failure.Failure);
        Assert.IsType<System.Net.Sockets.SocketException>(failure.InnerException);
    }

    [Fact]
    public async Task Ipv6_OfferAndAnswer()
    {
        SipSdpNegotiator negotiator = Negotiator(Plain, ip: "2001:db8::10");
        string offer = PbxOffer()
            .Replace("IN IP4 203.0.113.5", "IN IP6 2001:db8::1", StringComparison.Ordinal);

        (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

        Assert.Contains("c=IN IP6 2001:db8::10", Lines(answer));
        Assert.EndsWith("IN IP6 2001:db8::10", Origin(answer), StringComparison.Ordinal);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2001:db8::1"), 30000), media.RemoteRtp);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2001:db8::1"), 30001), media.RemoteRtcp);
        ParseStrict(answer);

        string zero = offer.Replace("c=IN IP6 2001:db8::1", "c=IN IP6 ::", StringComparison.Ordinal);
        (_, SipNegotiatedMedia hold) = await Negotiator(Plain, ip: "2001:db8::10").AnswerAsync(zero);
        Assert.True(hold.RemoteLegacyHold);

        SipSdpNegotiator legacy = Negotiator(Plain with { HoldStyle = SipHoldStyle.LegacyZeroAddress }, ip: "2001:db8::10");
        Assert.Contains("c=IN IP6 ::", Lines(legacy.CreateOffer(SdpMediaDirection.SendOnly)));

        // An IPv6 peer cannot reach IPv4 media.
        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(Plain).AnswerAsync(offer));
        Assert.Equal(SipSdpFailure.UnsupportedTransport, failure.Failure);
    }

    [Theory]
    [InlineData(null, "203.0.113.5", 30001)]
    [InlineData("a=rtcp:53020", "203.0.113.5", 53020)]
    [InlineData("a=rtcp:53020 IN IP4 126.16.64.4", "126.16.64.4", 53020)]
    public async Task RemoteRtcp_FollowsRfc3605(string? attribute, string address, int port)
    {
        string offer = attribute is null ? PbxOffer() : PbxOffer("RTP/AVP", attribute, "a=sendrecv");

        (_, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(offer);

        Assert.Equal(new IPEndPoint(IPAddress.Parse(address), port), media.RemoteRtcp);
    }

    [Fact]
    public async Task RtcpMux_AcceptedWhenOfferedAndAllowed()
    {
        (string answer, SipNegotiatedMedia media) = await Negotiator(Plain).AnswerAsync(PbxOffer("RTP/AVP", "a=rtcp-mux", "a=sendrecv"));
        Assert.Contains("a=rtcp-mux", Lines(answer));
        Assert.DoesNotContain(Lines(answer), line => line.StartsWith("a=rtcp:", StringComparison.Ordinal));
        Assert.True(media.RtcpMux);
        Assert.Null(media.RemoteRtcp);

        (string declined, SipNegotiatedMedia separate) = await Negotiator(Plain with { AcceptRtcpMux = false }).AnswerAsync(PbxOffer("RTP/AVP", "a=rtcp-mux", "a=sendrecv"));
        Assert.DoesNotContain("a=rtcp-mux", Lines(declined));
        Assert.Contains("a=rtcp:40001", Lines(declined));
        Assert.False(separate.RtcpMux);
        Assert.Equal(30001, separate.RemoteRtcp!.Port);
    }

    [Fact]
    public async Task RtcpMux_OfferedAndAnsweredOrDeclined()
    {
        SipSdpNegotiator accepting = Negotiator(Plain with { OfferRtcpMux = true });
        accepting.CreateOffer();
        SipNegotiatedMedia muxed = await accepting.ApplyAnswerAsync(PeerAnswer("a=rtcp-mux", "a=sendrecv"));
        Assert.True(muxed.RtcpMux);
        Assert.Null(muxed.RemoteRtcp);

        // Once in use, mux stays offered even though the options do not offer it on their own.
        SipSdpNegotiator kept = Negotiator(Plain);
        await kept.AnswerAsync(PbxOffer("RTP/AVP", "a=rtcp-mux", "a=sendrecv"));
        Assert.Contains("a=rtcp-mux", Lines(kept.CreateOffer()));

        SipSdpNegotiator declining = Negotiator(Plain with { OfferRtcpMux = true });
        declining.CreateOffer();
        SipNegotiatedMedia separate = await declining.ApplyAnswerAsync(PeerAnswer());
        Assert.False(separate.RtcpMux);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.20"), 50001), separate.RemoteRtcp);

        // An answer with mux to an offer without it keeps RTCP separate.
        SipSdpNegotiator unsolicited = Negotiator(Plain);
        unsolicited.CreateOffer();
        Assert.False((await unsolicited.ApplyAnswerAsync(PeerAnswer("a=rtcp-mux", "a=sendrecv"))).RtcpMux);
    }

    private static string PeerAnswer(params string[] extra)
    {
        var lines = new List<string>
        {
            "v=0",
            "o=peer 77 77 IN IP4 198.51.100.20",
            "s=peer",
            "c=IN IP4 198.51.100.20",
            "t=0 0",
            "m=audio 50000 RTP/AVP 0 101",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-15",
            "a=ptime:20"
        };
        lines.AddRange(extra);
        if (!extra.Any(line => line is "a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive"))
        {
            lines.Add("a=sendrecv");
        }

        return Sdp([.. lines]);
    }

    private static Func<string, CancellationToken, ValueTask<IPAddress[]>> Resolver(string host, string address) =>
        (name, _) =>
        {
            Assert.Equal(host, name);
            return ValueTask.FromResult(new[] { IPAddress.Parse(address) });
        };
}
