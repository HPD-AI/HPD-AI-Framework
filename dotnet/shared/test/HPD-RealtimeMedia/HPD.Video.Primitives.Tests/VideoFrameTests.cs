#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Primitives.Tests;

public sealed class VideoFrameTests
{
    [Theory]
    [InlineData(VideoPixelFormat.I420, 640, 360, 320, 180, 320, 345_600)]
    [InlineData(VideoPixelFormat.Nv12, 640, 360, 320, 180, 640, 345_600)]
    [InlineData(VideoPixelFormat.I420, 641, 361, 321, 181, 321, 347_603)]
    [InlineData(VideoPixelFormat.Nv12, 641, 361, 321, 181, 642, 347_603)]
    [InlineData(VideoPixelFormat.I420, 1, 1, 1, 1, 1, 3)]
    [InlineData(VideoPixelFormat.Nv12, 1, 1, 1, 1, 2, 3)]
    public void Format_DescribesChromaAndLength(
        VideoPixelFormat pixelFormat, int width, int height, int chromaWidth, int chromaHeight, int chromaRow, int length)
    {
        var format = new VideoFrameFormat { PixelFormat = pixelFormat, Width = width, Height = height };

        Assert.Equal(chromaWidth, format.ChromaWidth);
        Assert.Equal(chromaHeight, format.ChromaHeight);
        Assert.Equal(chromaRow, format.ChromaRowLength);
        Assert.Equal(length, format.ByteLength);
    }

    [Theory]
    [InlineData(VideoPixelFormat.I420, 0, 2)]
    [InlineData(VideoPixelFormat.I420, 2, -1)]
    [InlineData(VideoPixelFormat.I420, 16385, 2)]
    [InlineData((VideoPixelFormat)0, 2, 2)]
    public void Format_RefusesAnInvalidLayout(VideoPixelFormat pixelFormat, int width, int height)
    {
        var format = new VideoFrameFormat { PixelFormat = pixelFormat, Width = width, Height = height };

        Assert.False(format.IsValid);
        Assert.Throws<InvalidOperationException>(() => format.ByteLength);
    }

    [Fact]
    public void CreateContiguous_LaysOutI420PlanesBackToBack()
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 5, Height = 3 };
        byte[] buffer = new byte[format.ByteLength + 7];

        VideoFrame frame = VideoFrame.CreateContiguous(format, buffer);

        // 15 luma bytes, then 3 x 2 of U and of V.
        Assert.Equal((0, 15, 5), Place(buffer, frame.Y));
        Assert.Equal((15, 6, 3), Place(buffer, frame.U));
        Assert.Equal((21, 6, 3), Place(buffer, frame.V));
        Assert.True(frame.TryValidate(out string? reason), reason);
    }

    [Fact]
    public void CreateContiguous_LaysOutNv12WithOneInterleavedChromaPlane()
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.Nv12, Width = 5, Height = 3 };
        byte[] buffer = new byte[format.ByteLength];

        VideoFrame frame = VideoFrame.CreateContiguous(format, buffer);

        Assert.Equal((0, 15, 5), Place(buffer, frame.Y));
        Assert.Equal((15, 12, 6), Place(buffer, frame.UV));
        Assert.True(frame.V.Data.IsEmpty);
        Assert.True(frame.TryValidate(out string? reason), reason);
    }

    [Fact]
    public void CreateContiguous_RefusesAShortBuffer()
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 };

        Assert.Throws<ArgumentException>(() => VideoFrame.CreateContiguous(format, new byte[23]));
    }

    [Theory]
    [InlineData(8, 28, true)] // padded luma rows, the last one unpadded
    [InlineData(8, 27, false)] // one byte short of the last row
    [InlineData(3, 100, false)] // stride shorter than a row
    public void Validate_HoldsPlanesToTheirStrideRules(int lumaStride, int lumaLength, bool valid)
    {
        var frame = new VideoFrame
        {
            Format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 },
            Y = new VideoPlane { Data = new byte[lumaLength], Stride = lumaStride },
            U = new VideoPlane { Data = new byte[4], Stride = 2 },
            V = new VideoPlane { Data = new byte[4], Stride = 2 },
        };

        // Three strides of 8 and a last row of 4 bytes are 28.
        Assert.Equal(valid, frame.TryValidate(out _));
    }

    [Fact]
    public void Validate_NamesAMissingOrExtraChromaPlane()
    {
        var i420 = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 };
        VideoFrame good = VideoFrame.CreateContiguous(i420, new byte[i420.ByteLength]);

        Assert.False((good with { V = default }).TryValidate(out string? missing));
        Assert.Contains("V plane", missing, StringComparison.Ordinal);

        var nv12 = new VideoFrameFormat { PixelFormat = VideoPixelFormat.Nv12, Width = 4, Height = 4 };
        VideoFrame frame = VideoFrame.CreateContiguous(nv12, new byte[nv12.ByteLength]);
        Assert.False((frame with { V = good.V }).TryValidate(out string? extra));
        Assert.Contains("NV12", extra, StringComparison.Ordinal);
    }

    [Fact]
    public void View_ReadsTheFramesPlanesAndMetadata()
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 2, Height = 2 };
        byte[] buffer = [1, 2, 3, 4, 5, 6];
        VideoFrame frame = VideoFrame.CreateContiguous(format, buffer) with
        {
            Rotation = VideoRotation.Clockwise90,
            RtpTimestamp = 90_000,
            CaptureTime = TimeSpan.FromSeconds(1),
            Flags = VideoFrameFlags.Discontinuity,
        };

        var view = new VideoFrameView(frame);

        Assert.Equal([1, 2, 3, 4], view.Y.ToArray());
        Assert.Equal([5], view.U.ToArray());
        Assert.Equal([6], view.V.ToArray());
        Assert.Equal((2, 1, 1), (view.StrideY, view.StrideU, view.StrideV));
        Assert.Equal(VideoRotation.Clockwise90, view.Rotation);
        Assert.Equal(90_000u, view.RtpTimestamp);
        Assert.Equal(TimeSpan.FromSeconds(1), view.CaptureTime);
        Assert.Equal(VideoFrameFlags.Discontinuity, view.Flags);
    }

    private static (int Offset, int Length, int Stride) Place(byte[] buffer, VideoPlane plane)
    {
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(plane.Data, out ArraySegment<byte> segment));
        Assert.Same(buffer, segment.Array);
        return (segment.Offset, segment.Count, plane.Stride);
    }
}
