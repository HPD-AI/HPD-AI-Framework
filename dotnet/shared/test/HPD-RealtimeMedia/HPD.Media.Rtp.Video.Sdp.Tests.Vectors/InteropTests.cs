#nullable enable

using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Sdp.Tests.Vectors.SdpVectors;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class InteropTests
{
    private static SdpMediaOfferOptions Hpd() => Local(VideoSdpCapabilities.CreateFormats(
        [new VideoCodecCapability { Encoding = VideoEncoding.Vp8 }, .. VideoSdpCapabilities.H264], 35));

    // pion-webrtc internal/fmtp/h264.go: both keys on both sides, equal mode, equal first two bytes of profile-level-id.
    private static bool PionMatches(string? a, string? b) =>
        SdpFormatText.TryGetParameter(a, "packetization-mode", out ReadOnlySpan<char> modeA) &&
        SdpFormatText.TryGetParameter(b, "packetization-mode", out ReadOnlySpan<char> modeB) &&
        modeA.SequenceEqual(modeB) &&
        SdpFormatText.TryGetParameter(a, "profile-level-id", out ReadOnlySpan<char> idA) &&
        SdpFormatText.TryGetParameter(b, "profile-level-id", out ReadOnlySpan<char> idB) &&
        idA.Length == 6 && idB.Length == 6 &&
        Convert.FromHexString(idA[..4]).SequenceEqual(Convert.FromHexString(idB[..4]));

    [Theory]
    [InlineData("42e01f", 0)]
    [InlineData("42e01f", 1)]
    [InlineData("640032", 1)]
    [InlineData("42001f", 0)]
    [InlineData("42001f", 1)]
    [InlineData("4d001f", 0)]
    [InlineData("4d001f", 1)]
    [InlineData("42c01f", 1)]
    [InlineData("42801f", 1)]
    [InlineData("4d8028", 0)]
    public void TheAnswerIsAByteExactMatchOfTheOfferForPion(string id, int mode)
    {
        // livekit-protocol codecs.go registers the first seven.
        string offered = H264(id, mode);

        Assert.True(Answer(Offer(Format(100, "H264", offered)), Hpd(), out SdpMediaSection answer));
        Assert.Equal([100], answer.PayloadTypes.ToArray());
        Assert.True(PionMatches(offered, FmtpOf(answer, 100)), FmtpOf(answer, 100));
    }

    [Fact]
    public void TheLiveKitRegisteredSetIsAnsweredInFull()
    {
        SdpMediaFormat[] offered =
        [
            Format(96, "VP8"),
            Format(125, "H264", H264("42e01f", 0)),
            Format(108, "H264", H264("42e01f", 1)),
            Format(123, "H264", H264("640032", 1)),
            Format(104, "H264", H264("42001f", 0)),
            Format(102, "H264", H264("42001f", 1)),
            Format(39, "H264", H264("4d001f", 0)),
            Format(106, "H264", H264("4d001f", 1))
        ];

        Assert.True(Answer(Offer(offered), Hpd(), out SdpMediaSection answer));

        Assert.Equal(offered.Select(f => f.PayloadType).Order(), answer.PayloadTypes.ToArray().Order());
        foreach (SdpMediaFormat format in offered.Skip(1))
        {
            Assert.True(PionMatches(format.Fmtp, FmtpOf(answer, format.PayloadType)));
        }

        // HPD receives High at level 3.1, and level asymmetry lets the two sides differ.
        Assert.Equal(H264("64001f"), FmtpOf(answer, 123));
    }

    [Fact]
    public void ABaselineOnlySipPeerIsAnswered()
    {
        SdpMediaSection offer = Parse("""
            v=0
            o=- 1 1 IN IP4 192.0.2.1
            s=-
            c=IN IP4 192.0.2.1
            t=0 0
            m=video 40000 RTP/AVP 99
            a=rtpmap:99 H264/90000
            a=fmtp:99 profile-level-id=42801f
            """);

        Assert.True(Answer(offer, Hpd(), out SdpMediaSection answer));
        Assert.Equal([99], answer.PayloadTypes.ToArray());
        Assert.Equal("level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42801f", FmtpOf(answer, 99));
    }

    // RFC 9429 section 7.1, the video section of offer-A1.
    [Fact]
    public void Rfc9429Section7_1VideoOfferIsAnswered()
    {
        SdpMediaSection offer = Parse("""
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
            a=rtcp-fb:100 ccm fir
            a=rtcp-fb:100 nack
            a=rtcp-fb:100 nack pli
            """);
        SdpMediaOfferOptions local = Local(
            VideoSdpCapabilities.CreateFormat(new VideoCodecCapability { Encoding = VideoEncoding.Vp8 }, 100),
            Format(101, "H264", "packetization-mode=1;profile-level-id=42e01f"),
            Format(102, "rtx", "apt=100"),
            Format(103, "rtx", "apt=101"));

        Assert.True(Answer(offer, local, out SdpMediaSection answer, AudioSdpFormatRules.WithRtx.With(VideoSdpFormatRules.Default)));

        Assert.Equal([100, 101, 102, 103], answer.PayloadTypes.ToArray());
        Assert.Equal("packetization-mode=1;profile-level-id=42e01f;level-asymmetry-allowed=1", FmtpOf(answer, 101));
        Assert.Equal("apt=100", FmtpOf(answer, 102));
        Assert.Equal("apt=101", FmtpOf(answer, 103));
        Assert.Equal(
            ["nack", "nack pli", "ccm fir"],
            answer.RtcpFeedback.ToArray().Where(i => i.PayloadType == 100).Select(i => i.Parameters is null ? i.Type : i.Type + " " + i.Parameters));
    }

    // libwebrtc appends red, ulpfec and flexfec-03 to a video offer, with an RTX for RED.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RedAndFecAndTheirRtxAreLeftUnanswered(bool composedWithAudio)
    {
        SdpFormatRules rules = composedWithAudio
            ? AudioSdpFormatRules.WithRtx.With(VideoSdpFormatRules.Default)
            : VideoSdpFormatRules.Default.With("rtx", RtxSdpFormatRules.Instance);
        SdpMediaSection offer = Offer(
            Format(96, "VP8"),
            Format(97, "rtx", "apt=96"),
            Format(116, "red"),
            Format(117, "rtx", "apt=116"),
            Format(118, "ulpfec"),
            Format(119, "flexfec-03", "repair-window=10000000"));
        SdpMediaOfferOptions local = Local(Format(96, "VP8"), Format(97, "rtx"));

        Assert.True(Answer(offer, local, out SdpMediaSection answer, rules));

        Assert.Equal([96, 97], answer.PayloadTypes.ToArray());
    }
}
