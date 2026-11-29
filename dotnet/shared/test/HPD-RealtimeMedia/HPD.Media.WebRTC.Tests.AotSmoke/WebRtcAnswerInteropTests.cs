#nullable enable

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// Browser-shaped offers that the answer builder must handle before real Chrome interop:
/// non-audio first m-lines, dynamic payload and extmap renumbering, rejected media, and BUNDLE.
/// </summary>
public sealed class WebRtcAnswerInteropTests
{
    private const string SessionHeader = """
v=0
o=- 4611733057959812032 2 IN IP4 127.0.0.1
s=-
t=0 0

""";

    private const string Transport = """
a=ice-ufrag:remoteUfrag
a=ice-pwd:remotePassword
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
a=setup:actpass

""";

    private const string ChromeVideoSection = """
m=video 9 UDP/TLS/RTP/SAVPF 96 97
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtpmap:96 VP8/90000
a=rtpmap:97 rtx/90000
a=fmtp:97 apt=96

""";

    private const string ChromeAudioSection = """
m=audio 9 UDP/TLS/RTP/SAVPF 111 63 9 0 8 13 110
c=IN IP4 0.0.0.0
a=mid:1
a=sendrecv
a=rtcp-mux
a=rtcp-rsize
a=rtpmap:111 opus/48000/2
a=rtcp-fb:111 transport-cc
a=fmtp:111 minptime=10;useinbandfec=1
a=rtpmap:63 red/48000/2
a=fmtp:63 111/111
a=rtpmap:9 G722/8000
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:13 CN/8000
a=rtpmap:110 telephone-event/48000
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01

""";

    private const string ChromeDataChannelSection = """
m=application 9 UDP/DTLS/SCTP webrtc-datachannel
c=IN IP4 0.0.0.0
a=mid:2
a=sctp-port:5000
a=max-message-size:262144

""";

    [Fact]
    public void TryCreateAnswer_AcceptsAudioBehindVideoAndRejectsOtherSectionsInOfferOrder()
    {
        string offer = SessionHeader + "a=group:BUNDLE 0 1 2\n" + Transport +
            ChromeVideoSection + ChromeAudioSection + ChromeDataChannelSection;

        SdpSessionDescription answer = CreateAnswer(offer, CreateOptions());

        SdpMediaSection[] sections = answer.MediaSections.ToArray();
        Assert.Equal(3, sections.Length);

        Assert.Equal(SdpMediaKind.Video, sections[0].Kind);
        Assert.Equal("0", sections[0].Mid);
        Assert.Equal(0, sections[0].Port);
        Assert.Equal(SdpMediaDirection.Inactive, sections[0].Direction);

        Assert.Equal(SdpMediaKind.Audio, sections[1].Kind);
        Assert.Equal("1", sections[1].Mid);
        Assert.Equal(9, sections[1].Port);
        Assert.Equal("active", sections[1].Setup);

        Assert.Equal(SdpMediaKind.Application, sections[2].Kind);
        Assert.Equal("2", sections[2].Mid);
        Assert.Equal(0, sections[2].Port);
        Assert.Equal("UDP/DTLS/SCTP", sections[2].Protocol);
        Assert.Equal(["webrtc-datachannel"], sections[2].Formats.ToArray());

        Assert.Equal(["1"], answer.BundleMids.ToArray());
    }

    [Fact]
    public void TryCreateAnswer_UsesRemotePayloadTypesForDynamicCodecs()
    {
        string offer = SessionHeader + "a=group:BUNDLE 1\n" + Transport + ChromeAudioSection;

        // Local options number Opus as 96; Chrome offered it as 111.
        SdpMediaSection audio = Assert.Single(CreateAnswer(offer, CreateOptions()).MediaSections.ToArray());

        Assert.Equal([111, 0], audio.PayloadTypes.ToArray());
        SdpRtpMap opus = audio.RtpMaps.Span[0];
        Assert.Equal(111, opus.PayloadType);
        Assert.Equal("opus", opus.EncodingName);
        Assert.Equal(48000, opus.ClockRate);
        Assert.Equal(2, opus.ChannelCount);
        Assert.Equal(0, audio.RtpMaps.Span[1].PayloadType);

        SdpFmtp fmtp = Assert.Single(audio.Fmtps.ToArray());
        Assert.Equal(111, fmtp.PayloadType);
        Assert.Equal("minptime=10;useinbandfec=1", fmtp.Parameters);
    }

    [Fact]
    public void TryCreateAnswer_KeepsOnlyRtcpFeedbackTheRemoteOffered()
    {
        string offer = SessionHeader + "a=group:BUNDLE 1\n" + Transport + ChromeAudioSection;

        SdpMediaSection audio = Assert.Single(CreateAnswer(offer, CreateOptions()).MediaSections.ToArray());

        // Local declares transport-cc and nack for Opus; Chrome only offered transport-cc.
        SdpRtcpFeedback feedback = Assert.Single(audio.RtcpFeedback.ToArray());
        Assert.Equal((byte)111, feedback.PayloadType);
        Assert.Equal("transport-cc", feedback.Type);
    }

    [Fact]
    public void TryCreateAnswer_UsesRemoteExtMapIdsAndDropsUnofferedExtensions()
    {
        string offer = SessionHeader + "a=group:BUNDLE 1\n" + Transport + ChromeAudioSection;

        SdpMediaSection audio = Assert.Single(CreateAnswer(offer, CreateOptions()).MediaSections.ToArray());

        // Local maps ssrc-audio-level to 5 and abs-send-time to 2; Chrome offered only the first, as 1.
        SdpExtMap extMap = Assert.Single(audio.ExtMaps.ToArray());
        Assert.Equal(1, extMap.Id);
        Assert.Equal("urn:ietf:params:rtp-hdrext:ssrc-audio-level", extMap.Uri);
    }

    [Fact]
    public void TryCreateAnswer_OmitsBundleWhenOfferHasNoBundleGroup()
    {
        string offer = SessionHeader + Transport + ChromeAudioSection;

        SdpSessionDescription answer = CreateAnswer(offer, CreateOptions());

        Assert.True(answer.BundleMids.IsEmpty);
        Assert.Equal("1", Assert.Single(answer.MediaSections.ToArray()).Mid);
    }

    [Fact]
    public void TryCreateAnswer_SkipsRejectedAudioAndAcceptsNextLiveAudio()
    {
        const string StoppedAudio = """
m=audio 0 UDP/TLS/RTP/SAVPF 111
c=IN IP4 0.0.0.0
a=mid:old
a=inactive
a=rtpmap:111 opus/48000/2

""";
        string offer = SessionHeader + "a=group:BUNDLE 1\n" + Transport + StoppedAudio + ChromeAudioSection;

        SdpMediaSection[] sections = CreateAnswer(offer, CreateOptions()).MediaSections.ToArray();

        Assert.Equal(2, sections.Length);
        Assert.Equal("old", sections[0].Mid);
        Assert.Equal(0, sections[0].Port);
        Assert.Equal("1", sections[1].Mid);
        Assert.Equal(9, sections[1].Port);
    }

    [Fact]
    public void TryCreateAnswer_AcceptsBundleOnlyAudioWithPortZero()
    {
        string offer = SessionHeader + "a=group:BUNDLE 0 1\n" + Transport + ChromeVideoSection +
            ChromeAudioSection.Replace("m=audio 9 ", "m=audio 0 ", StringComparison.Ordinal) +
            "a=bundle-only\n";

        SdpMediaSection[] sections = CreateAnswer(offer, CreateOptions()).MediaSections.ToArray();

        Assert.Equal(0, sections[0].Port);
        Assert.Equal("1", sections[1].Mid);
        Assert.Equal(9, sections[1].Port);
    }

    [Fact]
    public void TryCreateAnswer_MatchesStaticPayloadTypeOfferedWithoutRtpMap()
    {
        const string StaticOnlyAudio = """
m=audio 9 UDP/TLS/RTP/SAVPF 0
c=IN IP4 0.0.0.0
a=mid:audio
a=rtcp-mux

""";
        string offer = SessionHeader + Transport + StaticOnlyAudio;

        SdpMediaSection audio = Assert.Single(CreateAnswer(offer, CreateOptions()).MediaSections.ToArray());

        Assert.Equal([0], audio.PayloadTypes.ToArray());
        Assert.Equal("PCMU", Assert.Single(audio.RtpMaps.ToArray()).EncodingName);
    }

    [Fact]
    public void TryCreateAnswer_FailsWhenNoCodecIsShared()
    {
        const string G722OnlyAudio = """
m=audio 9 UDP/TLS/RTP/SAVPF 9
c=IN IP4 0.0.0.0
a=mid:1
a=rtpmap:9 G722/8000

""";
        string offer = SessionHeader + Transport + G722OnlyAudio;

        Assert.False(TryCreateAnswer(offer, CreateOptions(), out _, out SdpStatus status));
        Assert.Equal(SdpStatus.UnsupportedMediaProfile, status);
    }

    [Fact]
    public void TryCreateAnswer_RejectsAnUnknownMediaKindAndKeepsItsToken()
    {
        const string TextSection = """
m=text 9 UDP/TLS/RTP/SAVPF 98
c=IN IP4 0.0.0.0
a=mid:t
a=rtpmap:98 t140/1000

""";
        string offer = SessionHeader + Transport + TextSection + ChromeAudioSection;

        SdpSessionDescription answer = CreateAnswer(offer, CreateOptions());

        Assert.Equal(2, answer.MediaSections.Length);
        SdpMediaSection text = answer.MediaSections.Span[0];
        Assert.Equal(SdpMediaKind.Unknown, text.Kind);
        Assert.Equal("text", text.MediaToken);
        Assert.Equal(0, text.Port);
        Assert.Equal(SdpMediaDirection.Inactive, text.Direction);
        Assert.Equal(SdpMediaKind.Audio, answer.MediaSections.Span[1].Kind);
        Assert.NotEqual(0, answer.MediaSections.Span[1].Port);
    }

    private static SdpSessionDescription CreateAnswer(string offerSdp, WebRtcDescriptionOptions options)
    {
        Assert.True(TryCreateAnswer(offerSdp, options, out WebRtcSessionDescription answer, out SdpStatus status));
        Assert.Equal(SdpStatus.Success, status);

        // The answer must also be acceptable to the typed WebRTC parser, rejected sections included.
        Assert.True(WebRtcSdpNegotiation.TryParse(answer, new SdpParser(), out WebRtcParsedSessionDescription parsed, out status));
        Assert.Equal(SdpStatus.Success, status);

        // JSEP: every m= section, rejected ones included, carries c=IN IP4 0.0.0.0 right after its m= line.
        foreach (SdpMediaSection section in parsed.Sdp.MediaSections.Span)
        {
            Assert.Equal(new SdpConnectionData { AddressType = SdpAddressType.IP4, Address = "0.0.0.0" }, section.Connection);
        }

        Assert.Equal(parsed.Sdp.MediaSections.Length, answer.Sdp.Split("\r\nc=IN IP4 0.0.0.0\r\n").Length - 1);
        return parsed.Sdp;
    }

    private static bool TryCreateAnswer(
        string offerSdp,
        WebRtcDescriptionOptions options,
        out WebRtcSessionDescription answer,
        out SdpStatus status)
    {
        var offer = new WebRtcSessionDescription
        {
            Type = WebRtcSessionDescriptionType.Offer,
            Sdp = offerSdp.ReplaceLineEndings("\r\n")
        };
        Assert.True(WebRtcSdpNegotiation.TryParse(offer, new SdpParser(), out WebRtcParsedSessionDescription parsedOffer, out status));
        Assert.Equal(SdpStatus.Success, status);

        return WebRtcSessionDescriptionBuilder.TryCreateAnswer(parsedOffer, options, new SdpWriter(), out answer, out status);
    }

    private static WebRtcDescriptionOptions CreateOptions()
    {
        return new WebRtcDescriptionOptions
        {
            LocalIceCredentials = new IceCredentials
            {
                UsernameFragment = "localUfrag",
                Password = "localPassword"
            },
            LocalCertificate = CreateCertificate(),
            Setup = WebRtcDtlsSetup.Active,
            Audio = new SdpAudioOfferOptions
            {
                PayloadTypes = new byte[] { 96, 0 },
                RtpMaps = new[]
                {
                    new SdpRtpMap { PayloadType = 96, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                    new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 }
                },
                Fmtps = new[]
                {
                    new SdpFmtp { PayloadType = 96, Parameters = "minptime=10;useinbandfec=1" }
                },
                RtcpFeedback = new[]
                {
                    new SdpRtcpFeedback { PayloadType = 96, Type = "transport-cc" },
                    new SdpRtcpFeedback { PayloadType = 96, Type = "nack" }
                },
                ExtMaps = new[]
                {
                    new SdpExtMap { Id = 5, Uri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level" },
                    new SdpExtMap { Id = 2, Uri = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time" }
                }
            }
        };
    }

    private static LocalCertificate CreateCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=HPD WebRTC Interop Test", key, HashAlgorithmName.SHA256);
        X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        return new LocalCertificate { Certificate = certificate };
    }
}
