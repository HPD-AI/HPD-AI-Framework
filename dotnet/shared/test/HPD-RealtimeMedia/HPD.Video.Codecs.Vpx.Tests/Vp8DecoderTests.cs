#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Codecs.Vpx.Tests;

public sealed class Vp8DecoderTests
{
    private static readonly byte[] Key = KeyFrame(5, 5);
    private static readonly byte[] Delta = [0x11, 0, 0];

    private readonly FakeProviders providers = new();

    [Fact]
    public void DeltaBeforeAKeyFrame_NeedsOne_WithoutReachingTheProvider()
    {
        Vp8Decoder decoder = Create();
        var sink = new BorrowingSink();

        // The frame tag decides, not the flag.
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded(Delta, isKeyFrame: true), sink));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded([], isKeyFrame: true), sink));
        Assert.Equal(0, providers.Decoder.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailure_IsStickyUntilAKeyFrameDecodes(bool emptyFrame)
    {
        Vp8Decoder decoder = Create();
        var sink = new BorrowingSink();
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Key), sink));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Delta), sink));

        providers.Decoder.Status = VideoCodecStatus.NeedsKeyFrame;
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded(emptyFrame ? [] : Delta), sink));
        providers.Decoder.Status = VideoCodecStatus.Success;
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded(Delta), sink));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded(Delta), sink));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Key), sink));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Delta), sink));
    }

    [Fact]
    public void Sinks_GetTheCopiedPicture_WithItsTimes()
    {
        Vp8Decoder decoder = Create();
        var borrowing = new BorrowingSink();
        using var owned = new OwnedSink();

        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Key), borrowing));
        Assert.Equal((5, 5, (byte)77, 9000u), (borrowing.Format.Width, borrowing.Format.Height, borrowing.FirstLuma, borrowing.RtpTimestamp!.Value));

        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Delta), owned));
        Assert.Equal(77, owned.Last.Y.Data.Span[0]);
        Assert.Equal(TimeSpan.FromSeconds(1), owned.Last.CaptureTime);
        Assert.True(owned.Last.TryValidate(out _));
    }

    [Fact]
    public void RefusingSinks_AreBackpressure_AndTheFrameReturnsToThePool()
    {
        var pool = new RecyclingVideoFramePool(maxRetainedPerFormat: 1);
        Vp8Decoder decoder = Create(new VpxCodecOptions { FramePool = pool });
        var borrowing = new BorrowingSink { Refuse = true };
        using var owned = new OwnedSink { Refuse = true };

        Assert.Equal(VideoCodecStatus.SinkBackpressure, decoder.Decode(Encoded(Key), borrowing));
        Assert.Equal(VideoCodecStatus.SinkBackpressure, decoder.Decode(Encoded(Delta), owned));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Delta), new BorrowingSink()));
    }

    [Fact]
    public async Task HiddenFrames_WrongFormats_AndDisposal()
    {
        Vp8Decoder decoder = Create();
        var sink = new BorrowingSink();
        providers.Decoder.Hidden = true;
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Key), sink));
        Assert.Equal(0, sink.Count);

        var h264 = new EncodedVideoFrame
        {
            Format = new EncodedVideoFormat { Encoding = VideoEncoding.H264 },
            Data = Key,
            IsKeyFrame = true,
            Width = 0,
            Height = 0,
        };
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, decoder.Decode(h264, sink));

        await decoder.DisposeAsync();
        await decoder.DisposeAsync();
        Assert.True(providers.Decoder.Disposed);
        Assert.Equal(VideoCodecStatus.Disposed, decoder.Decode(Encoded(Key), sink));
    }

    [Fact]
    public void SteadyState_AllocatesNothingPerFrame()
    {
        Vp8Decoder decoder = Create();
        var borrowing = new BorrowingSink();
        using var owned = new OwnedSink();
        EncodedVideoFrame key = Encoded(Key);
        EncodedVideoFrame delta = Encoded(Delta);
        // Past the tiered-compilation call threshold (30), then a pause so the background tier-1 compile and its
        // call-counting stubs settle before the measured window.
        for (int i = 0; i < 100; i++)
        {
            decoder.Decode(key, borrowing);
            decoder.Decode(delta, owned);
        }

        Thread.Sleep(200);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            decoder.Decode(delta, borrowing);
            decoder.Decode(delta, owned);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // Both sides, the width alone and the height alone. The area alone is in the next test.
    [Theory]
    [InlineData(16383, 16383)]
    [InlineData(3841, 16)]
    [InlineData(16, 3841)]
    [InlineData(2160, 3841)]
    [InlineData(3000, 3000)] // within each side, beyond MaxDecodePixels
    public void AKeyFrameBeyondTheLimits_IsUnsupported_AndNeverReachesTheProvider(int width, int height)
    {
        Vp8Decoder decoder = Create();
        var sink = new BorrowingSink();
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Key), sink));

        Assert.Equal(VideoCodecStatus.UnsupportedFormat, decoder.Decode(Encoded(KeyFrame(width, height)), sink));
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, decoder.Decode(Encoded(KeyFrame(width, height)), sink));
        Assert.Equal(1, providers.Decoder.Calls);
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded(Delta), sink));
        Assert.Equal(1, providers.Decoder.Calls);

        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(Key), sink));
        Assert.Equal(2, providers.Decoder.Calls);
    }

    [Fact]
    public void TheLimits_AreInclusive_AndTheUpscalingBitsAreNotSize()
    {
        Vp8Decoder decoder = Create(new VpxCodecOptions { MaxDecodeWidth = 100, MaxDecodeHeight = 100, MaxDecodePixels = 5_000 });
        var sink = new BorrowingSink();
        byte[] scaled = KeyFrame(100, 50);
        scaled[7] |= 0xc0;
        scaled[9] |= 0xc0;

        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(Encoded(scaled), sink));
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, decoder.Decode(Encoded(KeyFrame(100, 51)), sink));
        Assert.Equal(1, providers.Decoder.Calls);
    }

    [Fact]
    public void AKeyFrameWithoutAReadableHeader_NeverReachesTheProvider()
    {
        Vp8Decoder decoder = Create();
        var sink = new BorrowingSink();
        byte[] wrongStartCode = KeyFrame(5, 5);
        wrongStartCode[3] = 0;

        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded(Key[..9]), sink));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(Encoded(wrongStartCode), sink));
        Assert.Equal(0, providers.Decoder.Calls);
    }

    [Fact]
    public void DecodeLimits_DefaultToUltraHd_AndMustBePositive()
    {
        var options = new VpxCodecOptions();
        Assert.Equal((3840, 3840, 8_294_400L), (options.MaxDecodeWidth, options.MaxDecodeHeight, options.MaxDecodePixels));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VpxCodecOptions { MaxDecodeWidth = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new VpxCodecOptions { MaxDecodeHeight = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new VpxCodecOptions { MaxDecodePixels = 0 });
    }

    private static byte[] KeyFrame(int width, int height) =>
        [0x10, 0, 0, 0x9d, 0x01, 0x2a, (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8)];

    private Vp8Decoder Create(VpxCodecOptions? options = null) => new(providers.Decoder, providers.Implementation, options);

    private static EncodedVideoFrame Encoded(byte[] data, bool? isKeyFrame = null) => new()
    {
        Format = Video.Vp8,
        Data = data,
        IsKeyFrame = isKeyFrame ?? (data.Length > 0 && (data[0] & 1) == 0),
        Width = 0,
        Height = 0,
        RtpTimestamp = 9000,
        CaptureTime = TimeSpan.FromSeconds(1),
    };
}
