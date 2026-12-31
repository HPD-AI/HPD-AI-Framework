#nullable enable

using HPD.Buffers;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

/// <summary>
/// Makes the frame an encoder is given (design section 6.6): I420, which every encoder takes, scaled to the size asked for
/// and turned when the rotation is not sent. A source that already is that is passed on as it is. Its buffers are kept, so
/// steady state allocates nothing. Not safe for concurrent use.
/// </summary>
internal sealed class VideoFramePreparer(IByteBufferPool? buffers = null) : IDisposable
{
    private readonly RecyclingVideoFramePool pool = new(buffers, maxRetainedPerFormat: 2);
    private OwnedVideoFrame scaled;
    private OwnedVideoFrame turned;

    /// <summary>
    /// Makes <paramref name="source"/> I420 of <paramref name="size"/>, a size before rotation. The result is valid until the next call and
    /// while the source is; it is what a smaller size is scaled from, and what <see cref="Finish"/> takes.
    /// </summary>
    public VideoFrame Scale(in VideoFrame source, VideoSize size)
    {
        // An odd side loses its last column or row.
        var view = new VideoFrameView(source);
        VideoFrameFormat given = source.Format;
        var even = given with { Width = given.Width & ~1, Height = given.Height & ~1 };
        if (given.PixelFormat == VideoPixelFormat.I420 && even.Width == size.Width && even.Height == size.Height)
        {
            return new VideoFrame
            {
                Format = even,
                Y = source.Y,
                U = source.U,
                V = source.V,
            };
        }

        var cropped = new VideoFrameView(even, view.Y, view.StrideY, view.U, view.StrideU, view.V, view.StrideV);
        VideoFrame frame = Rent(ref scaled, size.Width, size.Height);
        VideoFrameTransform.Scale(cropped, frame);
        return frame;
    }

    /// <summary>Turns a frame of <see cref="Scale"/> by <paramref name="rotation"/> and stamps it: what the encoder is given.</summary>
    public VideoFrame Finish(in VideoFrame picture, VideoRotation rotation, uint rtpTimestamp, TimeSpan? captureTime)
    {
        VideoFrame frame = picture;
        if (rotation != VideoRotation.None)
        {
            bool quarter = rotation is VideoRotation.Clockwise90 or VideoRotation.Clockwise270;
            int width = picture.Format.Width;
            int height = picture.Format.Height;
            VideoFrame destination = Rent(ref turned, quarter ? height : width, quarter ? width : height);
            VideoFrameTransform.Rotate(new VideoFrameView(frame), rotation, destination);
            frame = destination;
        }

        return new VideoFrame
        {
            Format = frame.Format,
            Y = frame.Y,
            U = frame.U,
            V = frame.V,
            RtpTimestamp = rtpTimestamp,
            CaptureTime = captureTime,
        };
    }

    public void Dispose()
    {
        scaled.Lease?.Dispose();
        turned.Lease?.Dispose();
        scaled = default;
        turned = default;
        pool.Dispose();
    }

    private VideoFrame Rent(ref OwnedVideoFrame held, int width, int height)
    {
        if (held.Lease is null || held.Frame.Format.Width != width || held.Frame.Format.Height != height)
        {
            held.Lease?.Dispose();
            held = pool.Rent(new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height });
        }

        return held.Frame;
    }
}
