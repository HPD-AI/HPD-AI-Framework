#nullable enable

using HPD.Calls.Rtp;
using System.Net;
using System.Text.RegularExpressions;
using HPD.Audio.Rtp;
using HPD.Calls.WebRTC;
using HPD.RealtimeMedia;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The offer and answer of a WebRTC audio call, as text. The expected text was captured before the RTP transport took over
/// the peer connection's media (V-S1) and differs from it by the offer's session-level <c>a=extmap-allow-mixed</c>
/// (RFC 8285 section 6), which the answer carries only when the offer did, and by two lines in each description (V-S2, design section 11
/// item 1): Opus's <c>a=rtcp-fb:111 transport-cc</c> and the draft-01 transport-wide sequence number <c>a=extmap:3</c>. Only the values that change on every run (origin,
/// ICE credentials, fingerprints, SSRCs, CNAMEs, candidates) are replaced by tokens.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class WebRtcCallSdpGoldenTests
{
    private const string ChromeOffer = """
v=0
o=- 4611733057959812032 2 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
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
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=ssrc:3735928559 cname:chrome
a=msid:- chromeTrack

""";

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Opus(RtpAudioCodec.Pcmu().Factory), RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()]
    };

    [Fact]
    public async Task CallOfferAndAnswer_AreByteIdenticalToTheBaseline()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(new WebRtcCallDescription { Sdp = ChromeOffer }, Options);

        GoldenAssert.Dump("CallOffer", Normalize(offerer.LocalDescription.Sdp));
        GoldenAssert.Dump("CallAnswer", Normalize(answerer.LocalDescription.Sdp));
        Assert.Equal(Expected.CallOffer, Normalize(offerer.LocalDescription.Sdp));
        Assert.Equal(Expected.CallAnswer, Normalize(answerer.LocalDescription.Sdp));
    }

    private static string Normalize(string sdp)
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
            line = Regex.Replace(line, @"^a=ssrc:\d+ cname:.*$", "a=ssrc:<ssrc> cname:<cname>");
            line = Regex.Replace(line, @"^a=ssrc:\d+ ", "a=ssrc:<ssrc> ");
            lines.Add(line);
        }

        return string.Join("\n", lines).TrimEnd('\n');
    }
}

internal static class GoldenAssert
{
    /// <summary>Writes the text to <c>$HPD_GOLDEN_DUMP/name.txt</c> when that variable is set, to capture a new baseline.</summary>
    public static void Dump(string name, string actual)
    {
        if (Environment.GetEnvironmentVariable("HPD_GOLDEN_DUMP") is { Length: > 0 } directory)
        {
            File.WriteAllText(Path.Combine(directory, name + ".txt"), actual);
        }
    }
}

internal static class Expected
{
    public const string CallOffer = """
v=0
o=<origin>
s=-
t=0 0
a=group:BUNDLE 0
a=fingerprint:sha-256 <fingerprint>
a=ice-ufrag:<ufrag>
a=ice-pwd:<pwd>
a=ice-options:trickle
a=extmap-allow-mixed
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8 110 126
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=fmtp:110 0-15
a=fmtp:126 0-15
a=rtcp-fb:111 nack
a=rtcp-fb:111 transport-cc
a=rtcp-fb:0 nack
a=rtcp-fb:8 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
a=ssrc:<ssrc> cname:<cname>
""";

    public const string CallAnswer = """
v=0
o=<origin>
s=-
t=0 0
a=group:BUNDLE 0
a=fingerprint:sha-256 <fingerprint>
a=ice-ufrag:<ufrag>
a=ice-pwd:<pwd>
a=ice-options:trickle
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8 110 126
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=fmtp:110 0-15
a=fmtp:126 0-15
a=rtcp-fb:111 nack
a=rtcp-fb:111 transport-cc
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:active
a=rtcp-mux
a=rtcp-rsize
a=ssrc:<ssrc> cname:<cname>
""";
}
