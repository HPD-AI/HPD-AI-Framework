#nullable enable

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// Local descriptions for the tests of the session state, which checks and records descriptions and does not write them: an
/// offer, and the answer to an offer, as the text a local peer that supports Opus and PCMU would write.
/// </summary>
internal static class DescriptionKit
{
    /// <summary>The offer of a local peer with one audio section.</summary>
    public static WebRtcSessionDescription LocalOffer(string usernameFragment, string password) => new()
    {
        Type = WebRtcSessionDescriptionType.Offer,
        Sdp = $"""
v=0
o=- 1 1 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
a=ice-ufrag:{usernameFragment}
a=ice-pwd:{password}
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
m=audio 9 UDP/TLS/RTP/SAVPF 111 0
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtpmap:111 opus/48000/2
a=rtpmap:0 PCMU/8000
a=setup:actpass

""".ReplaceLineEndings("\r\n")
    };

    /// <summary>
    /// The answer of a local peer to <paramref name="offer"/>: the same sections and payloads, the local ICE credentials, the DTLS role
    /// <c>active</c>, and each direction answered with its counterpart.
    /// </summary>
    public static WebRtcSessionDescription LocalAnswerTo(WebRtcSessionDescription offer, string usernameFragment, string password)
    {
        var lines = new List<string>();
        foreach (string raw in offer.Sdp.Split("\r\n"))
        {
            lines.Add(raw switch
            {
                _ when raw.StartsWith("a=ice-ufrag:", StringComparison.Ordinal) => "a=ice-ufrag:" + usernameFragment,
                _ when raw.StartsWith("a=ice-pwd:", StringComparison.Ordinal) => "a=ice-pwd:" + password,
                "a=setup:actpass" => "a=setup:active",
                "a=sendonly" => "a=recvonly",
                "a=recvonly" => "a=sendonly",
                _ => raw
            });
        }

        return new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = string.Join("\r\n", lines) };
    }
}
