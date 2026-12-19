#nullable enable

using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Media.Sdp.Tests.Vectors;

/// <summary>
/// The answer rules of <see cref="SdpMediaNegotiator"/> that are not about audio: RFC 9429 sections 5.3.1, 5.10 and 5.11,
/// RFC 8285 sections 6 and 7, RFC 4588 section 8.1, and the rid and simulcast lines of RFC 8851 and RFC 8853. The offers
/// that RFC 9429 section 7.1 and RFC 8285 section 7 print are used as they are printed.
/// </summary>
public sealed class SdpMediaNegotiatorRuleTests
{
    private static readonly SdpFormatRules Rtx = SdpFormatRules.Empty.With("rtx", RtxSdpFormatRules.Instance);

    // RFC 9429 section 7.1, offer-A1, video m-section (the transport lines are left out; the negotiator does not read them).
    private const string Rfc9429VideoOffer = """
v=0
o=- 4962303333179871722 1 IN IP4 0.0.0.0
s=-
t=0 0
m=video 10102 UDP/TLS/RTP/SAVPF 100 101 102 103
c=IN IP4 203.0.113.100
a=mid:v1
a=sendrecv
a=rtpmap:100 VP8/90000
a=rtpmap:101 H264/90000
a=fmtp:101 packetization-mode=1;profile-level-id=42e01f
a=rtpmap:102 rtx/90000
a=fmtp:102 apt=100
a=rtpmap:103 rtx/90000
a=fmtp:103 apt=101
a=extmap:1 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:3 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id
a=rtcp-fb:100 ccm fir
a=rtcp-fb:100 nack
a=rtcp-fb:100 nack pli
a=msid:47017fee-b6c1-4162-929c-a25110252400
""";

    // RFC 9429 section 7.1, offer-A1, audio m-section.
    private const string Rfc9429AudioOffer = """
v=0
o=- 4962303333179871722 1 IN IP4 0.0.0.0
s=-
t=0 0
m=audio 10100 UDP/TLS/RTP/SAVPF 96 0 8 97 98
c=IN IP4 203.0.113.100
a=mid:a1
a=sendrecv
a=rtpmap:96 opus/48000/2
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:97 telephone-event/8000
a=rtpmap:98 telephone-event/48000
a=fmtp:97 0-15
a=fmtp:98 0-15
a=maxptime:120
a=extmap:1 urn:ietf:params:rtp-hdrext:sdes:mid
a=extmap:2 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=msid:47017fee-b6c1-4162-929c-a25110252400
""";

    private static SdpMediaFormat Video(byte payloadType, string name, string? fmtp = null, params SdpRtcpFeedback[] feedback) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = payloadType, EncodingName = name, ClockRate = 90000 },
        Fmtp = fmtp,
        RtcpFeedback = feedback
    };

    private static SdpMediaOfferOptions VideoLocal(params SdpMediaFormat[] formats) => new()
    {
        Kind = SdpMediaKind.Video,
        Mid = "v1",
        Formats = formats
    };

    private static SdpRtcpFeedback Feedback(string type, string? parameters = null) => new() { Type = type, Parameters = parameters };

    private static SdpMediaSection Parse(string sdp, int index = 0)
    {
        Assert.Equal(SdpStatus.Success, new SdpParser(new SdpParserOptions { Tolerant = true }).TryParse(sdp, out SdpSessionDescription description));
        return description.MediaSections.Span[index];
    }

    private static bool Answer(in SdpMediaSection offer, SdpMediaOfferOptions local, SdpFormatRules rules, out SdpMediaSection answer, SdpAnswerPolicy? policy = null) =>
        SdpMediaNegotiator.TryAnswer(offer, local, "UDP/TLS/RTP/SAVPF", policy ?? SdpAnswerPolicy.Default, rules, out answer);

    private static string? FmtpOf(in SdpMediaSection section, byte payloadType)
    {
        foreach (SdpFmtp fmtp in section.Fmtps.Span)
        {
            if (fmtp.PayloadType == payloadType)
            {
                return fmtp.Parameters;
            }
        }

        return null;
    }

    private static string[] Feedback(in SdpMediaSection section) =>
        [.. section.RtcpFeedback.ToArray().Select(item => (item.PayloadType?.ToString() ?? "*") + " " + item.Type + (item.Parameters is null ? string.Empty : " " + item.Parameters))];

    private static string[] ExtMaps(in SdpMediaSection section) =>
        [.. section.ExtMaps.ToArray().Select(item => item.Id + (item.Direction is null ? string.Empty : "/" + item.Direction) + " " + item.Uri)];

    // ---- RFC 9429 section 5.3.1

    [Fact]
    public void Rfc9429Section7_1_VideoAnswerMatchesTheAnswerTheRfcPrints()
    {
        // RFC 9429 section 7.1 answer-A1 video: the answerer supports everything offered, so it repeats the formats, the fmtp of
        // H.264 and both RTX formats, the extensions and the feedback of the offer.
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);
        SdpMediaOfferOptions local = VideoLocal(
            Video(100, "VP8", null, Feedback("ccm", "fir"), Feedback("nack"), Feedback("nack", "pli")),
            Video(101, "H264", "packetization-mode=1;profile-level-id=42e01f"),
            Video(102, "rtx", "apt=100"),
            Video(103, "rtx", "apt=101")) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 1, Uri = "urn:ietf:params:rtp-hdrext:sdes:mid" },
                new SdpExtMap { Id = 3, Uri = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id" }
            }
        };

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        Assert.Equal(SdpMediaKind.Video, answer.Kind);
        Assert.Equal([100, 101, 102, 103], answer.PayloadTypes.ToArray());
        Assert.Equal("packetization-mode=1;profile-level-id=42e01f", FmtpOf(answer, 101));
        Assert.Equal("apt=100", FmtpOf(answer, 102));
        Assert.Equal("apt=101", FmtpOf(answer, 103));
        Assert.Equal(["100 ccm fir", "100 nack", "100 nack pli"], Feedback(answer));
        Assert.Equal(["1 urn:ietf:params:rtp-hdrext:sdes:mid", "3 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id"], ExtMaps(answer));
        Assert.Equal("v1", answer.Mid);
        Assert.Equal(SdpMediaDirection.SendRecv, answer.Direction);
    }

    [Fact]
    public void Rfc9429Section7_1_AudioAnswerMatchesTheAnswerTheRfcPrints()
    {
        SdpMediaSection offer = Parse(Rfc9429AudioOffer);
        SdpMediaOfferOptions local = new()
        {
            Kind = SdpMediaKind.Audio,
            Formats = new SdpMediaFormat[]
            {
                new() { RtpMap = new() { PayloadType = 96, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 } },
                new() { RtpMap = new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } },
                new() { RtpMap = new() { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000 } },
                new() { RtpMap = new() { PayloadType = 97, EncodingName = "telephone-event", ClockRate = 8000 }, Fmtp = "0-15" },
                new() { RtpMap = new() { PayloadType = 98, EncodingName = "telephone-event", ClockRate = 48000 }, Fmtp = "0-15" }
            },
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 1, Uri = "urn:ietf:params:rtp-hdrext:sdes:mid" },
                new SdpExtMap { Id = 2, Uri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level" }
            }
        };

        Assert.True(Answer(offer, local, AudioSdpFormatRules.Default, out SdpMediaSection answer));

        Assert.Equal([96, 0, 8, 97, 98], answer.PayloadTypes.ToArray());
        Assert.Equal("0-15", FmtpOf(answer, 97));
        Assert.Equal("0-15", FmtpOf(answer, 98));
        Assert.Equal(["1 urn:ietf:params:rtp-hdrext:sdes:mid", "2 urn:ietf:params:rtp-hdrext:ssrc-audio-level"], ExtMaps(answer));
        Assert.Equal("a1", answer.Mid);
    }

    [Fact]
    public void Rfc9429Section5_3_1_FormatsFollowTheLocalPreferenceOrder_ElseTheOffersOrder_AndLeaveOutUnsupportedFormats()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
m=video 9 UDP/TLS/RTP/SAVPF 96 97 98 99
c=IN IP4 0.0.0.0
a=mid:v
a=rtpmap:96 VP8/90000
a=rtpmap:97 VP9/90000
a=rtpmap:98 H264/90000
a=rtpmap:99 AV1/90000
""";
        SdpMediaSection offer = Parse(Offer);
        SdpMediaOfferOptions local = VideoLocal(Video(1, "H264"), Video(2, "VP8"), Video(3, "VP9"));

        // Codec preferences set: the local order, "regardless of what was offered".
        Assert.True(Answer(offer, local, SdpFormatRules.Empty, out SdpMediaSection localOrder));
        Assert.Equal([98, 96, 97], localOrder.PayloadTypes.ToArray());

        // Otherwise the offered order, "excluding any currently unsupported formats": AV1 is gone.
        Assert.True(Answer(offer, local, SdpFormatRules.Empty, out SdpMediaSection offeredOrder, new SdpAnswerPolicy { PreferRemoteOrder = true }));
        Assert.Equal([96, 97, 98], offeredOrder.PayloadTypes.ToArray());
        Assert.DoesNotContain(offeredOrder.RtpMaps.ToArray(), map => map.EncodingName == "AV1");
    }

    [Fact]
    public void Rfc9429Section5_3_1_AnAnswerNeedsAtLeastOneOfferedFormat_ElseTheSectionIsRejected()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);

        // The local side has VP9 only: no format in common.
        Assert.False(Answer(offer, VideoLocal(Video(5, "VP9")), Rtx, out _));

        // The rejected answer of the section: port 0, the offered formats and mid, RFC 3264 section 6.
        SdpMediaSection rejected = SdpMediaNegotiator.CreateRejected(offer);
        Assert.Equal(0, rejected.Port);
        Assert.Equal("v1", rejected.Mid);
        Assert.Equal([100, 101, 102, 103], rejected.PayloadTypes.ToArray());
        Assert.Equal(SdpMediaDirection.Inactive, rejected.Direction);

        // RTX alone is no format in common: it supports a primary, it is not one.
        SdpMediaOfferOptions rtxOnly = VideoLocal(Video(102, "rtx", "apt=100"));
        Assert.False(Answer(offer, rtxOnly, Rtx, out _));
    }

    [Fact]
    public void Rfc9429Section5_3_1_RtxIsAnsweredOnlyWhenOffered_AndPairedThroughApt()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);
        SdpMediaOfferOptions local = VideoLocal(
            Video(10, "VP8"),
            Video(11, "rtx", "apt=10"),
            Video(12, "H264", "packetization-mode=1;profile-level-id=42e01f"),
            Video(13, "rtx", "apt=12"));

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));
        Assert.Equal([100, 102, 101, 103], answer.PayloadTypes.ToArray());
        Assert.Equal("apt=100", FmtpOf(answer, 102));
        Assert.Equal("apt=101", FmtpOf(answer, 103));

        // The offer carries no RTX: the answer has none, though the local side supports it.
        const string NoRtx = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
m=video 9 UDP/TLS/RTP/SAVPF 100 101
c=IN IP4 0.0.0.0
a=rtpmap:100 VP8/90000
a=rtpmap:101 H264/90000
""";
        Assert.True(Answer(Parse(NoRtx), local, Rtx, out SdpMediaSection withoutRtx));
        Assert.Equal([100, 101], withoutRtx.PayloadTypes.ToArray());

        // The local side lists no RTX for H.264: only the VP8 RTX is answered.
        SdpMediaOfferOptions onlyVp8Rtx = VideoLocal(Video(10, "VP8"), Video(11, "rtx", "apt=10"), Video(12, "H264", "packetization-mode=1;profile-level-id=42e01f"));
        Assert.True(Answer(offer, onlyVp8Rtx, Rtx, out SdpMediaSection one));
        Assert.Equal([100, 102, 101], one.PayloadTypes.ToArray());

        // Policy SingleCodec keeps the first primary and the RTX that goes with it.
        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection single, new SdpAnswerPolicy { SingleCodec = true }));
        Assert.Equal([100, 102], single.PayloadTypes.ToArray());
    }

    [Fact]
    public void Rfc9429Section5_3_1_RtcpFeedbackIsKeptOnlyWhenOfferedAndSupported()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);

        // Local: nack and transport-cc and goog-remb; offered for 100: ccm fir, nack, nack pli.
        SdpMediaOfferOptions local = VideoLocal(
            Video(100, "VP8", null, Feedback("nack"), Feedback("transport-cc"), Feedback("nack", "pli")),
            Video(101, "H264", "packetization-mode=1;profile-level-id=42e01f", Feedback("nack"))) with
        {
            WildcardRtcpFeedback = new[] { Feedback("goog-remb") }
        };

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        // 100: nack and nack pli (offered and supported); transport-cc is not offered. 101: nack was offered for 100 only.
        Assert.Equal(["100 nack", "100 nack pli"], Feedback(answer));
    }

    [Theory]
    [InlineData(SdpMediaDirection.SendOnly, SdpMediaDirection.SendRecv, SdpMediaDirection.RecvOnly)]
    [InlineData(SdpMediaDirection.RecvOnly, SdpMediaDirection.SendRecv, SdpMediaDirection.SendOnly)]
    [InlineData(SdpMediaDirection.SendRecv, SdpMediaDirection.SendRecv, SdpMediaDirection.SendRecv)]
    [InlineData(SdpMediaDirection.SendRecv, SdpMediaDirection.RecvOnly, SdpMediaDirection.RecvOnly)]
    [InlineData(SdpMediaDirection.SendOnly, SdpMediaDirection.SendOnly, SdpMediaDirection.Inactive)]
    [InlineData(SdpMediaDirection.RecvOnly, SdpMediaDirection.RecvOnly, SdpMediaDirection.Inactive)]
    [InlineData(SdpMediaDirection.Inactive, SdpMediaDirection.SendRecv, SdpMediaDirection.Inactive)]
    public void Rfc9429Section5_3_1_TheDirectionIsTheOfferedDirectionReversedAndIntersectedWithTheLocalOne(SdpMediaDirection offered, SdpMediaDirection local, SdpMediaDirection expected)
    {
        // RFC 9429 section 5.3.1: "offered as sendonly and the local transceiver is sendrecv ... recvonly".
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with { Direction = offered };

        Assert.True(Answer(offer, VideoLocal(Video(1, "VP8")) with { Direction = local }, Rtx, out SdpMediaSection answer));

        Assert.Equal(expected, answer.Direction);
    }

    [Fact]
    public void Rfc9429Section5_3_1_AMediaKindThatDiffersIsNotAnswered()
    {
        Assert.False(Answer(Parse(Rfc9429AudioOffer), VideoLocal(Video(1, "VP8")), SdpFormatRules.Empty, out _));
    }

    // ---- RFC 9429 section 5.10

    [Fact]
    public void Rfc9429Section5_10_AnRtxWhosePrimaryIsAbsentFromTheSectionIsAnError()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
m=video 9 UDP/TLS/RTP/SAVPF 100 102
c=IN IP4 0.0.0.0
a=rtpmap:100 VP8/90000
a=rtpmap:102 rtx/90000
a=fmtp:102 apt=104
""";
        SdpMediaSection offer = Parse(Offer);

        Assert.False(SdpMediaNegotiator.TryValidateRemote(offer, Rtx, out SdpNegotiationError error));
        Assert.Equal(SdpNegotiationErrorKind.MissingPrimaryFormat, error.Kind);
        Assert.Equal((byte)102, error.PayloadType);
        Assert.Contains("104", error.Message, StringComparison.Ordinal);

        // The offer cannot be applied, so it gets no answer either.
        Assert.False(Answer(offer, VideoLocal(Video(1, "VP8"), Video(2, "rtx", "apt=1")), Rtx, out _));

        // An RTX with no apt at all is the same error.
        SdpMediaSection noApt = Parse(Offer.Replace("a=fmtp:102 apt=104\n", string.Empty, StringComparison.Ordinal));
        Assert.False(SdpMediaNegotiator.TryValidateRemote(noApt, Rtx, out SdpNegotiationError missing));
        Assert.Equal(SdpNegotiationErrorKind.MissingPrimaryFormat, missing.Kind);
    }

    [Fact]
    public void Rfc9429Section5_10_AnRtxWhosePrimaryIsUnsupportedIsIgnored_NotAnError()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);

        // The local side supports VP8 only: H.264 and its RTX (103) are ignored; the section is valid.
        Assert.True(SdpMediaNegotiator.TryValidateRemote(offer, Rtx, out _));
        SdpMediaOfferOptions local = VideoLocal(Video(1, "VP8"), Video(2, "rtx", "apt=1"), Video(3, "rtx", "apt=1"));
        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        Assert.Equal([100, 102], answer.PayloadTypes.ToArray());
    }

    [Fact]
    public void Rfc9429Section5_10_AnUnsupportedFormatIsIgnored()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);

        Assert.True(Answer(offer, VideoLocal(Video(1, "H264", "packetization-mode=1;profile-level-id=42e01f"), Video(2, "rtx", "apt=1")), Rtx, out SdpMediaSection answer));

        Assert.Equal([101, 103], answer.PayloadTypes.ToArray());
    }

    // ---- RFC 9429 section 5.11

    [Fact]
    public void Rfc9429Section5_11_AnAnswerWithRtcpFeedbackThatWasNotOfferedIsAnError()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);
        SdpMediaSection valid = offer with { RtcpFeedback = new[] { new SdpRtcpFeedback { PayloadType = 100, Type = "nack" } } };
        SdpMediaSection invalid = offer with
        {
            RtcpFeedback = new[]
            {
                new SdpRtcpFeedback { PayloadType = 100, Type = "nack" },
                new SdpRtcpFeedback { PayloadType = 100, Type = "transport-cc" }
            }
        };

        Assert.True(SdpMediaNegotiator.TryValidateAnswer(offer, valid, out _));
        Assert.False(SdpMediaNegotiator.TryValidateAnswer(offer, invalid, out SdpNegotiationError error));
        Assert.Equal(SdpNegotiationErrorKind.RtcpFeedbackNotOffered, error.Kind);
        Assert.Equal((byte)100, error.PayloadType);
        Assert.Contains("transport-cc", error.Message, StringComparison.Ordinal);

        // Feedback for a payload type the offer lists no such feedback for is also an error.
        SdpMediaSection otherFormat = offer with { RtcpFeedback = new[] { new SdpRtcpFeedback { PayloadType = 101, Type = "nack" } } };
        Assert.False(SdpMediaNegotiator.TryValidateAnswer(offer, otherFormat, out _));

        // A wildcard in the answer needs a wildcard in the offer.
        SdpMediaSection wildcard = offer with { RtcpFeedback = new[] { new SdpRtcpFeedback { Type = "nack" } } };
        Assert.False(SdpMediaNegotiator.TryValidateAnswer(offer, wildcard, out _));
        Assert.True(SdpMediaNegotiator.TryValidateAnswer(wildcard, wildcard, out _));
    }

    [Fact]
    public void Rfc9429Section5_11_NewFormatsAndNewExtensionValuesInTheAnswerAreAllowed()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);
        SdpMediaSection answer = offer with
        {
            PayloadTypes = new byte[] { 100, 120 },
            ExtMaps = new[] { new SdpExtMap { Id = 7, Uri = "urn:ietf:params:rtp-hdrext:toffset" } },
            RtcpFeedback = ReadOnlyMemory<SdpRtcpFeedback>.Empty
        };

        Assert.True(SdpMediaNegotiator.TryValidateAnswer(offer, answer, out _));
    }

    // ---- RFC 8285 section 7

    [Fact]
    public void Rfc8285Section7_ExtensionIdsInTheValidRangeAreNeverRemapped()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 14, Uri = "urn:a" },
                new SdpExtMap { Id = 1, Uri = "urn:b" },
                new SdpExtMap { Id = 255, Uri = "urn:c" },
                new SdpExtMap { Id = 15, Uri = "urn:d" }
            }
        };
        SdpMediaOfferOptions local = VideoLocal(Video(1, "VP8")) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 1, Uri = "urn:d" },
                new SdpExtMap { Id = 2, Uri = "urn:c" },
                new SdpExtMap { Id = 3, Uri = "urn:b" },
                new SdpExtMap { Id = 4, Uri = "urn:a" }
            }
        };

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        // The answer keeps the offer's identifiers, in the local order.
        Assert.Equal(["15 urn:d", "255 urn:c", "1 urn:b", "14 urn:a"], ExtMaps(answer));
    }

    [Fact]
    public void Rfc8285Section7_AnExtensionTheAnswererDoesNotSupportIsRemoved()
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);
        SdpMediaOfferOptions local = VideoLocal(Video(1, "VP8")) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 9, Uri = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id" },
                new SdpExtMap { Id = 10, Uri = "urn:not-offered" }
            }
        };

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        // "urn:...:sdes:mid" is offered but not wanted; "urn:not-offered" is wanted but not offered.
        Assert.Equal(["3 urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id"], ExtMaps(answer));
    }

    [Theory]
    [InlineData("sendonly", null, "recvonly")]
    [InlineData("sendonly", "sendrecv", "recvonly")]
    [InlineData("sendonly", "recvonly", "recvonly")]
    [InlineData("recvonly", null, "sendonly")]
    [InlineData("recvonly", "sendonly", "sendonly")]
    [InlineData("sendrecv", null, null)]
    [InlineData("sendrecv", "recvonly", "recvonly")]
    [InlineData("inactive", null, "inactive")]
    [InlineData(null, null, null)]
    [InlineData(null, "recvonly", "recvonly")]
    public void Rfc8285Section7_ASendonlyExtensionIsAnsweredRecvonly_AndARecvonlyOneSendonly(string? offered, string? local, string? expected)
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with { ExtMaps = new[] { new SdpExtMap { Id = 3, Direction = offered, Uri = "urn:x" } } };
        SdpMediaOfferOptions options = VideoLocal(Video(1, "VP8")) with { ExtMaps = new[] { new SdpExtMap { Id = 8, Direction = local, Uri = "urn:x" } } };

        Assert.True(Answer(offer, options, Rtx, out SdpMediaSection answer));

        SdpExtMap extension = Assert.Single(answer.ExtMaps.ToArray());
        Assert.Equal(3, extension.Id);
        Assert.Equal(expected, extension.Direction);
    }

    [Theory]
    [InlineData("sendonly", "sendonly")]
    [InlineData("recvonly", "recvonly")]
    public void Rfc8285Section7_AnExtensionTheAnswererCannotUseInTheOfferedDirectionIsRemoved(string offered, string local)
    {
        // The offerer sends it and the answerer only sends it (or the reverse): "SHOULD remove it from the SDP answer".
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with { ExtMaps = new[] { new SdpExtMap { Id = 3, Direction = offered, Uri = "urn:x" } } };
        SdpMediaOfferOptions options = VideoLocal(Video(1, "VP8")) with { ExtMaps = new[] { new SdpExtMap { Id = 8, Direction = local, Uri = "urn:x" } } };

        Assert.True(Answer(offer, options, Rtx, out SdpMediaSection answer));

        Assert.Empty(answer.ExtMaps.ToArray());
    }

    [Fact]
    public void Rfc8285Section7_TheRfcExample_IdsOf4096AndUpAreRemappedIntoTheValidRange()
    {
        // RFC 8285 section 7 example: the offer lists these at session level; the answerer moves the ones it wants to the
        // media level. The negotiator reads them from the section.
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 1, Uri = "URI-toffset" },
                new SdpExtMap { Id = 14, Uri = "URI-obscure" },
                new SdpExtMap { Id = 4096, Uri = "URI-gps-string" },
                new SdpExtMap { Id = 4096, Uri = "URI-gps-binary" },
                new SdpExtMap { Id = 4097, Uri = "URI-frametype" }
            }
        };

        // Video: "interested in receiving GPS in string format only ... cannot send GPS at all", not in obscure.
        SdpMediaOfferOptions video = VideoLocal(Video(1, "VP8")) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 1, Uri = "URI-toffset" },
                new SdpExtMap { Id = 2, Direction = "recvonly", Uri = "URI-gps-string" },
                new SdpExtMap { Id = 3, Uri = "URI-frametype" }
            }
        };
        Assert.True(Answer(offer, video, Rtx, out SdpMediaSection videoAnswer));
        Assert.Equal(["1 URI-toffset", "2/recvonly URI-gps-string", "3 URI-frametype"], ExtMaps(videoAnswer));

        // Audio: "not interested in transmission offsets on audio" (it only sends them): a=extmap:1/sendonly URI-toffset.
        SdpMediaOfferOptions audio = VideoLocal(Video(1, "VP8")) with
        {
            ExtMaps = new[] { new SdpExtMap { Id = 1, Direction = "sendonly", Uri = "URI-toffset" } }
        };
        Assert.True(Answer(offer, audio, Rtx, out SdpMediaSection audioAnswer));
        Assert.Equal(["1/sendonly URI-toffset"], ExtMaps(audioAnswer));
    }

    [Fact]
    public void Rfc8285Section7_OfMutuallyExclusiveAlternativesOfOneExtendedId_AtMostOneIsSelected()
    {
        // "multiple extensions with the same identifier in the extended range 4096-4351 MAY be offered. The answerer SHOULD
        // select, at most, one of the offered extensions with the same identifier and remap it to a free identifier".
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 2, Uri = "URI-a" },
                new SdpExtMap { Id = 4351, Uri = "URI-gps-string" },
                new SdpExtMap { Id = 4351, Uri = "URI-gps-binary" }
            }
        };
        SdpMediaOfferOptions local = VideoLocal(Video(1, "VP8")) with
        {
            ExtMaps = new[]
            {
                new SdpExtMap { Id = 20, Uri = "URI-gps-binary" },
                new SdpExtMap { Id = 21, Uri = "URI-gps-string" }
            }
        };

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        // The first the answerer prefers wins; the identifier 1 is free (2 is the offer's).
        Assert.Equal(["1 URI-gps-binary"], ExtMaps(answer));
    }

    [Fact]
    public void Rfc8285Section7_ARemappedIdAvoidsEveryIdTheOfferUses_AndSkipsTheReservedId15()
    {
        ReadOnlySpan<int> used = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14];
        SdpExtMap[] offered = [.. used.ToArray().Select(id => new SdpExtMap { Id = id, Uri = "urn:used" + id }), new SdpExtMap { Id = 4100, Uri = "urn:wanted" }];
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with { ExtMaps = offered };
        SdpMediaOfferOptions local = VideoLocal(Video(1, "VP8")) with { ExtMaps = new[] { new SdpExtMap { Id = 1, Uri = "urn:wanted" } } };

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        // 1-14 are the offer's, 15 is reserved in the one-byte form: the first free identifier is 16 (two-byte form).
        Assert.Equal(["16 urn:wanted"], ExtMaps(answer));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    [InlineData(4095)]
    [InlineData(4352)]
    public void Rfc8285Section7_AnIdThatIsNeitherValidNorExtendedIsNotAnswered(int id)
    {
        SdpMediaSection offer = Parse(Rfc9429VideoOffer) with { ExtMaps = new[] { new SdpExtMap { Id = id, Uri = "urn:x" } } };
        SdpMediaOfferOptions local = VideoLocal(Video(1, "VP8")) with { ExtMaps = new[] { new SdpExtMap { Id = 1, Uri = "urn:x" } } };

        Assert.True(Answer(offer, local, Rtx, out SdpMediaSection answer));

        Assert.Empty(answer.ExtMaps.ToArray());
    }

    // ---- RFC 8285 section 6

    [Fact]
    public void Rfc8285Section6_ExtmapAllowMixedIsAnsweredOnlyWhenOffered()
    {
        SdpMediaOfferOptions local = VideoLocal(Video(1, "VP8")) with
        {
            Attributes = new[]
            {
                new SdpAttribute { Name = SdpMediaNegotiator.ExtmapAllowMixedAttribute },
                new SdpAttribute { Name = "x-other", Value = "kept" }
            }
        };
        SdpMediaSection offered = Parse(Rfc9429VideoOffer) with { Attributes = new[] { new SdpAttribute { Name = "extmap-allow-mixed" } } };
        SdpMediaSection notOffered = Parse(Rfc9429VideoOffer);

        Assert.True(Answer(offered, local, Rtx, out SdpMediaSection withMixed));
        Assert.True(Answer(notOffered, local, Rtx, out SdpMediaSection withoutMixed));

        Assert.Equal(["extmap-allow-mixed", "x-other"], withMixed.Attributes.ToArray().Select(attribute => attribute.Name));
        Assert.Equal(["x-other"], withoutMixed.Attributes.ToArray().Select(attribute => attribute.Name));
    }

    [Fact]
    public void Rfc8285Section6_ASessionLevelOfferIsAnsweredOnlyWhenThisSideSupportsMixedExtensions()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 0.0.0.0
s=-
t=0 0
a=extmap-allow-mixed
m=audio 9 UDP/TLS/RTP/SAVPF 0
c=IN IP4 0.0.0.0
a=rtpmap:0 PCMU/8000
""";
        Assert.Equal(SdpStatus.Success, new SdpParser().TryParse(Offer, out SdpSessionDescription mixed));
        Assert.Equal(SdpStatus.Success, new SdpParser().TryParse(Offer.Replace("a=extmap-allow-mixed\n", string.Empty, StringComparison.Ordinal), out SdpSessionDescription plain));

        Assert.True(SdpMediaNegotiator.AnswersExtmapAllowMixed(mixed, localSupportsMixedExtensions: true));
        Assert.False(SdpMediaNegotiator.AnswersExtmapAllowMixed(mixed, localSupportsMixedExtensions: false));
        Assert.False(SdpMediaNegotiator.AnswersExtmapAllowMixed(plain, localSupportsMixedExtensions: true));
    }

    // ---- policy

    [Fact]
    public void RequireTelephoneEventClockMatch_DropsATelephoneEventOnNoCodecClock()
    {
        const string Offer = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
m=audio 4000 RTP/AVP 107 101
a=rtpmap:107 opus/48000/2
a=rtpmap:101 telephone-event/8000
""";
        SdpMediaSection offer = Parse(Offer);
        SdpMediaOfferOptions local = new()
        {
            Kind = SdpMediaKind.Audio,
            Formats = new SdpMediaFormat[]
            {
                new() { RtpMap = new() { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 } },
                new() { RtpMap = new() { PayloadType = 126, EncodingName = "telephone-event", ClockRate = 8000 } }
            }
        };

        // pjmedia keeps the first telephone-event so DTMF works with older Asterisk; the policy asks for a clock match.
        Assert.True(Answer(offer, local, AudioSdpFormatRules.Default, out SdpMediaSection fallback));
        Assert.Equal([107, 101], fallback.PayloadTypes.ToArray());
        Assert.True(Answer(offer, local, AudioSdpFormatRules.Default, out SdpMediaSection strict, new SdpAnswerPolicy { RequireTelephoneEventClockMatch = true }));
        Assert.Equal([107], strict.PayloadTypes.ToArray());
    }

    // ---- offers

    [Fact]
    public void CreateOffer_WritesFormatsFmtpAndFeedbackPerFormat_AndWildcardFeedbackLast()
    {
        SdpMediaOfferOptions local = VideoLocal(
            Video(100, "VP8", null, Feedback("nack"), Feedback("nack", "pli")),
            Video(101, "H264", "profile-level-id=42e01f"),
            Video(102, "rtx", "apt=100")) with
        {
            Port = 9,
            Direction = SdpMediaDirection.SendOnly,
            WildcardRtcpFeedback = new[] { Feedback("goog-remb") }
        };

        SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(local, "UDP/TLS/RTP/SAVPF");

        Assert.Equal(SdpMediaKind.Video, offer.Kind);
        Assert.Equal("UDP/TLS/RTP/SAVPF", offer.Protocol);
        Assert.Equal("v1", offer.Mid);
        Assert.Equal(SdpMediaDirection.SendOnly, offer.Direction);
        Assert.Equal([100, 101, 102], offer.PayloadTypes.ToArray());
        Assert.Equal(["VP8", "H264", "rtx"], offer.RtpMaps.ToArray().Select(map => map.EncodingName));
        Assert.Equal("profile-level-id=42e01f", FmtpOf(offer, 101));
        Assert.Equal("apt=100", FmtpOf(offer, 102));
        Assert.Null(FmtpOf(offer, 100));
        Assert.Equal(["100 nack", "100 nack pli", "* goog-remb"], Feedback(offer));
    }

    [Fact]
    public void CreateOffer_WritesNoRidOrSimulcastLineUnlessSet()
    {
        SdpMediaSection plain = SdpMediaNegotiator.CreateOffer(VideoLocal(Video(100, "VP8")), "UDP/TLS/RTP/SAVPF");

        Assert.Empty(plain.Attributes.ToArray());
    }

    [Fact]
    public void CreateOffer_WritesRidAndSimulcastLines_Rfc8851Section4_Rfc8853Section5_1()
    {
        // RFC 8851 section 4: a=rid:<rid-id> <direction> [pt=<fmt-list>;]<restriction>=<value>...
        // RFC 8853 section 5.1: sc-value = ( sc-send [SP sc-recv] ) / ( sc-recv [SP sc-send] ), with "~" for a paused stream.
        SdpMediaOfferOptions local = VideoLocal(Video(100, "VP8"), Video(101, "VP9")) with
        {
            Rids = new[]
            {
                new SdpRid { Id = "1", Direction = SdpRidDirection.Send, Restrictions = "pt=100;max-width=1280" },
                new SdpRid { Id = "2", Direction = SdpRidDirection.Send },
                new SdpRid { Id = "c-3_x", Direction = SdpRidDirection.Receive }
            },
            Simulcast = new SdpSimulcast { Send = "1;~2", Receive = "c-3_x" },
            Attributes = new[] { new SdpAttribute { Name = "x-first", Value = "1" } }
        };

        SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(local, "UDP/TLS/RTP/SAVPF");

        Assert.Equal(
            ["x-first:1", "rid:1 send pt=100;max-width=1280", "rid:2 send", "rid:c-3_x recv", "simulcast:send 1;~2 recv c-3_x"],
            offer.Attributes.ToArray().Select(attribute => attribute.Value is null ? attribute.Name : attribute.Name + ":" + attribute.Value));

        // The written section parses back with the same lines.
        var description = new SdpSessionDescription { Origin = "- 1 1 IN IP4 0.0.0.0", SessionName = "-", MediaSections = new[] { offer } };
        var buffer = new System.Buffers.ArrayBufferWriter<char>();
        Assert.Equal(SdpStatus.Success, new SdpWriter().TryWrite(description, buffer));
        string text = new(buffer.WrittenSpan);
        Assert.Contains("a=rid:1 send pt=100;max-width=1280\r\n", text, StringComparison.Ordinal);
        Assert.Contains("a=simulcast:send 1;~2 recv c-3_x\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateOffer_WritesReceiveOnlySimulcast()
    {
        SdpMediaOfferOptions local = VideoLocal(Video(100, "VP8")) with
        {
            Rids = new[] { new SdpRid { Id = "a", Direction = SdpRidDirection.Receive } },
            Simulcast = new SdpSimulcast { Receive = "a" }
        };

        SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(local, "UDP/TLS/RTP/SAVPF");

        Assert.Equal("recv a", offer.Attributes.ToArray().Single(attribute => attribute.Name == "simulcast").Value);
    }

    [Fact]
    public void CreateOffer_RefusesInconsistentOptions()
    {
        SdpMediaOfferOptions valid = VideoLocal(Video(100, "VP8"));

        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(valid with { Kind = SdpMediaKind.Application }, "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(VideoLocal(Video(100, "VP8"), Video(100, "VP9")), "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(VideoLocal(Video(100, "VP8", null, new SdpRtcpFeedback { PayloadType = 101, Type = "nack" })), "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(valid with { WildcardRtcpFeedback = new[] { new SdpRtcpFeedback { PayloadType = 100, Type = "nack" } } }, "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(valid with { Rids = new[] { new SdpRid { Id = "has space", Direction = SdpRidDirection.Send } } }, "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(valid with { Rids = new[] { new SdpRid { Id = "a", Direction = SdpRidDirection.Send }, new SdpRid { Id = "a", Direction = SdpRidDirection.Receive } } }, "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(valid with { Simulcast = new SdpSimulcast { Send = "a" } }, "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(valid with { Simulcast = new SdpSimulcast() }, "RTP/AVP"));
        Assert.Throws<ArgumentException>(() => SdpMediaNegotiator.CreateOffer(valid with { Rids = new[] { new SdpRid { Id = "a", Direction = SdpRidDirection.Receive } }, Simulcast = new SdpSimulcast { Send = "a" } }, "RTP/AVP"));
    }

    // ---- the registry

    [Fact]
    public void FormatRules_AreKeyedByEncodingNameWithoutCase_AndAnUnlistedEncodingFollowsTheCodecRules()
    {
        SdpFormatRules rules = SdpFormatRules.Empty.With("Rtx", RtxSdpFormatRules.Instance);

        Assert.Same(RtxSdpFormatRules.Instance, rules.Find("rtx"));
        Assert.Same(RtxSdpFormatRules.Instance, rules.Find("RTX"));
        Assert.Same(SdpCodecFormatRules.Instance, rules.Find("VP8"));
        Assert.True(rules.TryGet("rTx", out _));
        Assert.False(rules.TryGet("VP8", out _));

        // With returns a new instance; the original is unchanged.
        Assert.False(SdpFormatRules.Empty.TryGet("rtx", out _));
    }

    [Fact]
    public void FormatRules_StaticPayloadTypesBelongToTheRules()
    {
        SdpFormatRules rules = SdpFormatRules.Empty.WithStaticPayloadTypes([new SdpRtpMap { PayloadType = 31, EncodingName = "H261", ClockRate = 90000 }]);

        Assert.True(SdpMediaNegotiator.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, 31, rules, out SdpRtpMap map));
        Assert.Equal("H261", map.EncodingName);
        Assert.False(SdpMediaNegotiator.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, 31, SdpFormatRules.Empty, out _));
    }

    [Fact]
    public void FormatRules_AnAnswerNeedsTheRulesOfTheEncoding_AnRtxWithoutRulesIsAnOrdinaryCodec()
    {
        // Without the RTX rules "rtx" is an ordinary format: it matches by clock rate, counts as a primary, and keeps the local fmtp.
        SdpMediaSection offer = Parse(Rfc9429VideoOffer);

        Assert.True(Answer(offer, VideoLocal(Video(7, "rtx", "apt=9")), SdpFormatRules.Empty, out SdpMediaSection answer));
        Assert.Equal([102], answer.PayloadTypes.ToArray());
        Assert.Equal("apt=9", FmtpOf(answer, 102));
    }
}
