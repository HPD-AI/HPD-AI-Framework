#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Codecs.OpenH264.Tests;

public sealed class DecodeLimitTests
{
    private readonly FakeDecoderProvider native = new();
    private readonly CountingSink sink = new();

    private VideoCodecStatus Decode(OpenH264Decoder decoder, byte[] data, bool key = true) =>
        decoder.Decode(TestData.Encoded(data, key), (IVideoFrameSink)sink);

    private VideoCodecStatus Decode(byte[] data, OpenH264Options? options = null) =>
        Decode(new OpenH264Decoder(native, "Fake", options), data);

    [Fact]
    public void Defaults()
    {
        var options = new OpenH264Options();
        Assert.Equal((3840, 3840, 3840L * 2160), (options.MaxDecodeWidth, options.MaxDecodeHeight, options.MaxDecodePixels));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void LimitsArePositive(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenH264Options { MaxDecodeWidth = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenH264Options { MaxDecodeHeight = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenH264Options { MaxDecodePixels = value });
    }

    [Fact]
    public void ASetAtTheLimitReachesTheLibrary()
    {
        Assert.Equal(VideoCodecStatus.Success, Decode(SpsForge.AccessUnit(240, 135)));
        Assert.Equal(1, native.Decodes);
    }

    [Fact]
    public void PortraitFourKReachesTheLibrary()
    {
        Assert.Equal(VideoCodecStatus.Success, Decode(SpsForge.AccessUnit(135, 240)));
        Assert.Equal(1, native.Decodes);
    }

    // Each crops to a picture within the limits, but the library would allocate for the coded one.
    [Theory]
    [InlineData(256, 144, 1920, 1080)] // Pixels and width.
    [InlineData(241, 16, 320, 240)] // Width alone.
    [InlineData(16, 241, 240, 320)] // Height alone.
    [InlineData(240, 136, 320, 240)] // Pixels alone.
    public void ACroppedSetIsLimitedByItsCodedSize(int widthInMacroblocks, int heightInMacroblocks, int width, int height)
    {
        byte[] data = SpsForge.AccessUnit(
            widthInMacroblocks,
            heightInMacroblocks,
            cropRight: (uint)((widthInMacroblocks * 16) - width) / 2,
            cropBottom: (uint)((heightInMacroblocks * 16) - height) / 2);
        Assert.True(H264Sps.TryParse(data.AsSpan(4), out H264Sps sps));
        Assert.Equal((width, height), (sps.Width, sps.Height));

        Assert.Equal(VideoCodecStatus.UnsupportedFormat, Decode(data));
        Assert.Equal(0, native.Decodes);
    }

    [Theory]
    [InlineData(241, 135)] // Wider.
    [InlineData(240, 136)] // More pixels.
    [InlineData(135, 241)] // Taller.
    [InlineData(256, 144)] // Level 5.2 allows it, the default does not.
    [InlineData(543, 543)] // Beyond level 5.2, so it cannot be read.
    [InlineData(100_000, 100_000)]
    public void AnOversizeSetIsRefusedBeforeTheLibrary(int widthInMacroblocks, int heightInMacroblocks)
    {
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, Decode(SpsForge.AccessUnit(widthInMacroblocks, heightInMacroblocks)));
        Assert.Equal(0, native.Decodes);
    }

    [Fact]
    public void ThePixelLimitHoldsOnItsOwn()
    {
        var options = new OpenH264Options { MaxDecodePixels = 640 * 480 };
        Assert.Equal(VideoCodecStatus.Success, Decode(SpsForge.AccessUnit(40, 30), options));
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, Decode(SpsForge.AccessUnit(41, 30), options));
        Assert.Equal(1, native.Decodes);
    }

    [Theory]
    [InlineData(3, 8)]
    [InlineData(0, 8)]
    [InlineData(1, 10)]
    public void OtherFormatsAreRefused(int chromaFormat, int bitDepth)
    {
        byte[] data = SpsForge.AccessUnit(20, 15, profile: 100, chromaFormat: chromaFormat, bitDepth: bitDepth);
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, Decode(data));
        Assert.Equal(0, native.Decodes);
    }

    [Fact]
    public void UnreadableSubsetAndAmbiguousSetsAreRefused()
    {
        byte[] good = SpsForge.AccessUnit(20, 15);
        byte[][] refused =
        [
            [0, 0, 1, 0x67, 0x42], // Truncated.
            [0, 0, 1, 0xE7, .. good[5..]], // The forbidden bit.
            [0, 0, 1, 0x6F, .. good[5..]], // A subset sequence parameter set.
            [.. good, 0, 0, 3, 5], // A reserved escape, which the two parsers read differently.
            [.. good, .. SpsForge.AccessUnit(543, 543)], // Every set is read, not only the first.
        ];
        Assert.All(refused, data => Assert.Equal(VideoCodecStatus.UnsupportedFormat, Decode(data)));
        Assert.Equal(0, native.Decodes);
    }

    [Fact]
    public void ARefusalHoldsDeltasUntilAKeyFrameDecodes()
    {
        var decoder = new OpenH264Decoder(native, "Fake");
        byte[] delta = [0, 0, 1, 0x41, 0x9A];
        Assert.Equal(VideoCodecStatus.Success, Decode(decoder, SpsForge.AccessUnit(20, 15)));
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, Decode(decoder, SpsForge.AccessUnit(256, 144), key: false));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, Decode(decoder, delta, key: false));
        Assert.Equal(1, native.Decodes);
        Assert.Equal(VideoCodecStatus.Success, Decode(decoder, SpsForge.AccessUnit(20, 15)));
        Assert.Equal(VideoCodecStatus.Success, Decode(decoder, delta, key: false));
    }
}
