#nullable enable

using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Media.Sdp.Tests.Vectors;

/// <summary>
/// The auxiliary-format answer rules of <see cref="SdpMediaNegotiator.TryAnswer"/> with <see cref="AudioSdpFormatRules.Default"/> (pjmedia
/// sdp_neg.c:1643, 1715-1780), single-codec answers, and remote-order preference.
/// </summary>
public sealed class SdpAudioAnswerRuleTests
{
    // SIPSorcery SDPUnitTests.cs:482-528 (ParseChromeOfferSDPUnitTest), audio section: four telephone-event
    // clocks (48000, 32000, 16000, 8000) and three comfort-noise clocks.
    internal const string ChromeOffer = """
v=0
o=- 118981680356865692 3 IN IP4 127.0.0.1
s=-
c=IN IP4 192.168.11.50
t=0 0
a=group:BUNDLE 0
a=msid-semantic: WMS ZJChDbsCl9zy9kENxMxREmEpZqKfhy2AGtsZ
m=audio 61680 UDP/TLS/RTP/SAVPF 111 103 104 9 0 8 106 105 13 110 112 113 126
c=IN IP4 192.168.11.50
a=ice-ufrag:RsdO
a=ice-pwd:s7vuz5UHOQhh8kN0+U6k6VLb
a=fingerprint:sha-256 BE:31:7F:12:ED:29:5B:59:F3:0D:68:E4:F4:E5:3F:80:86:10:CE:A2:2A:A7:42:79:5A:CF:98:B6:E4:E1:ED:AA
a=candidate:1390596646 1 udp 1880747346 192.168.11.50 61680 typ host generation 0
a=end-of-candidates
a=mid:0
a=rtpmap:111 opus/48000/2
a=fmtp:111 minptime=10;useinbandfec=1
a=rtpmap:103 ISAC/16000
a=rtpmap:104 ISAC/32000
a=rtpmap:106 CN/32000
a=rtpmap:105 CN/16000
a=rtpmap:13 CN/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:112 telephone-event/32000
a=rtpmap:113 telephone-event/16000
a=rtpmap:126 telephone-event/8000
a=rtcp:9 IN IP4 0.0.0.0
a=ice-options:trickle
a=setup:actpass
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=msid:ZJChDbsCl9zy9kENxMxREmEpZqKfhy2AGtsZ eda73d03-71e1-4409-bc45-71b67a6175d4
a=rtcp-mux
a=rtcp-fb:111 transport-cc
a=ssrc:1676157391 cname:NBv/ONzaeuNdPp6L
a=sendrecv
""";

    private static readonly SdpRtpMap Opus = new() { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 };
    private static readonly SdpRtpMap Pcmu = new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 };
    private static readonly SdpRtpMap Pcma = new() { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000 };
    private static readonly SdpRtpMap Cn8000 = new() { PayloadType = 13, EncodingName = "CN", ClockRate = 8000 };

    [Fact]
    public void ChromeOffer_AnsweredWithOpus_KeepsOnlyTelephoneEvent48000()
    {
        SdpMediaSection offer = ParseAudio(ChromeOffer, tolerant: false);
        SdpMediaOfferOptions local = Local(
            [Opus, TelephoneEvent(110, 48000), TelephoneEvent(126, 8000)],
            [Fmtp(111, "minptime=10;useinbandfec=1"), Fmtp(110, "0-15"), Fmtp(126, "0-15")]);

        Assert.True(Answer(offer, local, "UDP/TLS/RTP/SAVPF", out SdpMediaSection answer));

        Assert.Equal([111, 110], answer.PayloadTypes.ToArray());
        Assert.Equal(48000, answer.RtpMaps.Span[1].ClockRate);
        Assert.Equal("telephone-event", answer.RtpMaps.Span[1].EncodingName);
        Assert.Equal("minptime=10;useinbandfec=1", FmtpOf(answer, 111));
        Assert.Equal("0-15", FmtpOf(answer, 110));
        Assert.Equal("0", answer.Mid);
    }

    [Fact]
    public void ChromeOffer_AnsweredWithPcmu_KeepsOnlyTelephoneEvent8000()
    {
        SdpMediaSection offer = ParseAudio(ChromeOffer, tolerant: false);
        SdpMediaOfferOptions local = Local(
            [Pcmu, TelephoneEvent(101, 8000), TelephoneEvent(110, 48000)],
            [Fmtp(101, "0-15"), Fmtp(110, "0-15")]);

        Assert.True(Answer(offer, local, "UDP/TLS/RTP/SAVPF", out SdpMediaSection answer));

        Assert.Equal([0, 126], answer.PayloadTypes.ToArray());
        Assert.Equal(8000, answer.RtpMaps.Span[1].ClockRate);
        Assert.Equal("0-15", FmtpOf(answer, 126));
    }

    [Fact]
    public void ChromeOffer_ComfortNoiseFollowsTheChosenCodecClock()
    {
        SdpMediaSection offer = ParseAudio(ChromeOffer, tolerant: false);

        Assert.True(Answer(offer, Local([Opus, Cn8000]), "UDP/TLS/RTP/SAVPF", out SdpMediaSection opusAnswer));
        Assert.Equal([111], opusAnswer.PayloadTypes.ToArray());

        Assert.True(Answer(offer, Local([Pcmu, Cn8000]), "UDP/TLS/RTP/SAVPF", out SdpMediaSection pcmuAnswer));
        Assert.Equal([0, 13], pcmuAnswer.PayloadTypes.ToArray());
        Assert.Equal("CN", pcmuAnswer.RtpMaps.Span[1].EncodingName);
    }

    [Fact]
    public void TelephoneEventAlone_GetsNoAnswer()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
m=audio 4000 RTP/AVP 101 13
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-15
""";
        SdpMediaSection offer = ParseAudio(Offer);

        Assert.False(Answer(offer, Local([Pcmu, TelephoneEvent(101, 8000), Cn8000]), "RTP/AVP", out _));
    }

    [Fact]
    public void OnlyAuxiliaryFormatsInCommon_GetsNoAnswer()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
m=audio 4000 RTP/AVP 8 101
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
""";
        SdpMediaSection offer = ParseAudio(Offer);

        Assert.False(Answer(offer, Local([Pcmu, TelephoneEvent(101, 8000)]), "RTP/AVP", out _));
    }

    [Fact]
    public void MismatchedTelephoneEventClock_FallsBackToTheFirstMatchedTelephoneEvent()
    {
        // Older Asterisk answers or offers Opus with telephone-event/8000 only (pjmedia sdp_neg.c:1771-1778).
        const string Offer = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
m=audio 4000 RTP/AVP 107 101
a=rtpmap:107 opus/48000/2
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-16
""";
        SdpMediaSection offer = ParseAudio(Offer);
        SdpMediaOfferOptions local = Local([Opus, TelephoneEvent(110, 48000), TelephoneEvent(126, 8000)]);

        Assert.True(Answer(offer, local, "RTP/AVP", out SdpMediaSection answer));

        Assert.Equal([107, 101], answer.PayloadTypes.ToArray());
        Assert.Equal(8000, answer.RtpMaps.Span[1].ClockRate);
        Assert.Equal("0-15", FmtpOf(answer, 101));
    }

    [Theory]
    [InlineData("0-16", "0-15", "0-15")]
    [InlineData("0-15,66,70-72", "0-255", "0-15,66,70-72")]
    [InlineData(null, "0-15", "0-15")]
    [InlineData("0-15", null, "0-15")]
    [InlineData("0-11, 12-15 ,16", "0-16", "0-16")]
    [InlineData("1,3,5", "0-3", "1,3")]
    [InlineData("70-72,66", "66,71", "66,71")]
    [InlineData("garbage", "0-15", "0-15")]
    [InlineData("300-400,5", "0-15", "5")]
    [InlineData("12-10,7", "0-15", "7")]
    public void TelephoneEventFmtp_IsTheIntersectionOfTheEventSets(string? offered, string? localEvents, string expected)
    {
        SdpMediaSection offer = PcmuWithTelephoneEvent(offered);
        SdpFmtp[] fmtps = localEvents is null ? [] : [Fmtp(101, localEvents)];

        Assert.True(Answer(offer, Local([Pcmu, TelephoneEvent(101, 8000)], fmtps), "RTP/AVP", out SdpMediaSection answer));

        Assert.Equal([0, 96], answer.PayloadTypes.ToArray());
        Assert.Equal(expected, FmtpOf(answer, 96));
    }

    [Fact]
    public void TelephoneEvent_WithNoEventsInCommon_IsDroppedButTheCodecIsAnswered()
    {
        SdpMediaSection offer = PcmuWithTelephoneEvent("16");

        Assert.True(Answer(offer, Local([Pcmu, TelephoneEvent(101, 8000)], [Fmtp(101, "0-15")]), "RTP/AVP", out SdpMediaSection answer));

        Assert.Equal([0], answer.PayloadTypes.ToArray());
        Assert.Empty(answer.Fmtps.ToArray());
    }

    [Fact]
    public void DuplicateTelephoneEventClock_KeepsOnlyTheFirstMatch()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
m=audio 4000 RTP/AVP 0 101 96
a=rtpmap:101 telephone-event/8000
a=rtpmap:96 telephone-event/8000
""";
        SdpMediaSection offer = ParseAudio(Offer);

        Assert.True(Answer(offer, Local([Pcmu, TelephoneEvent(101, 8000)]), "RTP/AVP", out SdpMediaSection answer));
        Assert.Equal([0, 101], answer.PayloadTypes.ToArray());

        Assert.True(Answer(offer, Local([Pcmu, TelephoneEvent(101, 8000)]), "RTP/AVP", out SdpMediaSection remoteOrderAnswer, new SdpAnswerPolicy { PreferRemoteOrder = true }));
        Assert.Equal([0, 101], remoteOrderAnswer.PayloadTypes.ToArray());
    }

    [Fact]
    public void Redundancy_IsNeverAnsweredAndIsNotACodec()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
m=audio 4000 RTP/AVP 63 111
a=rtpmap:63 red/48000/2
a=fmtp:63 111/111
a=rtpmap:111 opus/48000/2
""";
        SdpMediaSection offer = ParseAudio(Offer);
        var red = new SdpRtpMap { PayloadType = 63, EncodingName = "red", ClockRate = 48000, ChannelCount = 2 };

        Assert.True(Answer(offer, Local([red, Opus]), "RTP/AVP", out SdpMediaSection answer));
        Assert.Equal([111], answer.PayloadTypes.ToArray());
        Assert.False(Answer(offer, Local([red, Pcmu]), "RTP/AVP", out _));
    }

    [Fact]
    public void SingleCodec_KeepsTheFirstLocalCodecAndItsTelephoneEvent()
    {
        SdpMediaSection offer = ParseAudio(AsteriskStyleOffer("0 8 101"));
        SdpMediaOfferOptions local = Local([Pcma, Pcmu, TelephoneEvent(101, 8000)], [Fmtp(101, "0-15")]);

        Assert.True(Answer(offer, local, "RTP/AVP", out SdpMediaSection answer, new SdpAnswerPolicy { SingleCodec = true }));

        Assert.Equal([8, 101], answer.PayloadTypes.ToArray());
        Assert.Equal("0-15", FmtpOf(answer, 101));
    }

    [Fact]
    public void SingleCodec_WithRemoteOrder_KeepsTheOfferersFirstCodec()
    {
        SdpMediaSection offer = ParseAudio(AsteriskStyleOffer("0 8 101"));
        SdpMediaOfferOptions local = Local([Pcma, Pcmu, TelephoneEvent(101, 8000)]);

        Assert.True(Answer(offer, local, "RTP/AVP", out SdpMediaSection answer, new SdpAnswerPolicy { SingleCodec = true, PreferRemoteOrder = true }));

        Assert.Equal([0, 101], answer.PayloadTypes.ToArray());
    }

    [Fact]
    public void MultipleCodecs_FollowLocalOrderByDefaultAndRemoteOrderWhenAsked()
    {
        SdpMediaSection offer = ParseAudio(AsteriskStyleOffer("0 8 101"));
        SdpMediaOfferOptions local = Local([Pcma, Pcmu, TelephoneEvent(101, 8000)]);

        Assert.True(Answer(offer, local, "RTP/AVP", out SdpMediaSection localOrder));
        Assert.Equal([8, 0, 101], localOrder.PayloadTypes.ToArray());

        Assert.True(Answer(offer, local, "RTP/AVP", out SdpMediaSection remoteOrder, new SdpAnswerPolicy { PreferRemoteOrder = true }));
        Assert.Equal([0, 8, 101], remoteOrder.PayloadTypes.ToArray());
    }

    [Fact]
    public void SingleCodec_SkipsAnOfferedCodecTheLocalSideLacks()
    {
        // The single kept codec is the first that matches, not the first offered.
        SdpMediaSection offer = ParseAudio(AsteriskStyleOffer("18 8 0 101", "a=rtpmap:18 G729/8000"));
        SdpMediaOfferOptions local = Local([Pcmu, Pcma, TelephoneEvent(101, 8000)]);

        Assert.True(Answer(offer, local, "RTP/AVP", out SdpMediaSection answer, new SdpAnswerPolicy { SingleCodec = true, PreferRemoteOrder = true }));

        Assert.Equal([8, 101], answer.PayloadTypes.ToArray());
    }

    [Fact]
    public void AsteriskOffer_IsAnsweredWithPcmuAndTheIntersectedEvents()
    {
        // SIPSorcery SDPUnitTests.cs:44: Asterisk offers 0-16 (flash included); we answer the events we handle.
        const string Offer =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\n" +
            "m=audio 12228 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n" +
            "a=fmtp:101 0-16\r\na=silenceSupp:off - - - -\r\na=ptime:20\r\na=sendrecv";
        SdpMediaSection offer = ParseAudio(Offer);
        SdpMediaOfferOptions local = Local([Pcmu, Pcma, TelephoneEvent(101, 8000)], [Fmtp(101, "0-15")]) with { Mid = null, Port = 30000 };

        Assert.True(Answer(offer, local, "RTP/AVP", out SdpMediaSection answer, new SdpAnswerPolicy { SingleCodec = true }));

        Assert.Equal([0, 101], answer.PayloadTypes.ToArray());
        Assert.Equal("0-15", FmtpOf(answer, 101));
        Assert.Null(answer.Mid);
        Assert.Equal(30000, answer.Port);
        Assert.Equal(SdpMediaDirection.SendRecv, answer.Direction);
    }

    [Fact]
    public void Rfc3264Section10_2_InactiveOfferIsAnsweredInactive()
    {
        // RFC 3264 section 10.2 (one of N codec selection): Bob answers PCMU and G.723 of 0 4 18, inactive.
        const string Offer = """
v=0
o=alice 2890844526 2890844526 IN IP4 host.anywhere.com
s=
c=IN IP4 host.anywhere.com
t=0 0
m=audio 62986 RTP/AVP 0 4 18
a=rtpmap:0 PCMU/8000
a=rtpmap:4 G723/8000
a=rtpmap:18 G729/8000
a=inactive
""";
        SdpMediaSection offer = ParseAudio(Offer);
        var g723 = new SdpRtpMap { PayloadType = 4, EncodingName = "G723", ClockRate = 8000 };

        Assert.True(Answer(offer, Local([Pcmu, g723]) with { Port = 54344 }, "RTP/AVP", out SdpMediaSection answer));
        Assert.Equal([0, 4], answer.PayloadTypes.ToArray());
        Assert.Equal(SdpMediaDirection.Inactive, answer.Direction);

        Assert.True(Answer(offer, Local([Pcmu, g723]), "RTP/AVP", out SdpMediaSection single, new SdpAnswerPolicy { SingleCodec = true }));
        Assert.Equal([0], single.PayloadTypes.ToArray());
    }

    [Fact]
    public void Rfc4317Section2_1_AnswerPicksPcmuFromThreeAudioCodecs()
    {
        // RFC 4317 section 2.1: Alice offers PCMU, PCMA, iLBC; Bob answers PCMU only.
        const string Offer = """
v=0
o=alice 2890844526 2890844526 IN IP4 host.atlanta.example.com
s=
c=IN IP4 host.atlanta.example.com
t=0 0
m=audio 49170 RTP/AVP 0 8 97
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:97 iLBC/8000
m=video 51372 RTP/AVP 31 32
a=rtpmap:31 H261/90000
a=rtpmap:32 MPV/90000
""";
        Assert.Equal(SdpStatus.Success, new SdpParser(new SdpParserOptions { Tolerant = true }).TryParse(Offer, out SdpSessionDescription description));
        SdpMediaSection audio = description.MediaSections.Span[0];
        SdpMediaSection video = description.MediaSections.Span[1];

        Assert.True(Answer(audio, Local([Pcmu, Pcma]) with { Port = 49174 }, "RTP/AVP", out SdpMediaSection answer, new SdpAnswerPolicy { SingleCodec = true }));
        Assert.Equal([0], answer.PayloadTypes.ToArray());
        Assert.Equal(49174, answer.Port);
        Assert.False(Answer(video, Local([Pcmu]), "RTP/AVP", out _));
        SdpMediaSection rejected = SdpMediaNegotiator.CreateRejected(video);
        Assert.Equal(0, rejected.Port);
        Assert.Equal([31, 32], rejected.PayloadTypes.ToArray());
    }

    [Fact]
    public void StaticComfortNoiseWithoutRtpMap_IsKeptWithG711()
    {
        SdpMediaSection offer = ParseAudio(AsteriskStyleOffer("0 13 101"));

        Assert.True(Answer(offer, Local([Pcmu, TelephoneEvent(101, 8000), Cn8000]), "RTP/AVP", out SdpMediaSection answer));

        Assert.Equal([0, 101, 13], answer.PayloadTypes.ToArray());
    }

    private static string AsteriskStyleOffer(string payloadTypes, string? extraRtpMap = null)
    {
        return string.Join(
            "\r\n",
            "v=0",
            "o=- 1 1 IN IP4 192.0.2.1",
            "s=-",
            "c=IN IP4 192.0.2.1",
            "t=0 0",
            "m=audio 4000 RTP/AVP " + payloadTypes,
            extraRtpMap ?? "a=ptime:20",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-16",
            string.Empty);
    }

    private static SdpMediaSection PcmuWithTelephoneEvent(string? fmtp)
    {
        string sdp = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0 96\r\na=rtpmap:96 telephone-event/8000\r\n" +
            (fmtp is null ? string.Empty : "a=fmtp:96 " + fmtp + "\r\n");
        return ParseAudio(sdp);
    }

    private static SdpMediaSection ParseAudio(string sdp, bool tolerant = true)
    {
        var parser = new SdpParser(new SdpParserOptions { Tolerant = tolerant });
        Assert.Equal(SdpStatus.Success, parser.TryParse(sdp, out SdpSessionDescription description));
        return description.MediaSections.Span[0];
    }

    private static SdpMediaOfferOptions Local(SdpRtpMap[] maps, SdpFmtp[]? fmtps = null)
    {
        return new SdpMediaOfferOptions
        {
            Kind = SdpMediaKind.Audio,
            Formats = maps.Select(map => new SdpMediaFormat
            {
                RtpMap = map,
                Fmtp = (fmtps ?? []).FirstOrDefault(fmtp => fmtp.PayloadType == map.PayloadType).Parameters
            }).ToArray()
        };
    }

    private static bool Answer(in SdpMediaSection offer, SdpMediaOfferOptions local, string protocol, out SdpMediaSection answer, SdpAnswerPolicy? policy = null) =>
        SdpMediaNegotiator.TryAnswer(offer, local, protocol, policy ?? SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out answer);

    private static SdpRtpMap TelephoneEvent(byte payloadType, int clockRate)
    {
        return new SdpRtpMap { PayloadType = payloadType, EncodingName = "telephone-event", ClockRate = clockRate };
    }

    private static SdpFmtp Fmtp(byte payloadType, string parameters)
    {
        return new SdpFmtp { PayloadType = payloadType, Parameters = parameters };
    }

    private static string? FmtpOf(in SdpMediaSection media, byte payloadType)
    {
        foreach (SdpFmtp fmtp in media.Fmtps.Span)
        {
            if (fmtp.PayloadType == payloadType)
            {
                return fmtp.Parameters;
            }
        }

        return null;
    }
}
