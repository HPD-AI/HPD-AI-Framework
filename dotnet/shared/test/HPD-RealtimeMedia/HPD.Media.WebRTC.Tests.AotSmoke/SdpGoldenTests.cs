#nullable enable

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// The WebRTC SDP the peer connection writes, as text. The expected text was captured before the RTP transport took over the
/// peer connection's media (V-S1) and differs from it only by the offer's session-level <c>a=extmap-allow-mixed</c> (RFC 8285
/// section 6); the answer carries it only when the offer did. Only the values that change on every run (origin, ICE
/// credentials, fingerprints, SSRCs, candidates) are replaced by tokens.
/// V-S2 (design section 11 item 1) adds one line to each description our code writes: the draft-01 transport-wide sequence number
/// <c>a=extmap:3</c>; an answer to an offer that carries <c>abs-send-time</c> answers it too.
/// </summary>
public sealed class SdpGoldenTests
{
    /// <summary>
    /// A Chrome-shaped offer, written from the shape libwebrtc's own Chrome-like offer takes (an audio section of Opus 111 with
    /// <c>transport-cc</c> as its only feedback, RED over Opus, the audio level, absolute send time, draft-01 transport-wide
    /// sequence number and mid extensions with Chrome's numbers 1 to 4, and the attribute order Chrome writes). Chrome offers no
    /// <c>nack</c> and no <c>ccm fir</c> for Opus. The second section is HPD's own G.711 receive section.
    /// </summary>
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
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=sendrecv
a=msid:- chromeTrack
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
a=rtpmap:126 telephone-event/8000
a=ssrc:3735928559 cname:chrome
m=audio 9 UDP/TLS/RTP/SAVPF 0 8 101
c=IN IP4 0.0.0.0
a=mid:1
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=sendonly
a=rtcp-mux
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-16
a=ssrc:3735928560 cname:chrome

""";

    [Fact]
    public async Task PeerConnectionOffer_IsByteIdenticalToTheBaseline()
    {
        using X509Certificate2 certificate = Certificate();
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(Options(certificate));
        connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, StreamIds = ["stream"], TrackId = "track", LocalSsrc = 1111 });
        connection.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.RecvOnly, LocalSsrc = 2222 });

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

    private static WebRtcPeerConnectionOptions Options(X509Certificate2 certificate) => new()
    {
        Dtls = _ => throw new InvalidOperationException("The golden tests never connect."),
        Srtp = new NoSrtp(),
        Certificate = certificate,
        Codecs = new RtpCodecCapabilities { Audio = AudioCapabilities() },
        FormatRules = AudioSdpFormatRules.Default,
        BindAddress = System.Net.IPAddress.Loopback,
        CanonicalName = "golden-cname"
    };

    private static RtpCodecCapability[] AudioCapabilities() =>
    [
        Capability("audio/opus", 48000, 2, 111, "minptime=10;useinbandfec=1", [new RtpRtcpFeedback("transport-cc"), RtpRtcpFeedback.Nack]),
        Capability("audio/PCMU", 8000, 0, 0, null, [RtpRtcpFeedback.Nack]),
        Capability("audio/PCMA", 8000, 0, 8, null, [RtpRtcpFeedback.Nack]),
        Capability("audio/telephone-event", 48000, 0, 110, "0-15", []),
        Capability("audio/telephone-event", 8000, 0, 126, "0-15", []),
        Capability("audio/CN", 8000, 0, 13, null, [])
    ];

    private static RtpCodecCapability Capability(string mimeType, int clockRate, int channels, byte payloadType, string? fmtp, RtpRtcpFeedback[] feedback) => new()
    {
        Kind = RtpMediaKind.Audio,
        MimeType = mimeType,
        ClockRate = clockRate,
        Channels = channels,
        PayloadType = payloadType,
        SdpFmtpLine = fmtp,
        RtcpFeedback = feedback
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
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) => throw new InvalidOperationException("The golden tests never connect.");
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
a=extmap-allow-mixed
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
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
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
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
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
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time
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
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time
a=setup:active
a=rtcp-mux
a=rtcp-rsize
""";
}
