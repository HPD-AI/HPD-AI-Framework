#nullable enable

using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Sdp.Tests.Vectors.SdpVectors;

namespace HPD.Media.Rtp.Video.Sdp.Tests.Vectors;

public sealed class H264EncoderLimitsTests
{
    [Fact]
    public void TheLimitsAreThoseOfTheLevelTables()
    {
        Assert.True(VideoSdpParameters.TryReadH264EncoderLimits(H264("42e01f"), H264("42e01f"), out VideoEncoderLimits limits));

        Assert.Equal(VideoEncoderLimits.FromH264(H264Profile.ConstrainedBaseline, H264Level.Level3_1), limits);
        Assert.Equal(3600, limits.MaxFrameSize);
        Assert.Equal(108_000, limits.MaxMacroblocksPerSecond);
        Assert.Equal(14_000_000, limits.MaxBitrate);
    }

    [Fact]
    public void ThePeersMaxParametersTakeThePlaceOfTheLevelValues()
    {
        Assert.True(VideoSdpParameters.TryReadH264EncoderLimits(
            H264("64001f") + ";max-fs=8192;max-mbps=245760;max-br=20000",
            H264("64001f") + ";max-fs=1;max-mbps=1;max-br=1",
            out VideoEncoderLimits limits));

        Assert.Equal(VideoEncoderLimits.FromH264(H264Profile.High, H264Level.Level3_1, 8192, 245_760, 20_000), limits);
        Assert.Equal(25_000_000, limits.MaxBitrate);
    }

    [Theory]
    [InlineData("42e01f", true, "42e015", true, H264Level.Level3_1)]
    [InlineData("42e015", true, "42e01f", true, H264Level.Level2_1)]
    [InlineData("42e01f", false, "42e015", true, H264Level.Level2_1)]
    [InlineData("42e01f", true, "42e015", false, H264Level.Level2_1)]
    [InlineData("42e015", false, "42e01f", false, H264Level.Level2_1)]
    public void TheSendingLevelIsThePeersWithAsymmetryAndTheLowerOtherwise(
        string peer, bool peerAsymmetry, string local, bool localAsymmetry, H264Level level)
    {
        Assert.True(VideoSdpParameters.TryReadH264EncoderLimits(
            H264(peer, asymmetry: peerAsymmetry), H264(local, asymmetry: localAsymmetry), out VideoEncoderLimits limits));
        Assert.Equal(VideoEncoderLimits.FromH264(H264Profile.ConstrainedBaseline, level), limits);
    }

    [Fact]
    public void AnUnreadableFmtpGivesNoLimits()
    {
        Assert.False(VideoSdpParameters.TryReadH264EncoderLimits("profile-level-id=zz", H264("42e01f"), out _));
        Assert.False(VideoSdpParameters.TryReadH264EncoderLimits(H264("42e01f"), "profile-level-id=zz", out _));
    }
}
