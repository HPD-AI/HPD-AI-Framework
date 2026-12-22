#nullable enable

namespace HPD.Video.Codecs.Tests;

public sealed class VideoEncoderLimitsTests
{
    private static VideoEncoderConfiguration Configuration(VideoEncoding encoding, int width, int height, double frameRate) => new()
    {
        Format = new EncodedVideoFormat { Encoding = encoding },
        Width = width,
        Height = height,
        MaxFrameRate = frameRate,
    };

    [Fact]
    public void Default_LimitsNothing() =>
        Assert.True(default(VideoEncoderLimits).Validate(Configuration(VideoEncoding.Vp8, 16384, 16384, 1000), out _));

    [Fact]
    public void Vp8_DerivesAreaDimensionAndRate()
    {
        VideoEncoderLimits limits = VideoEncoderLimits.FromVp8(maxFs: 1200, maxFr: 30);

        Assert.Equal(1200, limits.MaxFrameSize);
        Assert.Equal(97, limits.MaxDimension); // floor(sqrt(9600))
        Assert.Equal(30, limits.MaxFrameRate);
        Assert.Null(limits.MaxMacroblocksPerSecond);
        Assert.Null(limits.MaxBitrate);
    }

    [Theory]
    [InlineData(640, 480, 30, true)] // 1200 macroblocks exactly
    [InlineData(641, 480, 30, false)] // over the area
    [InlineData(640, 481, 30, false)]
    [InlineData(1552, 192, 30, true)] // 97 macroblocks wide
    [InlineData(1553, 16, 30, false)] // 98 macroblocks wide
    [InlineData(16, 1553, 30, false)]
    [InlineData(640, 480, 30.5, false)] // over max-fr
    public void Vp8_HoldsAConfigurationToThem(int width, int height, double frameRate, bool valid)
    {
        VideoEncoderLimits limits = VideoEncoderLimits.FromVp8(maxFs: 1200, maxFr: 30);

        Assert.Equal(valid, limits.Validate(Configuration(VideoEncoding.Vp8, width, height, frameRate), out string? reason));
        Assert.Equal(valid, reason is null);
    }

    [Fact]
    public void Vp8_CountsPixelsAndH264CountsMacroblocks()
    {
        // 17x256 is 4352 pixels, within 17 x 256, but takes 2 x 16 = 32 macroblocks.
        var limits = new VideoEncoderLimits { MaxFrameSize = 17 };

        Assert.True(limits.Validate(Configuration(VideoEncoding.Vp8, 17, 256, 30), out _));
        Assert.False(limits.Validate(Configuration(VideoEncoding.H264, 17, 256, 30), out _));
    }

    [Theory]
    [InlineData(H264Level.Level1, 99, 1_485, 28, 64_000)]
    [InlineData(H264Level.Level1b, 99, 1_485, 28, 128_000)]
    [InlineData(H264Level.Level1_3, 396, 11_880, 56, 768_000)]
    [InlineData(H264Level.Level3, 1_620, 40_500, 113, 10_000_000)]
    [InlineData(H264Level.Level3_1, 3_600, 108_000, 169, 14_000_000)]
    [InlineData(H264Level.Level4, 8_192, 245_760, 256, 20_000_000)]
    [InlineData(H264Level.Level5_2, 36_864, 2_073_600, 543, 240_000_000)]
    [InlineData(H264Level.Level6_2, 139_264, 16_711_680, 1_055, 800_000_000)]
    public void H264_DerivesTableA1(H264Level level, int maxFs, long maxMbps, int dimension, long bitrate)
    {
        VideoEncoderLimits limits = VideoEncoderLimits.FromH264(H264Profile.ConstrainedBaseline, level);

        Assert.Equal(maxFs, limits.MaxFrameSize);
        Assert.Equal(maxMbps, limits.MaxMacroblocksPerSecond);
        Assert.Equal(dimension, limits.MaxDimension);
        Assert.Equal(bitrate, limits.MaxBitrate);
        Assert.Null(limits.MaxFrameRate);
    }

    [Theory]
    [InlineData(H264Profile.Main, 14_000_000)]
    [InlineData(H264Profile.High, 17_500_000)]
    [InlineData(H264Profile.ConstrainedHigh, 17_500_000)]
    [InlineData(H264Profile.PredictiveHigh444, 56_000_000)]
    public void H264_ScalesTheBitrateByTheProfile(H264Profile profile, long bitrate) =>
        Assert.Equal(bitrate, VideoEncoderLimits.FromH264(profile, H264Level.Level3_1).MaxBitrate);

    [Fact]
    public void H264_TakesTheDeclaredParametersInPlaceOfTheLevels()
    {
        VideoEncoderLimits limits = VideoEncoderLimits.FromH264(
            H264Profile.ConstrainedBaseline, H264Level.Level3_1, maxFs: 8_160, maxMbps: 244_800, maxBr: 20_000);

        Assert.Equal(8_160, limits.MaxFrameSize);
        Assert.Equal(255, limits.MaxDimension);
        Assert.Equal(244_800, limits.MaxMacroblocksPerSecond);
        Assert.Equal(20_000_000, limits.MaxBitrate);
        Assert.True(limits.Validate(Configuration(VideoEncoding.H264, 1920, 1080, 30), out _));
    }

    [Theory]
    [InlineData(1280, 720, 30, true)] // 3600 macroblocks, 108000 a second
    [InlineData(1280, 720, 31, false)] // over MaxMBPS
    [InlineData(1296, 720, 1, false)] // over MaxFS
    [InlineData(2720, 16, 1, false)] // 170 macroblocks wide
    [InlineData(640, 480, 90, true)] // 1200 macroblocks, 108000 a second
    public void H264_HoldsAConfigurationToItsLevel(int width, int height, double frameRate, bool valid)
    {
        VideoEncoderLimits limits = VideoEncoderLimits.FromH264(H264Profile.ConstrainedBaseline, H264Level.Level3_1);

        Assert.Equal(valid, limits.Validate(Configuration(VideoEncoding.H264, width, height, frameRate), out string? reason));
        Assert.Equal(valid, reason is null);
    }

    [Theory]
    [InlineData(0, 16, 30)]
    [InlineData(16, -1, 30)]
    [InlineData(16, 16, 0)]
    [InlineData(16, 16, double.NaN)]
    [InlineData(16, 16, double.PositiveInfinity)]
    public void Validate_RefusesWhatIsNoSizeOrRate(int width, int height, double frameRate) =>
        Assert.False(default(VideoEncoderLimits).Validate(Configuration(VideoEncoding.Vp8, width, height, frameRate), out _));

    [Fact]
    public void Derivations_RefuseNonPositiveParameters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoEncoderLimits.FromVp8(maxFs: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoEncoderLimits.FromVp8(maxFr: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoEncoderLimits.FromH264(H264Profile.Main, H264Level.Level1, maxBr: 0));
    }

    [Fact]
    public void Rates_SumTheirLayers()
    {
        Assert.Equal(500_000, VideoEncoderRates.SingleLayer(500_000, 30).TotalBitrate);
        Assert.Equal(6, new VideoEncoderRates(new long[] { 1, 2, 3 }, 15).TotalBitrate);
    }
}
