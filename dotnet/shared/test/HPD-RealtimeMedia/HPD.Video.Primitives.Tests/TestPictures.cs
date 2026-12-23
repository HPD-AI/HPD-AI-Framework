#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Primitives.Tests;

/// <summary>Frames with a buffer per plane and padded strides, and their samples read back as three tight planes.</summary>
internal static class TestPictures
{
    public const byte Sentinel = 0xA5;

    public static VideoFrameFormat Format(VideoPixelFormat pixelFormat, int width, int height) =>
        new() { PixelFormat = pixelFormat, Width = width, Height = height };

    /// <summary>A frame whose padding holds <see cref="Sentinel"/> and whose samples are random, or a constant.</summary>
    public static VideoFrame Create(VideoFrameFormat format, Random random, int maxPadding = 0, byte? fill = null)
    {
        VideoPlane Plane(int rowLength, int rows)
        {
            int stride = rowLength + random.Next(maxPadding + 1);
            var data = new byte[(stride * (rows - 1)) + rowLength]; // The last row is not padded.
            Array.Fill(data, Sentinel);
            for (int row = 0; row < rows; row++)
            {
                Span<byte> samples = data.AsSpan(row * stride, rowLength);
                if (fill is { } value)
                {
                    samples.Fill(value);
                }
                else
                {
                    random.NextBytes(samples);
                }
            }

            return new VideoPlane { Data = data, Stride = stride };
        }

        VideoPlane y = Plane(format.Width, format.Height);
        VideoPlane u = Plane(format.ChromaRowLength, format.ChromaHeight);
        VideoPlane v = format.PixelFormat == VideoPixelFormat.I420 ? Plane(format.ChromaRowLength, format.ChromaHeight) : default;
        return new VideoFrame { Format = format, Y = y, U = u, V = v };
    }

    /// <summary>The samples of one of Y (0), U (1) and V (2), row by row.</summary>
    public static byte[] Samples(in VideoFrame frame, int component)
    {
        VideoFrameFormat format = frame.Format;
        bool nv12 = format.PixelFormat == VideoPixelFormat.Nv12;
        int width = component == 0 ? format.Width : format.ChromaWidth;
        int height = component == 0 ? format.Height : format.ChromaHeight;
        VideoPlane plane = component == 0 ? frame.Y : component == 1 || nv12 ? frame.U : frame.V;
        int step = component > 0 && nv12 ? 2 : 1;
        int offset = step == 2 ? component - 1 : 0;
        var samples = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                samples[(y * width) + x] = plane.Data.Span[(y * plane.Stride) + (x * step) + offset];
            }
        }

        return samples;
    }

    public static void AssertPaddingUntouched(in VideoFrame frame)
    {
        VideoFrameFormat format = frame.Format;
        Check(frame.Y, format.Width, format.Height);
        Check(frame.U, format.ChromaRowLength, format.ChromaHeight);
        if (format.PixelFormat == VideoPixelFormat.I420)
        {
            Check(frame.V, format.ChromaRowLength, format.ChromaHeight);
        }

        static void Check(VideoPlane plane, int rowLength, int rows)
        {
            for (int row = 0; row < rows - 1; row++)
            {
                Assert.Equal(-1, plane.Data.Span[((row * plane.Stride) + rowLength)..((row + 1) * plane.Stride)].IndexOfAnyExcept(Sentinel));
            }
        }
    }
}
