#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Codecs.OpenH264.Tests;

public sealed class DecoderAdapterTests
{
    private static readonly byte[] Bytes = [0, 0, 0, 1, 0x65];
    private readonly FakeDecoderProvider native = new();

    private OpenH264Decoder Decoder() => new(native, "Fake");

    [Fact]
    public void Decode_CopiesThePictureIntoAPooledFrame()
    {
        using var kept = new KeepingFrameSink();
        Assert.Equal(VideoCodecStatus.Success, Decoder().Decode(TestData.Encoded(Bytes, key: true), kept));

        VideoFrame frame = Assert.Single(kept.Frames).Frame;
        Assert.Equal((VideoPixelFormat.I420, 16, 16), (frame.Format.PixelFormat, frame.Format.Width, frame.Format.Height));
        Assert.Equal((uint)90, frame.RtpTimestamp);
        Assert.Equal(16, frame.Y.Stride);
        Assert.All(frame.Y.Data.ToArray(), value => Assert.Equal(7, value));
        Assert.All(frame.V.Data.ToArray(), value => Assert.Equal(9, value));
    }

    [Fact]
    public void ADecoderNeedsAKeyFrameFirst()
    {
        var sink = new CountingSink();
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, Decoder().Decode(TestData.Encoded(Bytes, key: false), (IVideoFrameSink)sink));
        Assert.Equal(0, native.Decodes);
    }

    [Theory]
    [InlineData(OpenH264DecodingState.NoParamSets, VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(OpenH264DecodingState.RefLost, VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(OpenH264DecodingState.DepLayerLost, VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(OpenH264DecodingState.RefListNullPtrs, VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(OpenH264DecodingState.BitstreamError, VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(OpenH264DecodingState.DataErrorConcealed, VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(OpenH264DecodingState.RefLost | OpenH264DecodingState.FramePending, VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(OpenH264DecodingState.InvalidArgument, VideoCodecStatus.InvalidInput)]
    [InlineData(OpenH264DecodingState.InitialOptExpected, VideoCodecStatus.InvalidInput)]
    [InlineData(OpenH264DecodingState.OutOfMemory, VideoCodecStatus.InvalidInput)]
    [InlineData(OpenH264DecodingState.DstBufNeedExpan, VideoCodecStatus.InvalidInput)]
    [InlineData(OpenH264DecodingState.OutOfMemory | OpenH264DecodingState.BitstreamError, VideoCodecStatus.InvalidInput)]
    public void FailuresDeliverNothingAndHoldDeltasUntilAKeyFrameDecodes(OpenH264DecodingState state, VideoCodecStatus expected)
    {
        OpenH264Decoder decoder = Decoder();
        var sink = new CountingSink();
        IVideoFrameSink frames = sink;
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(TestData.Encoded(Bytes, key: true), frames));

        native.State = state;
        Assert.Equal(expected, decoder.Decode(TestData.Encoded(Bytes, key: false), frames));
        native.State = OpenH264DecodingState.ErrorFree;
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(TestData.Encoded(Bytes, key: false), frames));
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(TestData.Encoded(Bytes, key: false), frames));
        Assert.Equal(2, native.Decodes);
        Assert.Equal(1, sink.Decoded);

        native.State = state;
        Assert.Equal(expected, decoder.Decode(TestData.Encoded(Bytes, key: true), frames));
        native.State = OpenH264DecodingState.ErrorFree;
        Assert.Equal(VideoCodecStatus.NeedsKeyFrame, decoder.Decode(TestData.Encoded(Bytes, key: false), frames));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(TestData.Encoded(Bytes, key: true), frames));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(TestData.Encoded(Bytes, key: false), frames));
        Assert.Equal(3, sink.Decoded);
    }

    [Theory]
    [InlineData(OpenH264DecodingState.ErrorFree)]
    [InlineData(OpenH264DecodingState.FramePending)]
    public void NoPictureYetIsSuccess(OpenH264DecodingState state)
    {
        native.State = state;
        native.Picture = false;
        var sink = new CountingSink();
        Assert.Equal(VideoCodecStatus.Success, Decoder().Decode(TestData.Encoded(Bytes, key: true), (IVideoFrameSink)sink));
        Assert.Equal(0, sink.Decoded);
    }

    [Fact]
    public void Decode_RefusesBadInputAndBackpressure()
    {
        OpenH264Decoder decoder = Decoder();
        using var sink = new KeepingFrameSink { Accept = false };
        Assert.Equal(VideoCodecStatus.InvalidInput, decoder.Decode(TestData.Encoded(default, key: true), sink));
        var vp8 = new EncodedVideoFormat { Encoding = VideoEncoding.Vp8 };
        Assert.Equal(VideoCodecStatus.UnsupportedFormat, decoder.Decode(TestData.Encoded(Bytes, key: true, vp8), sink));
        Assert.Equal(VideoCodecStatus.SinkBackpressure, decoder.Decode(TestData.Encoded(Bytes, key: true), sink));
        Assert.Equal(VideoCodecStatus.Success, decoder.Decode(TestData.Encoded(Bytes, key: false), new CountingSink() as IVideoFrameSink));
    }

    [Fact]
    public async Task Disposal_ReleasesTheNativeDecoder()
    {
        OpenH264Decoder decoder = Decoder();
        await decoder.DisposeAsync();
        Assert.True(native.Disposed);
        Assert.Equal(VideoCodecStatus.Disposed, decoder.Decode(TestData.Encoded(Bytes, key: true), new CountingSink() as IVideoFrameSink));
    }

    [Fact]
    public void Decode_DoesNotAllocate()
    {
        OpenH264Decoder decoder = Decoder();
        var sink = new CountingSink();
        EncodedVideoFrame frame = TestData.Encoded(Bytes, key: true);
        for (int i = 0; i < 100; i++)
        {
            decoder.Decode(frame, (IOwnedVideoFrameSink)sink);
            decoder.Decode(frame, (IVideoFrameSink)sink);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            decoder.Decode(frame, (IOwnedVideoFrameSink)sink);
            decoder.Decode(frame, (IVideoFrameSink)sink);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(2200, sink.Decoded);
    }
}
