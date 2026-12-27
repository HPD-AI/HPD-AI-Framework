#nullable enable

using HPD.Media.Sdp;
using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Sdp.Tests.Vectors.SdpVectors;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class Vp8RuleTests
{
    [Fact]
    public void Vp8MatchesByNameAndClockAndIgnoresEveryOtherKey()
    {
        SdpMediaSection offer = Offer(Format(100, "vp8", "x-google-start-bitrate=800;unknown=1"));

        Assert.True(Answer(offer, Local(Format(96, "VP8")), out SdpMediaSection answer));
        Assert.Equal([100], answer.PayloadTypes.ToArray());
        Assert.Null(FmtpOf(answer, 100));
    }

    [Theory]
    [InlineData("max-fr=30;max-fs=3600", "max-fr=60;max-fs=1200")]
    [InlineData("max-fr=30;max-fs=3600", null)]
    [InlineData(null, "max-fr=15;max-fs=396")]
    public void TheAnswerCarriesOnlyTheLocalReceiveLimits(string? local, string? offered)
    {
        Assert.True(Answer(Offer(Format(100, "VP8", offered)), Local(Format(96, "VP8", local)), out SdpMediaSection answer));
        Assert.Equal(local, FmtpOf(answer, 100));
    }

    [Fact]
    public void ThePeersLimitsBoundTheEncoder()
    {
        VideoEncoderLimits limits = VideoSdpParameters.ReadVp8EncoderLimits("x-google-start-bitrate=800; max-fs=1200 ;max-fr=30");

        Assert.Equal(VideoEncoderLimits.FromVp8(1200, 30), limits);
        Assert.Equal(1200, limits.MaxFrameSize);
        Assert.Equal(97, limits.MaxDimension);
        Assert.Equal(30, limits.MaxFrameRate);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("max-fs=0;max-fr=-1")]
    [InlineData("max-fs=abc;max-fr=")]
    [InlineData("max-fs=99999999999")]
    public void AnAbsentOrUnreadableLimitLimitsNothing(string? fmtp)
    {
        Assert.Equal(default, VideoSdpParameters.ReadVp8EncoderLimits(fmtp));
    }
}
