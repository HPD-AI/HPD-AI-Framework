#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

/// <summary>
/// Makes the frame the encoder is given (design section 6.6): I420, which every encoder takes, scaled to the size asked for
/// and turned when the rotation is not sent. A source that already is that is passed on as it is. Its buffers are kept, so
/// steady state allocates nothing. Not safe for concurrent use.
/// </summary>
internal sealed class VideoFramePreparer : IDisposable
{
    private readonly RecyclingVideoFramePool pool = new(maxRetainedPerFormat: 2);
    private OwnedVideoFrame scaled;
    private OwnedVideoFrame turned;

    /// <summary>
    /// Prepares <paramref name="source"/> at <paramref name="size"/>, a size before rotation, turned by
    /// <paramref name="rotation"/>. The result is valid until the next call and while the source is.
    /// </summary>
    public VideoFrame Prepare(in VideoFrame source, VideoSize size, VideoRotation rotation, uint rtpTimestamp)
    {
        // An odd side loses its last column or row.
        var view = new VideoFrameView(source);
        VideoFrameFormat given = source.Format;
        var even = given with { Width = given.Width & ~1, Height = given.Height & ~1 };
        VideoFrame frame;
        if (given.PixelFormat == VideoPixelFormat.I420 && even.Width == size.Width && even.Height == size.Height)
        {
            frame = new VideoFrame
            {
                Format = even,
                Y = source.Y,
                U = source.U,
                V = source.V,
            };
        }
        else
        {
            var cropped = new VideoFrameView(even, view.Y, view.StrideY, view.U, view.StrideU, view.V, view.StrideV);
            frame = Rent(ref scaled, size.Width, size.Height);
            VideoFrameTransform.Scale(cropped, frame);
        }

        if (rotation != VideoRotation.None)
        {
            bool quarter = rotation is VideoRotation.Clockwise90 or VideoRotation.Clockwise270;
            VideoFrame destination = Rent(ref turned, quarter ? size.Height : size.Width, quarter ? size.Width : size.Height);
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
            CaptureTime = source.CaptureTime,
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
