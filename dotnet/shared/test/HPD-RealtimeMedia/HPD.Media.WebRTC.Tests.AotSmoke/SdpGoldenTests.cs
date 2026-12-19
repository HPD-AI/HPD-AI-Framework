#nullable enable

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// The WebRTC SDP the library writes today, as text. The expected text was captured from the code before the generic
/// negotiator replaced the audio-only one (V-S1 P1b) and must stay byte-identical: only the values that change on every
/// run (origin, ICE credentials, fingerprints, SSRCs, candidates) are replaced by tokens.
/// </summary>
public sealed class SdpGoldenTests
{
    private const string ChromeOffer = """
v=0
o=- 4611733057959812032 2 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0 1
a=ice-ufrag:remoteUfrag
a=ice-pwd:remotePasswordremotePassword
a=fingerprint:sha-256 00:01:02:03:04:05:06:07:08:09:0A:0B:0C:0D:0E:0F:10:11:12:13:14:15:16:17:18:19:1A:1B:1C:1D:1E:1F
a=setup:actpass
m=audio 9 UDP/TLS/RTP/SAVPF 111 63 9 0 8 13 110 126
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtcp-rsize
a=rtpmap:111 opus/48000/2
a=rtcp-fb:111 transport-cc
a=rtcp-fb:111 nack
a=rtcp-fb:111 ccm fir
a=fmtp:111 minptime=10;useinbandfec=1
a=rtpmap:63 red/48000/2
a=fmtp:63 111/111
a=rtpmap:9 G722/8000
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:13 CN/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=ssrc:3735928559 cname:chrome
a=msid:- chromeTrack
m=audio 9 UDP/TLS/RTP/SAVPF 0 8 101
c=IN IP4 0.0.0.0
a=mid:1
a=sendonly
a=rtcp-mux
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-16
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=ssrc:3735928560 cname:chrome

""";

    [Fact]
    public async Task PeerConnectionOffer_IsByteIdenticalToTheBaseline()
    {
        using X509Certificate2 certificate = Certificate();
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Options(certificate));
        connection.AddTransceiver(new WebRtcTransceiverInit { StreamId = "stream", TrackId = "track", LocalSsrc = 1111 });
        connection.AddTransceiver(new WebRtcTransceiverInit { Direction = SdpMediaDirection.RecvOnly, LocalSsrc = 2222 });

        WebRtcLocalOffer offer = await connection.CreateOfferAsync();

        GoldenAssert.Equal("PeerConnectionOffer", Expected.PeerConnectionOffer, Normalize(offer.Description.Sdp));
    }

    [Fact]
    public async Task PeerConnectionAnswer_IsByteIdenticalToTheBaseline()
    {
        using X509Certificate2 certificate = Certificate();
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Options(certificate));

        WebRtcRemoteOfferResult remote = await connection.SetRemoteOfferAsync(ChromeOffer);
        Assert.Equal(WebRtcSessionStatus.Success, remote.Status);
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        WebRtcSessionDescription answer = await connection.CreateAnswerAsync();

        GoldenAssert.Equal("PeerConnectionAnswer", Expected.PeerConnectionAnswer, Normalize(answer.Sdp));
    }

    [Fact]
    public void BuilderOffer_IsByteIdenticalToTheBaseline()
    {
        using X509Certificate2 certificate = Certificate();
        Assert.True(WebRtcSessionDescriptionBuilder.TryCreateOffer(BuilderOptions(certificate), new SdpWriter(), out WebRtcSessionDescription offer, out SdpStatus status), status.ToString());

        GoldenAssert.Equal("BuilderOffer", Expected.BuilderOffer, Normalize(offer.Sdp));
    }

    [Fact]
    public void BuilderAnswer_IsByteIdenticalToTheBaseline()
    {
        using X509Certificate2 certificate = Certificate();
        var parser = new SdpParser();
        Assert.True(WebRtcSdpNegotiation.TryParse(
            new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Offer, Sdp = ChromeOffer },
            parser,
            out WebRtcParsedSessionDescription parsed,
            out SdpStatus parseStatus), parseStatus.ToString());

        Assert.True(WebRtcSessionDescriptionBuilder.TryCreateAnswer(parsed, BuilderOptions(certificate), new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus status), status.ToString());

        GoldenAssert.Equal("BuilderAnswer", Expected.BuilderAnswer, Normalize(answer.Sdp));
    }

    private static WebRtcDescriptionOptions BuilderOptions(X509Certificate2 certificate) => new()
    {
        LocalIceCredentials = new IceCredentials { UsernameFragment = "localUfrag", Password = "localPasswordlocalPassword" },
        LocalCertificate = new LocalCertificate { Certificate = certificate },
        Setup = WebRtcDtlsSetup.Active,
        FormatRules = AudioSdpFormatRules.Default,
        Audio = AudioFormats() with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 5, Uri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level" },
                new SdpExtMap { Id = 6, Uri = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time" },
                new SdpExtMap { Id = 7, Uri = "urn:ietf:params:rtp-hdrext:sdes:mid" }
            }
        }
    };

    private static WebRtcPeerConnectionOptions Options(X509Certificate2 certificate) => new()
    {
        Dtls = _ => throw new InvalidOperationException("The golden tests never connect."),
        Srtp = new NoSrtp(),
        Certificate = certificate,
        Audio = AudioFormats(),
        FormatRules = AudioSdpFormatRules.Default,
        BindAddress = System.Net.IPAddress.Loopback,
        CanonicalName = "golden-cname"
    };

    private static SdpMediaOfferOptions AudioFormats() => new()
    {
        Kind = SdpMediaKind.Audio,
        Formats = new SdpMediaFormat[]
        {
            new()
            {
                RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                Fmtp = "minptime=10;useinbandfec=1",
                RtcpFeedback = new[] { new SdpRtcpFeedback { PayloadType = 111, Type = "transport-cc" } }
            },
            new() { RtpMap = new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } },
            new() { RtpMap = new SdpRtpMap { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000 } },
            new() { RtpMap = new SdpRtpMap { PayloadType = 110, EncodingName = "telephone-event", ClockRate = 48000 }, Fmtp = "0-15" },
            new() { RtpMap = new SdpRtpMap { PayloadType = 126, EncodingName = "telephone-event", ClockRate = 8000 }, Fmtp = "0-15" },
            new() { RtpMap = new SdpRtpMap { PayloadType = 13, EncodingName = "CN", ClockRate = 8000 } }
        }
    };

    private static X509Certificate2 Certificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=HPD golden", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>Replaces the values that differ on every run with tokens and drops candidate lines.</summary>
    internal static string Normalize(string sdp)
    {
        var lines = new List<string>();
        foreach (string raw in sdp.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("a=candidate:", StringComparison.Ordinal) || line == "a=end-of-candidates")
            {
                continue;
            }

            line = Regex.Replace(line, @"^o=.*$", "o=<origin>");
            line = Regex.Replace(line, @"^a=ice-ufrag:.*$", "a=ice-ufrag:<ufrag>");
            line = Regex.Replace(line, @"^a=ice-pwd:.*$", "a=ice-pwd:<pwd>");
            line = Regex.Replace(line, @"^a=fingerprint:(\S+) .*$", "a=fingerprint:$1 <fingerprint>");
            line = Regex.Replace(line, @"^a=tls-id:.*$", "a=tls-id:<tls-id>");
            line = Regex.Replace(line, @"^a=ssrc:\d+ ", "a=ssrc:<ssrc> ");
            lines.Add(line);
        }

        return string.Join("\n", lines).TrimEnd('\n');
    }

    private sealed class NoSrtp : IWebRtcPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material) => throw new InvalidOperationException("The golden tests never connect.");
    }
}

internal static class GoldenAssert
{
    public static void Equal(string name, string expected, string actual)
    {
        if (Environment.GetEnvironmentVariable("HPD_GOLDEN_DUMP") is { Length: > 0 } directory)
        {
            File.WriteAllText(Path.Combine(directory, name + ".txt"), actual);
        }

        Assert.Equal(expected, actual);
    }
}

internal static class Expected
{
    public const string PeerConnectionOffer = """
v=0
o=<origin>
s=-
t=0 0
a=group:BUNDLE 0 1
a=fingerprint:sha-256 <fingerprint>
a=ice-ufrag:<ufrag>
a=ice-pwd:<pwd>
a=ice-options:trickle
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8 110 126 13
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=rtpmap:13 CN/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=fmtp:110 0-15
a=fmtp:126 0-15
a=rtcp-fb:111 transport-cc
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=rtcp-fb:8 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
a=ssrc:<ssrc> cname:golden-cname
a=ssrc:<ssrc> msid:stream track
a=msid:stream track
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8 110 126 13
c=IN IP4 0.0.0.0
a=mid:1
a=recvonly
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=rtpmap:13 CN/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=fmtp:110 0-15
a=fmtp:126 0-15
a=rtcp-fb:111 transport-cc
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=rtcp-fb:8 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
""";

    public const string PeerConnectionAnswer = """
v=0
o=<origin>
s=-
t=0 0
a=group:BUNDLE 0 1
a=fingerprint:sha-256 <fingerprint>
a=ice-ufrag:<ufrag>
a=ice-pwd:<pwd>
a=ice-options:trickle
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8 110 126 13
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=rtpmap:13 CN/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=fmtp:110 0-15
a=fmtp:126 0-15
a=rtcp-fb:111 transport-cc
a=rtcp-fb:111 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:active
a=rtcp-mux
a=rtcp-rsize
a=ssrc:<ssrc> cname:golden-cname
m=audio 9 UDP/TLS/RTP/SAVPF 0 8 101
c=IN IP4 0.0.0.0
a=mid:1
a=recvonly
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-15
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:active
a=rtcp-mux
a=rtcp-rsize
""";

    public const string BuilderOffer = """
v=0
o=<origin>
s=-
t=0 0
a=group:BUNDLE 0
a=fingerprint:sha-256 <fingerprint>
a=ice-ufrag:<ufrag>
a=ice-pwd:<pwd>
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8 110 126 13
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=rtpmap:13 CN/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=fmtp:110 0-15
a=fmtp:126 0-15
a=rtcp-fb:111 transport-cc
a=extmap:5 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:6 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time
a=extmap:7 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:active
a=rtcp-mux
a=rtcp-rsize
""";

    public const string BuilderAnswer = """
v=0
o=<origin>
s=-
t=0 0
a=group:BUNDLE 0
a=fingerprint:sha-256 <fingerprint>
a=ice-ufrag:<ufrag>
a=ice-pwd:<pwd>
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8 110 126 13
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=rtpmap:13 CN/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=fmtp:110 0-15
a=fmtp:126 0-15
a=rtcp-fb:111 transport-cc
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:active
a=rtcp-mux
a=rtcp-rsize
m=audio 0 UDP/TLS/RTP/SAVPF 0 8 101
c=IN IP4 0.0.0.0
a=mid:1
a=inactive
""";
}
