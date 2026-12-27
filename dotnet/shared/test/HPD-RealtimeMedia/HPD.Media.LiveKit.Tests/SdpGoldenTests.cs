#nullable enable

using System.Text.RegularExpressions;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// The SDP a LiveKit room's peer connection writes today, as text: the first offer (one receive slot), the publish offer
/// (a send-only m-line whose msid is the track's cid), and the SFU's answer to it. The expected text was captured before the
/// RTP transport took over the peer connection's media (V-S1) and differs from it only by the session-level
/// <c>a=extmap-allow-mixed</c> line (RFC 8285 section 6) in the offers, and in the answers to them. Only the values that
/// change on every run (origin, ICE credentials, fingerprints, SSRCs, CNAMEs, candidates) are replaced by tokens.
/// V-S2 (design section 11 item 1) adds one line to each description our code writes: the draft-01 transport-wide sequence number
/// <c>a=extmap:3</c>; an answer to an offer that carries <c>abs-send-time</c> answers it too.
/// </summary>
public sealed class SdpGoldenTests
{
    [Fact]
    public async Task RoomOffersAndAnswers_AreByteIdenticalToTheBaseline()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        SessionDescription first = await harness.NextOfferAsync();
        string firstAnswer = await harness.AnswerAsync(first);

        Task<LiveKitLocalTrack> publishing = harness.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "call-1", Name = "hpd:bob", Dtx = false });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        SessionDescription publish = await harness.NextOfferAsync();
        string publishAnswer = await harness.AnswerAsync(publish);

        GoldenAssert.Dump("LiveKitFirstOffer", Normalize(first.Sdp));
        GoldenAssert.Dump("LiveKitFirstAnswer", Normalize(firstAnswer));
        GoldenAssert.Dump("LiveKitPublishOffer", Normalize(publish.Sdp));
        GoldenAssert.Dump("LiveKitPublishAnswer", Normalize(publishAnswer));
        GoldenAssert.Equal("LiveKitFirstOffer", Expected.LiveKitFirstOffer, Normalize(first.Sdp));
        GoldenAssert.Equal("LiveKitFirstAnswer", Expected.LiveKitFirstAnswer, Normalize(firstAnswer));
        GoldenAssert.Equal("LiveKitPublishOffer", Expected.LiveKitPublishOffer, Normalize(publish.Sdp));
        GoldenAssert.Equal("LiveKitPublishAnswer", Expected.LiveKitPublishAnswer, Normalize(publishAnswer));
        Assert.False(publishing.IsFaulted);
    }

    /// <summary>Replaces the values that differ on every run with tokens and drops candidate lines.</summary>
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

    public static void Equal(string name, string expected, string actual) => Assert.Equal(expected, actual);
}

internal static class Expected
{
    public const string LiveKitFirstOffer = """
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
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=recvonly
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
""";

    public const string LiveKitFirstAnswer = """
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
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=sendonly
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:active
a=rtcp-mux
a=rtcp-rsize
a=ssrc:<ssrc> cname:<cname>
""";

    public const string LiveKitPublishOffer = """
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
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=recvonly
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:1
a=sendonly
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
a=ssrc:<ssrc> cname:<cname>
a=ssrc:<ssrc> msid:call-1 call-1
a=msid:call-1 call-1
""";

    public const string LiveKitPublishAnswer = """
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
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=sendonly
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:active
a=rtcp-mux
a=rtcp-rsize
a=ssrc:<ssrc> cname:<cname>
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:1
a=recvonly
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=rtcp-fb:0 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01
a=setup:active
a=rtcp-mux
a=rtcp-rsize
""";
}
