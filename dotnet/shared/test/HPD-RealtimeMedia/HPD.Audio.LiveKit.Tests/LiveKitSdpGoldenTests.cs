#nullable enable

using System.Text.RegularExpressions;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;

namespace HPD.Audio.LiveKit.Tests;

/// <summary>
/// The offer a LiveKit call's peer connection writes from <c>LiveKitMedia.OfferFormats</c>, as text. The expected text was
/// captured from the code before the generic negotiator replaced the audio-only one (V-S1 P1b) and must stay
/// byte-identical.
/// </summary>
public sealed class LiveKitSdpGoldenTests
{
    [Fact]
    public async Task CallOffer_IsByteIdenticalToTheBaseline()
    {
        LiveKitAudioCallOptions calls = RealtimeMediaDefaults.LiveKit;
        var opus = LiveKitMedia.AvailableOpus(calls);
        Assert.NotEmpty(opus);
        await using WebRtcPeerConnection connection = WebRtcPeerConnection.Create(new WebRtcPeerConnectionOptions
        {
            Dtls = calls.Dtls,
            Srtp = LiveKitMedia.SrtpProtectors.Instance,
            FormatRules = AudioSdpFormatRules.Default,
            Audio = LiveKitMedia.OfferFormats(opus),
            BindAddress = System.Net.IPAddress.Loopback,
            CanonicalName = "golden-cname"
        });
        connection.AddTransceiver(new WebRtcTransceiverInit { Direction = SdpMediaDirection.RecvOnly, LocalSsrc = 1 });
        connection.AddTransceiver(new WebRtcTransceiverInit { StreamId = "call-1", TrackId = "call-1", LocalSsrc = 2 });

        WebRtcLocalOffer offer = await connection.CreateOfferAsync();

        GoldenAssert.Dump("LiveKitCallOffer", Normalize(offer.Description.Sdp));
        Assert.Equal(Expected.LiveKitCallOffer, Normalize(offer.Description.Sdp));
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
    public const string LiveKitCallOffer = """
v=0
o=<origin>
s=-
t=0 0
a=group:BUNDLE 0 1
a=fingerprint:sha-256 <fingerprint>
a=ice-ufrag:<ufrag>
a=ice-pwd:<pwd>
a=ice-options:trickle
m=audio 9 UDP/TLS/RTP/SAVPF 111
c=IN IP4 0.0.0.0
a=mid:0
a=recvonly
a=rtpmap:111 opus/48000/2
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
m=audio 9 UDP/TLS/RTP/SAVPF 111
c=IN IP4 0.0.0.0
a=mid:1
a=sendrecv
a=rtpmap:111 opus/48000/2
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 nack
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=extmap:4 urn:ietf:params:rtp-hdrext:sdes:mid
a=setup:actpass
a=rtcp-mux
a=rtcp-rsize
a=ssrc:2 cname:golden-cname
a=ssrc:2 msid:call-1 call-1
a=msid:call-1 call-1
""";
}
