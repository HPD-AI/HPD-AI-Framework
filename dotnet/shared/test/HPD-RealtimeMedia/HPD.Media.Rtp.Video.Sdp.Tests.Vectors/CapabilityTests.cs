#nullable enable

using HPD.Media.Sdp;
using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Sdp.Tests.Vectors.SdpVectors;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class CapabilityTests
{
    [Fact]
    public void TheH264ListIsEncodedUnderThreeProfilesAndDecodedUnderHighToo()
    {
        Assert.Equal(
            [
                (H264Profile.Baseline, true, true),
                (H264Profile.ConstrainedBaseline, true, true),
                (H264Profile.Main, true, true),
                (H264Profile.ConstrainedHigh, false, true),
                (H264Profile.High, false, true)
            ],
            VideoSdpCapabilities.H264.Select(c => (c.H264Profile!.Value, c.CanEncode, c.CanDecode)));
        Assert.All(VideoSdpCapabilities.H264, c => Assert.Equal(VideoEncoding.H264, c.Encoding));
    }

    [Fact]
    public void TheFormatsAreFullyExplicitWithAPayloadTypeFreeAfterEach()
    {
        SdpMediaFormat[] formats = VideoSdpCapabilities.CreateFormats(
            [new VideoCodecCapability { Encoding = VideoEncoding.Vp8 }, .. VideoSdpCapabilities.H264], 96);

        Assert.Equal(
            [
                "96 VP8/90000 ",
                "98 H264/90000 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42001f",
                "100 H264/90000 level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42001f",
                "102 H264/90000 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f",
                "104 H264/90000 level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=42e01f",
                "106 H264/90000 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=4d001f",
                "108 H264/90000 level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=4d001f",
                "110 H264/90000 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=640c1f",
                "112 H264/90000 level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=640c1f",
                "114 H264/90000 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=64001f",
                "116 H264/90000 level-asymmetry-allowed=1;packetization-mode=0;profile-level-id=64001f"
            ],
            formats.Select(f => $"{f.PayloadType} {f.RtpMap.EncodingName}/{f.RtpMap.ClockRate} {f.Fmtp}"));
        Assert.All(formats, f => Assert.Equal(
            ["nack", "nack pli", "ccm fir", "transport-cc", "goog-remb"],
            f.RtcpFeedback.ToArray().Select(i => i.Parameters is null ? i.Type : i.Type + " " + i.Parameters)));
    }

    [Fact]
    public void PayloadTypesAbove127AndUnknownCapabilitiesAreRefused()
    {
        VideoCodecCapability vp8 = new() { Encoding = VideoEncoding.Vp8 };

        Assert.Throws<ArgumentException>(() => VideoSdpCapabilities.CreateFormats(VideoSdpCapabilities.H264, 110));
        Assert.Throws<ArgumentException>(() => VideoSdpCapabilities.CreateFormat(vp8, 128));
        Assert.Throws<ArgumentException>(() => VideoSdpCapabilities.CreateFormat(new VideoCodecCapability { Encoding = VideoEncoding.H264 }, 96));
        Assert.Throws<ArgumentException>(() => VideoSdpCapabilities.CreateFormat(new VideoCodecCapability { Encoding = 0 }, 96));
        Assert.Throws<ArgumentException>(() => VideoSdpCapabilities.CreateFormat(VideoSdpCapabilities.H264[0], 96, (H264PacketizationMode)2));
        Assert.Equal("f4001f", VideoSdpCapabilities.CreateFormat(
            new VideoCodecCapability { Encoding = VideoEncoding.H264, H264Profile = H264Profile.PredictiveHigh444 }, 96).Fmtp![^6..]);
    }

    [Fact]
    public void AnOfferOfTheCapabilitiesAnsweredByThemKeepsEveryFormatAndItsFeedback()
    {
        SdpMediaFormat[] formats = VideoSdpCapabilities.CreateFormats(VideoSdpCapabilities.H264, 96);

        Assert.True(Answer(Offer(formats), Local(formats), out SdpMediaSection answer));
        Assert.Equal(formats.Select(f => f.PayloadType), answer.PayloadTypes.ToArray());
        Assert.All(formats, f => Assert.Equal(f.Fmtp, FmtpOf(answer, f.PayloadType)));
        Assert.Equal(formats.Length * 5, answer.RtcpFeedback.Length);
    }
}
