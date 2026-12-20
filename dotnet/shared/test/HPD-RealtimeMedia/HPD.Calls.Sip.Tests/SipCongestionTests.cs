#nullable enable

using HPD.Media.Congestion;
using HPD.Media.Sdes;
using static HPD.Calls.Sip.Tests.SipTestKit;

namespace HPD.Calls.Sip.Tests;

/// <summary>
/// V-S2 leaves the SIP wire alone (R13): offers and answers stay byte-identical to the committed output, an answer clears the feedback, the header
/// extensions and the formats of a WebRTC-shaped offer, and the transport arms its circuit breaker on the first report, not on the first media packet.
/// </summary>
public sealed class SipCongestionTests
{
    [Fact]
    public void TheSipTransport_ArmsTheCircuitBreakerOnTheFirstReport()
    {
        Assert.Equal(CircuitBreakerArming.FirstReport, SipRtpMedia.CongestionOptions.CircuitBreaker.Arming);
    }

    [Fact]
    public async Task AnAnswerToAWebRtcShapedOffer_CarriesNoCongestionFeedbackExtensionOrRtx()
    {
        string offer = Sdp(
            "v=0",
            "o=- 1 1 IN IP4 203.0.113.9",
            "s=-",
            "c=IN IP4 203.0.113.9",
            "t=0 0",
            "m=audio 30000 RTP/AVPF 0 112 101",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:112 rtx/8000",
            "a=fmtp:112 apt=0;rtx-time=3000",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-15",
            "a=rtcp-fb:0 nack",
            "a=rtcp-fb:0 transport-cc",
            "a=rtcp-fb:* ack ccfb",
            "a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level",
            "a=extmap:3 http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01",
            "a=extmap:2 http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time",
            "a=sendrecv");

        (string answer, _) = await Negotiator(new SipMediaOptions { Sdes = SdesMode.Off }).AnswerAsync(offer);

        string[] lines = BodyLines(answer).ToArray();
        Assert.DoesNotContain(lines, static line =>
            line.StartsWith("a=rtcp-fb", StringComparison.Ordinal) ||
            line.StartsWith("a=extmap", StringComparison.Ordinal) ||
            line.Contains("rtx", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("transport-cc", StringComparison.Ordinal) ||
            line.Contains("ccfb", StringComparison.Ordinal));
        Assert.Contains(lines, static line => line.StartsWith("m=audio", StringComparison.Ordinal) && line.EndsWith(" 0 101", StringComparison.Ordinal));
    }
}
