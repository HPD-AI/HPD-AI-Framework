#nullable enable

namespace HPD.Video.Codecs.Tests;

public sealed class H264ProfileTests
{
    [Theory]
    [InlineData(0x42, 0xC0, H264Profile.ConstrainedBaseline)]
    [InlineData(0x42, 0xE0, H264Profile.ConstrainedBaseline)]
    [InlineData(0x4D, 0x80, H264Profile.ConstrainedBaseline)]
    [InlineData(0x58, 0xC0, H264Profile.ConstrainedBaseline)]
    [InlineData(0x42, 0x00, H264Profile.Baseline)]
    [InlineData(0x42, 0x80, H264Profile.Baseline)]
    [InlineData(0x58, 0x80, H264Profile.Baseline)]
    [InlineData(0x4D, 0x00, H264Profile.Main)]
    [InlineData(0x4D, 0x40, H264Profile.Main)]
    [InlineData(0x64, 0x00, H264Profile.High)]
    [InlineData(0x64, 0x0C, H264Profile.ConstrainedHigh)]
    [InlineData(0xF4, 0x00, H264Profile.PredictiveHigh444)]
    public void Classifies_Table5(byte idc, byte iop, H264Profile expected)
    {
        Assert.True(H264Profiles.TryClassify(idc, iop, out H264Profile profile));
        Assert.Equal(expected, profile);
    }

    [Theory]
    [InlineData(0x4D, 0x20)]
    [InlineData(0x58, 0x00)]
    [InlineData(0x42, 0x01)]
    [InlineData(0x4D, 0x4C)] // cs4 and cs5: a class in an SPS, not in an fmtp value
    [InlineData(0x64, 0x08)]
    [InlineData(0x6E, 0x00)]
    [InlineData(0x7A, 0x00)]
    public void Refuses_OtherBytes(byte idc, byte iop) => Assert.False(H264Profiles.TryClassify(idc, iop, out _));

    [Fact]
    public void Levels_ReadBackAndAscend()
    {
        byte[] bytes = [10, 9, 11, 12, 13, 20, 21, 22, 30, 31, 32, 40, 41, 42, 50, 51, 52, 60, 61, 62];
        H264Level? previous = null;
        foreach (byte levelIdc in bytes)
        {
            Assert.True(H264Levels.TryRead(100, 0, levelIdc, out H264Level level));
            Assert.True(previous is null || level > previous, $"{level} after {previous}");
            previous = level;
        }

        Assert.Equal(Enum.GetValues<H264Level>().Length, bytes.Length);
        Assert.True(H264Level.Level1b > H264Level.Level1 && H264Level.Level1b < H264Level.Level1_1);
        Assert.False(H264Levels.TryRead(100, 0, 33, out _));
        Assert.False(H264Levels.TryRead(100, 0, 0, out _));
    }
}
