#nullable enable

using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

/// <summary>The table of design V-S6 section 3.3.</summary>
public sealed class VideoSendSizesTests
{
    [Theory]
    [InlineData(959, 540, 2)]
    [InlineData(960, 540, 3)]
    [InlineData(540, 960, 3)]       // the long side, whichever it is
    [InlineData(479, 270, 1)]
    [InlineData(480, 270, 2)]
    public void TheLongSideSaysHowManySizes(int width, int height, int count)
    {
        Assert.Equal(count, VideoSendSizes.Count(width, height, new VideoSendOptions()));
    }

    [Fact]
    public void AScreenHasTwoSizesAtMost_AndSoDoesTheOption()
    {
        var screen = new VideoSendOptions { ContentHint = VideoContentHint.Detail };

        Assert.Equal(["q", "h"], VideoSendSizes.For(1920, 1080, screen).Select(static size => size.Rid));
        Assert.Equal([2.0, 1], VideoSendSizes.For(1920, 1080, screen).Select(static size => size.ScaleResolutionDownBy));
        Assert.Equal(1, VideoSendSizes.Count(400, 300, screen));
        Assert.Equal(2, VideoSendSizes.Count(1920, 1080, new VideoSendOptions { MaxEncodings = 2 }));
        Assert.Equal(1, VideoSendSizes.Count(1920, 1080, new VideoSendOptions { MaxEncodings = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoPipeline.Validate(new VideoSendOptions { MaxEncodings = 4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoPipeline.Validate(new VideoSendOptions { MaxEncodings = 0 }));
    }

    [Fact]
    public void ThreeSizes_HaveTheirNamesScalesAndBitratesByPixels()
    {
        Assert.Equal(
            [
                new VideoSendSize("q", 4, 320, 180, 30_000, 150_000, 200_000),
                new VideoSendSize("h", 2, 640, 360, 150_000, 500_000, 700_000),
                new VideoSendSize("f", 1, 1280, 720, 600_000, 2_500_000, 2_500_000),
            ],
            VideoSendSizes.For(1280, 720, new VideoSendOptions()));
    }

    [Theory]
    [InlineData(1920 * 1080, 800_000, 4_000_000, 5_000_000)]
    [InlineData(3840 * 2160, 800_000, 4_000_000, 5_000_000)]
    [InlineData(960 * 540, 350_000, 1_200_000, 1_200_000)]
    [InlineData(480 * 270, 150_000, 350_000, 450_000)]
    [InlineData(160 * 90, 30_000, 150_000, 200_000)]        // below the smallest row, that row
    [InlineData((1280 * 720 + 1920 * 1080) / 2, 700_000, 3_250_000, 3_750_000)]     // halfway in pixels, halfway in bit/s
    public void TheBitratesOfASizeAreInterpolatedByItsPixels(int pixels, long min, long target, long max)
    {
        Assert.Equal((min, target, max), VideoSendSizes.Bitrates(pixels));
    }

    [Fact]
    public void ALoneSizeKeepsTheLaddersRange_AndHasNoName()
    {
        VideoSendSize size = Assert.Single(VideoSendSizes.For(320, 240, new VideoSendOptions()));

        Assert.Equal(new VideoSendSize(null, 1, 320, 240, 30_000, VideoSendRate.DefaultMaximum(320 * 240), VideoSendRate.DefaultMaximum(320 * 240)), size);
    }

    [Fact]
    public void AnOddSideIsMadeEven()
    {
        Assert.Equal([(320, 182), (640, 364), (1282, 728)], VideoSendSizes.For(1283, 729, new VideoSendOptions()).Select(static size => (size.Width, size.Height)));
    }
}
