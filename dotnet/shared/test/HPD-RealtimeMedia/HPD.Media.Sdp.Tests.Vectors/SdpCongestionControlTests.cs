#nullable enable

using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Media.Sdp.Tests.Vectors;

/// <summary>
/// One congestion feedback mechanism for a BUNDLE group, one transport-wide sequence number, and the extmap rules of the answer (design section 8):
/// <c>transport-cc</c> wins over RFC 8888 when both are offered (R3, RFC 8888 section 6), draft-01 wins over <c>transport-wide-cc-02</c> (R12), the
/// mechanism of an earlier exchange stays while it is still offered, the answer reuses the offer's identifiers (RFC 8285 section 6) and answers
/// direction qualifiers (RFC 8285 section 7), and RTX is answered by the WebRTC rule set and by no other.
/// </summary>
public sealed class SdpCongestionControlTests
{
    private const string Draft01 = SdpCongestionControl.TransportSequenceNumberUri;
    private const string V2 = SdpCongestionControl.TransportSequenceNumberV2Uri;
    private const string AbsSendTime = "http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time";
    private const string AudioLevel = "urn:ietf:params:rtp-hdrext:ssrc-audio-level";

    private static SdpRtcpFeedback TransportCc(byte payloadType) => new() { PayloadType = payloadType, Type = "transport-cc" };

    private static SdpRtcpFeedback Ccfb(byte payloadType) => new() { PayloadType = payloadType, Type = "ack", Parameters = "ccfb" };

    private static SdpMediaFormat Opus(params SdpRtcpFeedback[] feedback) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
        RtcpFeedback = feedback
    };

    private static SdpMediaSection Offer(SdpRtcpFeedback[] feedback, SdpExtMap[] extensions, SdpMediaFormat[]? extraFormats = null)
    {
        var formats = new List<SdpMediaFormat> { Opus(feedback) };
        formats.AddRange(extraFormats ?? []);
        return SdpMediaNegotiator.CreateOffer(new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Mid = "0", Port = 9, Formats = formats.ToArray(), ExtMaps = extensions }, "UDP/TLS/RTP/SAVPF");
    }

    /// <summary>A local side that accepts both mechanisms and every extension, as a WebRTC connection answers.</summary>
    private static SdpMediaOfferOptions Local() => new()
    {
        Kind = SdpMediaKind.Audio,
        Mid = "0",
        Port = 9,
        Formats = new[] { Opus(TransportCc(111), Ccfb(111), new SdpRtcpFeedback { PayloadType = 111, Type = "nack" }) },
        ExtMaps = new[]
        {
            new SdpExtMap { Id = 1, Uri = AudioLevel },
            new SdpExtMap { Id = 3, Uri = Draft01 },
            new SdpExtMap { Id = 5, Uri = V2 },
            new SdpExtMap { Id = 2, Uri = AbsSendTime }
        }
    };

    private static SdpMediaSection Answer(in SdpMediaSection offer, SdpFormatRules? rules = null)
    {
        Assert.True(SdpMediaNegotiator.TryAnswer(offer, Local(), "UDP/TLS/RTP/SAVPF", SdpAnswerPolicy.Default, rules ?? AudioSdpFormatRules.WithRtx, out SdpMediaSection answer));
        return answer;
    }

    private static string[] Extensions(in SdpMediaSection section) => [.. section.ExtMaps.ToArray().Select(map => map.Id + (map.Direction is null ? " " : "/" + map.Direction + " ") + map.Uri)];

    private static string[] Feedback(in SdpMediaSection section) =>
        [.. section.RtcpFeedback.ToArray().Select(item => item.PayloadType + " " + item.Type + (item.Parameters is null ? string.Empty : " " + item.Parameters))];

    [Fact]
    public void Of_ListsTransportFeedbackOnlyWithASequenceNumberExtension_AndRfc8888ByItsOwnFeedback()
    {
        SdpMediaSection both = Offer([TransportCc(111), Ccfb(111)], [new SdpExtMap { Id = 3, Uri = Draft01 }]);
        SdpMediaSection withoutExtension = Offer([TransportCc(111)], [new SdpExtMap { Id = 1, Uri = AudioLevel }]);
        SdpMediaSection onlyExtension = Offer([], [new SdpExtMap { Id = 3, Uri = Draft01 }]);
        SdpMediaSection v2 = Offer([TransportCc(111)], [new SdpExtMap { Id = 4, Uri = V2 }]);

        Assert.Equal(SdpCongestionMechanisms.TransportCc | SdpCongestionMechanisms.CongestionControlFeedback, SdpCongestionControl.Of(both));
        Assert.Equal(SdpCongestionMechanisms.None, SdpCongestionControl.Of(withoutExtension));
        Assert.Equal(SdpCongestionMechanisms.None, SdpCongestionControl.Of(onlyExtension));
        Assert.Equal(SdpCongestionMechanisms.TransportCc, SdpCongestionControl.Of(v2));
    }

    [Theory]
    [InlineData(SdpCongestionMechanisms.TransportCc | SdpCongestionMechanisms.CongestionControlFeedback, SdpCongestionMechanisms.None, SdpCongestionMechanisms.TransportCc)]
    [InlineData(SdpCongestionMechanisms.TransportCc | SdpCongestionMechanisms.CongestionControlFeedback, SdpCongestionMechanisms.CongestionControlFeedback, SdpCongestionMechanisms.CongestionControlFeedback)]
    [InlineData(SdpCongestionMechanisms.TransportCc | SdpCongestionMechanisms.CongestionControlFeedback, SdpCongestionMechanisms.TransportCc, SdpCongestionMechanisms.TransportCc)]
    [InlineData(SdpCongestionMechanisms.CongestionControlFeedback, SdpCongestionMechanisms.TransportCc, SdpCongestionMechanisms.CongestionControlFeedback)]
    [InlineData(SdpCongestionMechanisms.TransportCc, SdpCongestionMechanisms.None, SdpCongestionMechanisms.TransportCc)]
    [InlineData(SdpCongestionMechanisms.None, SdpCongestionMechanisms.TransportCc, SdpCongestionMechanisms.None)]
    public void Choose_KeepsThePreviousMechanismWhileItIsListed_ElseTransportFeedbackWins(SdpCongestionMechanisms listed, SdpCongestionMechanisms previous, SdpCongestionMechanisms expected)
    {
        Assert.Equal(expected, SdpCongestionControl.Choose(listed, previous));
    }

    [Fact]
    public void BothMechanismsOffered_TheAnswerKeepsTransportCcAndDropsRfc8888()
    {
        SdpMediaSection offer = Offer([TransportCc(111), Ccfb(111)], [new SdpExtMap { Id = 3, Uri = Draft01 }]);
        SdpMediaSection answer = Answer(offer);
        Assert.Contains("111 ack ccfb", Feedback(answer));
        Assert.Contains("111 transport-cc", Feedback(answer));

        SdpMediaSection restricted = SdpCongestionControl.Restrict(
            answer,
            SdpCongestionControl.Choose(SdpCongestionControl.Of(answer), SdpCongestionMechanisms.None),
            SdpCongestionControl.HasDraft01SequenceNumber(answer));

        Assert.Equal(["111 transport-cc"], Feedback(restricted).Where(item => item.Contains("transport-cc") || item.Contains("ccfb")).ToArray());
        Assert.Equal(["3 " + Draft01], Extensions(restricted));
    }

    [Fact]
    public void AReOfferListingBothKeepsTheMechanismTheGroupAlreadyNegotiated()
    {
        // The first exchange offered RFC 8888 alone and settled on it.
        SdpMediaSection first = Offer([Ccfb(111)], [new SdpExtMap { Id = 3, Uri = Draft01 }]);
        SdpMediaSection firstAnswer = Answer(first);
        SdpCongestionMechanisms negotiated = SdpCongestionControl.Choose(SdpCongestionControl.Of(firstAnswer), SdpCongestionMechanisms.None);
        Assert.Equal(SdpCongestionMechanisms.CongestionControlFeedback, negotiated);

        // The re-offer lists both: the answer stays with RFC 8888 and sheds transport-cc and the sequence number.
        SdpMediaSection again = Offer([TransportCc(111), Ccfb(111)], [new SdpExtMap { Id = 3, Uri = Draft01 }]);
        SdpMediaSection answer = Answer(again);
        SdpMediaSection restricted = SdpCongestionControl.Restrict(answer, SdpCongestionControl.Choose(SdpCongestionControl.Of(answer), negotiated), SdpCongestionControl.HasDraft01SequenceNumber(answer));

        Assert.Equal(["111 ack ccfb"], Feedback(restricted));
        Assert.Empty(Extensions(restricted));
    }

    [Fact]
    public void Draft01AndV2Offered_TheAnswerHasDraft01Only_AndV2AloneIsAnswered()
    {
        SdpMediaSection both = Offer([TransportCc(111)], [new SdpExtMap { Id = 3, Uri = Draft01 }, new SdpExtMap { Id = 4, Uri = V2 }]);
        SdpMediaSection answer = Answer(both);
        SdpMediaSection restricted = SdpCongestionControl.Restrict(answer, SdpCongestionMechanisms.TransportCc, SdpCongestionControl.HasDraft01SequenceNumber(answer));
        Assert.Equal(["3 " + Draft01], Extensions(restricted));

        SdpMediaSection alone = Offer([TransportCc(111)], [new SdpExtMap { Id = 4, Uri = V2 }]);
        SdpMediaSection onlyV2 = Answer(alone);
        SdpMediaSection kept = SdpCongestionControl.Restrict(onlyV2, SdpCongestionMechanisms.TransportCc, SdpCongestionControl.HasDraft01SequenceNumber(onlyV2));
        Assert.Equal(["4 " + V2], Extensions(kept));
    }

    [Fact]
    public void TheAnswerReusesTheOffersExtensionIdentifiers()
    {
        SdpMediaSection offer = Offer(
            [TransportCc(111)],
            [
                new SdpExtMap { Id = 9, Uri = AudioLevel },
                new SdpExtMap { Id = 12, Uri = Draft01 },
                new SdpExtMap { Id = 7, Uri = AbsSendTime }
            ]);

        SdpMediaSection answer = Answer(offer);

        // Local numbers (1, 3, 2) do not matter: RFC 8285 section 6 keeps the offerer's, and abs-send-time is answered when offered.
        Assert.Equal(
            new[] { "12 " + Draft01, "7 " + AbsSendTime, "9 " + AudioLevel }.OrderBy(item => item, StringComparer.Ordinal),
            Extensions(answer).OrderBy(item => item, StringComparer.Ordinal));
    }

    [Fact]
    public void ExtensionDirectionQualifiers_AreAnsweredAgainstTheOffered()
    {
        SdpMediaSection offer = Offer(
            [TransportCc(111)],
            [
                new SdpExtMap { Id = 3, Uri = Draft01, Direction = "sendonly" },
                new SdpExtMap { Id = 1, Uri = AudioLevel, Direction = "recvonly" },
                new SdpExtMap { Id = 7, Uri = AbsSendTime, Direction = "sendrecv" }
            ]);

        SdpMediaSection answer = Answer(offer);

        // sendonly is answered recvonly, recvonly sendonly (RFC 8285 section 7); an unqualified local side keeps the offered sendrecv.
        string[] extensions = Extensions(answer);
        Assert.Contains("3/recvonly " + Draft01, extensions);
        Assert.Contains("1/sendonly " + AudioLevel, extensions);
        Assert.Contains("7 " + AbsSendTime, extensions);
    }

    [Fact]
    public void RtxIsAnsweredWhenItsPrimaryIsChosen_ByTheWebRtcRulesOnly()
    {
        SdpMediaFormat rtx = new()
        {
            RtpMap = new SdpRtpMap { PayloadType = 112, EncodingName = "rtx", ClockRate = 48000, ChannelCount = 2 },
            Fmtp = "apt=111;rtx-time=3000"
        };
        SdpMediaSection offer = Offer([TransportCc(111)], [new SdpExtMap { Id = 3, Uri = Draft01 }], [rtx]);
        SdpMediaOfferOptions local = Local() with
        {
            Formats = new[]
            {
                Opus(TransportCc(111)),
                new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 126, EncodingName = "rtx", ClockRate = 48000, ChannelCount = 2 }, Fmtp = "apt=111" }
            }
        };

        Assert.True(SdpMediaNegotiator.TryAnswer(offer, local, "UDP/TLS/RTP/SAVPF", SdpAnswerPolicy.Default, AudioSdpFormatRules.WithRtx, out SdpMediaSection webRtc));
        Assert.Equal([(byte)111, (byte)112], webRtc.PayloadTypes.ToArray());
        Assert.Equal("apt=111;rtx-time=3000", webRtc.Fmtps.ToArray().Single(fmtp => fmtp.PayloadType == 112).Parameters);

        // SIP shares the audio rules without RTX: an offered RTX is not answered.
        Assert.True(SdpMediaNegotiator.TryAnswer(offer, local with { Formats = new[] { Opus(TransportCc(111)) } }, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection sip));
        Assert.Equal([(byte)111], sip.PayloadTypes.ToArray());
    }

    [Fact]
    public void RtxForAPrimaryThatIsNotChosen_IsDropped()
    {
        SdpMediaFormat g722 = new() { RtpMap = new SdpRtpMap { PayloadType = 9, EncodingName = "G722", ClockRate = 8000 } };
        SdpMediaFormat rtxOfG722 = new() { RtpMap = new SdpRtpMap { PayloadType = 113, EncodingName = "rtx", ClockRate = 8000 }, Fmtp = "apt=9" };
        SdpMediaSection offer = Offer([], [], [g722, rtxOfG722]);
        SdpMediaOfferOptions local = Local() with
        {
            Formats = new[]
            {
                Opus(),
                new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 126, EncodingName = "rtx", ClockRate = 8000 }, Fmtp = "apt=9" }
            }
        };

        Assert.True(SdpMediaNegotiator.TryAnswer(offer, local, "UDP/TLS/RTP/SAVPF", SdpAnswerPolicy.Default, AudioSdpFormatRules.WithRtx, out SdpMediaSection answer));
        Assert.Equal([(byte)111], answer.PayloadTypes.ToArray());
    }
}
