#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Codecs.OpenH264.Tests;

public sealed class EncoderAdapterTests
{
    private readonly FakeProviderFactory providers = new();
    private readonly CapturingSink sink = new();

    private OpenH264Encoder Configured(VideoEncoderConfiguration? configuration = null)
    {
        var encoder = new OpenH264Encoder(providers);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(configuration ?? TestData.Configuration()));
        return encoder;
    }

    private static VideoFrame Frame(int index = 0, int width = 640, int height = 360) => TestData.Pattern(width, height, index);

    [Fact]
    public async Task UnconfiguredAndDisposedEncodersSaySo()
    {
        var encoder = new OpenH264Encoder(providers);
        Assert.Equal(VideoCodecStatus.NotConfigured, encoder.Encode(Frame(), sink));
        await encoder.DisposeAsync();
        Assert.Equal(VideoCodecStatus.Disposed, encoder.Encode(Frame(), sink));
        Assert.Equal(VideoCodecStatus.Disposed, encoder.Configure(TestData.Configuration()));
    }

    [Fact]
    public void Configure_MapsTheConfigurationToSettings()
    {
        VideoEncoderConfiguration configuration = TestData.Configuration() with { ContentHint = VideoContentHint.Text, KeyFrameInterval = 90, Threads = 2 };
        Configured(configuration);

        OpenH264EncoderSettings settings = Assert.Single(providers.Settings);
        Assert.Equal((640, 360, 30.0), (settings.Width, settings.Height, settings.FrameRate));
        Assert.Equal(691_200, settings.Bitrate);
        Assert.Equal(1188, settings.MaxSliceSize);
        Assert.True(settings.ScreenContent);
        Assert.Equal((90, 2), (settings.KeyFrameInterval, settings.Threads));
        Assert.Null(settings.Level);
    }

    [Theory]
    [InlineData(VideoContentHint.Motion)]
    [InlineData(VideoContentHint.Detail)]
    public void Configure_UsesTheCameraTuningExceptForText(VideoContentHint hint)
    {
        Configured(TestData.Configuration() with { ContentHint = hint });
        Assert.False(providers.Settings[0].ScreenContent);
    }

    [Theory]
    [InlineData(641, 360)]
    [InlineData(640, 361)]
    [InlineData(14, 16)]
    [InlineData(4098, 16)]
    [InlineData(4096, 2320)]
    public void Configure_RefusesSizes(int width, int height)
    {
        var encoder = new OpenH264Encoder(providers);
        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, encoder.Configure(TestData.Configuration(width, height)));
        Assert.Empty(providers.Settings);
    }

    [Theory]
    [InlineData(H264Profile.High)]
    [InlineData(H264Profile.ConstrainedHigh)]
    [InlineData(H264Profile.PredictiveHigh444)]
    public void Configure_RefusesProfilesItDoesNotEmit(H264Profile profile)
    {
        var encoder = new OpenH264Encoder(providers);
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, encoder.Configure(TestData.Configuration(profile: profile)));
    }

    [Fact]
    public void Configure_RefusesOtherFormatsAndModes()
    {
        var encoder = new OpenH264Encoder(providers);
        VideoEncoderConfiguration vp8 = TestData.Configuration() with { Format = new EncodedVideoFormat { Encoding = VideoEncoding.Vp8 } };
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, encoder.Configure(vp8));
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, encoder.Configure(TestData.Configuration(mode: (H264PacketizationMode)2)));
        Assert.Equal(
            VideoCodecStatus.UnsupportedConfiguration,
            encoder.Configure(TestData.Configuration() with { ScalabilityMode = VideoScalabilityMode.L1T2 }));
        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, encoder.Configure(TestData.Configuration() with { KeyFrameInterval = 0 }));
    }

    [Fact]
    public void Configure_Mode0_NeedsASliceLimitAbove400()
    {
        var encoder = new OpenH264Encoder(providers);
        VideoEncoderConfiguration single = TestData.Configuration(mode: H264PacketizationMode.SingleNal);
        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, encoder.Configure(single with { MaxEncodedUnitSize = 400 }));
        Assert.Empty(providers.Settings);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(single with { MaxEncodedUnitSize = 401 }));
        Assert.Equal(401, providers.Settings[^1].MaxSliceSize);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(single));
        Assert.Equal(1188, providers.Settings[^1].MaxSliceSize);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(TestData.Configuration() with { MaxEncodedUnitSize = 400 }));
    }

    [Fact]
    public void Configure_RefusesBeyondPeerLimits()
    {
        var encoder = new OpenH264Encoder(providers);
        VideoEncoderConfiguration configuration = TestData.Configuration() with
        {
            PeerLimits = new VideoEncoderLimits { MaxFrameSize = 396 },
        };
        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, encoder.Configure(configuration));
        Assert.Empty(providers.Settings);
    }

    [Fact]
    public void Level_IsEnforcedAndSignalledOnlyWithoutAsymmetry()
    {
        var encoder = new OpenH264Encoder(providers);
        Assert.Equal(
            VideoCodecStatus.UnsupportedConfiguration,
            encoder.Configure(TestData.Configuration(1280, 720, level: H264Level.Level3, asymmetry: false)));
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(TestData.Configuration(1280, 720, level: H264Level.Level3)));
        Assert.Null(providers.Settings[^1].Level);
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(TestData.Configuration(1280, 720, asymmetry: false)));
        Assert.Equal(H264Level.Level3_1, providers.Settings[^1].Level);
    }

    [Fact]
    public void Configure_RefusedByTheLibraryOrAChecks_KeepsTheOldEncoder()
    {
        OpenH264Encoder encoder = Configured();
        providers.Refuse = true;
        Assert.Equal(VideoCodecStatus.UnsupportedConfiguration, encoder.Configure(TestData.Configuration(320, 180)));
        Assert.False(providers.Encoders[0].Disposed);
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(Frame(), sink));
    }

    [Fact]
    public void ConfigureAgain_ReplacesTheNativeEncoder()
    {
        OpenH264Encoder encoder = Configured();
        Assert.Equal(VideoCodecStatus.Success, encoder.Configure(TestData.Configuration(320, 180)));
        Assert.True(providers.Encoders[0].Disposed);
        Assert.Equal(VideoCodecStatus.InvalidInput, encoder.Encode(Frame(), sink));
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(Frame(0, 320, 180), sink));
        Assert.Equal(320, sink.Frames[0].Frame.Width);
    }

    [Fact]
    public void Encode_DescribesTheAccessUnit()
    {
        OpenH264Encoder encoder = Configured();
        encoder.Encode(Frame(1), sink);
        encoder.Encode(Frame(2), sink);

        EncodedVideoFrame key = sink.Frames[0].Frame;
        Assert.True(key.IsKeyFrame);
        Assert.Equal(new H264Info { NalCount = 3, HasIdr = true, HasSps = true, HasPps = true }, key.CodecInfo.H264);
        Assert.Equal((uint)3000, key.RtpTimestamp);
        Assert.Equal(TestData.Configuration().Format, key.Format);
        Assert.False(sink.Frames[1].Frame.IsKeyFrame);
        Assert.Equal(1, sink.Frames[1].Frame.CodecInfo.H264!.Value.NalCount);
    }

    [Fact]
    public void Encode_RefusesOtherPixelFormatsAndShortPlanes()
    {
        OpenH264Encoder encoder = Configured();
        var nv12 = new VideoFrameFormat { PixelFormat = VideoPixelFormat.Nv12, Width = 640, Height = 360 };
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, encoder.Encode(VideoFrame.CreateContiguous(nv12, new byte[nv12.ByteLength]), sink));
        VideoFrame good = Frame();
        var bad = new VideoFrame { Format = good.Format, Y = good.Y, U = good.U };
        Assert.Equal(VideoCodecStatus.InvalidInput, encoder.Encode(bad, sink));
        Assert.Equal(0, providers.Encoders[0].Encodes);
    }

    [Fact]
    public void RequestKeyFrame_IsCoalescedAndHeldUntilAnIdrComesOut()
    {
        OpenH264Encoder encoder = Configured();
        encoder.Encode(Frame(), sink);
        FakeEncoderProvider native = providers.Encoders[0];
        encoder.RequestKeyFrame();
        encoder.RequestKeyFrame();
        native.Drop = true;
        encoder.Encode(Frame(1), sink);
        native.Drop = false;
        encoder.Encode(Frame(2), sink);
        encoder.Encode(Frame(3), sink);

        Assert.Equal(2, native.Forced); // Once for the dropped frame and once for the one that emitted it.
        Assert.Equal([true, true, false], sink.Frames.Select(f => f.Frame.IsKeyFrame));
    }

    [Fact]
    public void Drops_AreReportedAndSucceed()
    {
        OpenH264Encoder encoder = Configured();
        providers.Encoders[0].Drop = true;
        Assert.Equal(VideoCodecStatus.Success, encoder.Encode(Frame(4), sink));
        Assert.Empty(sink.Frames);
        Assert.Equal([12_000u], sink.Dropped);
    }

    [Fact]
    public void Backpressure_MakesTheNextFrameAKeyFrame()
    {
        OpenH264Encoder encoder = Configured();
        encoder.Encode(Frame(), sink);
        sink.Accept = false;
        Assert.Equal(VideoCodecStatus.SinkBackpressure, encoder.Encode(Frame(1), sink));
        sink.Accept = true;
        encoder.Encode(Frame(2), sink);
        Assert.True(sink.Frames[^1].Frame.IsKeyFrame);
    }

    [Fact]
    public void ProviderFailures_AreReturned()
    {
        OpenH264Encoder encoder = Configured();
        providers.Encoders[0].Status = VideoCodecStatus.InvalidInput;
        Assert.Equal(VideoCodecStatus.InvalidInput, encoder.Encode(Frame(), sink));
    }

    [Fact]
    public void Rates_AreAppliedBeforeTheNextEncodeAndClamped()
    {
        OpenH264Encoder encoder = Configured();
        FakeEncoderProvider native = providers.Encoders[0];
        encoder.SetRates(VideoEncoderRates.SingleLayer(500_000, 15));
        Assert.Null(native.Rates);
        encoder.Encode(Frame(), sink);
        Assert.Equal((500_000, 15.0), native.Rates);

        encoder.SetRates(VideoEncoderRates.SingleLayer(1, 1000));
        encoder.Encode(Frame(1), sink);
        Assert.Equal((30_000, 30.0), native.Rates);

        encoder.SetRates(VideoEncoderRates.SingleLayer(long.MaxValue, double.NaN));
        encoder.Encode(Frame(2), sink);
        Assert.Equal((240_000_000, 30.0), native.Rates);
    }

    [Fact]
    public void Rates_StayWithinTheNegotiatedLevelAndPeerBitrate()
    {
        OpenH264Encoder encoder = Configured(TestData.Configuration(1280, 720, asymmetry: false));
        encoder.SetRates(VideoEncoderRates.SingleLayer(100_000_000, 30));
        encoder.Encode(Frame(0, 1280, 720), sink);
        Assert.Equal(14_000_000, providers.Encoders[0].Rates!.Value.Bitrate);

        encoder.Configure(TestData.Configuration() with { PeerLimits = new VideoEncoderLimits { MaxBitrate = 200_000 } });
        Assert.Equal(200_000, providers.Settings[^1].Bitrate);
    }

    [Fact]
    public void Timestamps_DoNotGoBack()
    {
        OpenH264Encoder encoder = Configured();
        FakeEncoderProvider native = providers.Encoders[0];
        native.RecordTimes = true;
        encoder.Encode(Frame(3), sink);
        encoder.Encode(Frame(1), sink);
        VideoFrame late = Frame(1);
        encoder.Encode(new VideoFrame { Format = late.Format, Y = late.Y, U = late.U, V = late.V }, sink);
        Assert.Equal([100L, 101, 134], native.Times);
    }

    [Fact]
    public void Encode_DoesNotAllocate()
    {
        OpenH264Encoder encoder = Configured();
        var counting = new CountingSink();
        VideoFrame frame = Frame();
        var rates = VideoEncoderRates.SingleLayer(400_000, 30);
        for (int i = 0; i < 100; i++)
        {
            encoder.SetRates(rates);
            encoder.Encode(frame, counting);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            encoder.SetRates(rates);
            encoder.RequestKeyFrame();
            encoder.Encode(frame, counting);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1100, counting.Encoded);
    }
}
