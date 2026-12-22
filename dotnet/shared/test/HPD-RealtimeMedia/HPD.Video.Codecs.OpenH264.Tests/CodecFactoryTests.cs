#nullable enable

namespace HPD.Video.Codecs.OpenH264.Tests;

public sealed class CodecFactoryTests
{
    private readonly OpenH264CodecFactory factory = new(new FakeProviderFactory());

    [Fact]
    public void Capabilities_EncodeThreeProfilesAndDecodeFive()
    {
        Assert.Equal(
            [H264Profile.ConstrainedBaseline, H264Profile.Baseline, H264Profile.Main],
            factory.Capabilities.Where(c => c.CanEncode).Select(c => c.H264Profile!.Value));
        Assert.Equal(5, factory.Capabilities.Count(c => c.CanDecode && c.Encoding == VideoEncoding.H264));
    }

    [Fact]
    public void TryCreateEncoder_ConfiguresOrSaysWhy()
    {
        EncodedVideoFormat format = TestData.Format();
        Assert.True(factory.TryCreateEncoder(format, TestData.Configuration(), out IVideoEncoder? encoder, out string? reason));
        Assert.Null(reason);
        Assert.Equal("Fake", encoder.Info.Implementation);

        Assert.False(factory.TryCreateEncoder(format, TestData.Configuration(641, 360), out _, out reason));
        Assert.Contains("even", reason);
        Assert.False(factory.TryCreateEncoder(TestData.Format(H264Profile.Main), TestData.Configuration(), out _, out reason));
        Assert.Contains("format", reason);
    }

    [Fact]
    public void TryCreateDecoder_AcceptsH264Only()
    {
        Assert.True(factory.TryCreateDecoder(TestData.Format(H264Profile.High), out _, out _));
        Assert.False(factory.TryCreateDecoder(new EncodedVideoFormat { Encoding = VideoEncoding.Vp8 }, out _, out string? reason));
        Assert.NotNull(reason);
        Assert.False(factory.TryCreateDecoder(TestData.Format(H264Profile.PredictiveHigh444), out _, out _));
    }

    [Fact]
    public void ACodecSetFallsThroughIt()
    {
        var set = new VideoCodecSet(factory);
        Assert.True(set.TryCreateDecoder(TestData.Format(), out _, out _));
    }

    [Fact]
    public void AMissingLibraryIsRefusedWithTheLicenceHint()
    {
        var options = new OpenH264Options { LibraryPath = Path.Combine(AppContext.BaseDirectory, "no-such-openh264.so") };
        Assert.False(OpenH264CodecFactory.TryCreate(options, out OpenH264CodecFactory? none, out string? error));
        Assert.Null(none);
        Assert.Contains("README", error);
    }
}
