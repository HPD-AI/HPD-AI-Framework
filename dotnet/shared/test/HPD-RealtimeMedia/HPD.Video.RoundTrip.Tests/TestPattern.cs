#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>
/// The synthetic source: a scrolling gradient with two moving boxes and a little noise, which gives a rate controller something
/// to spend 500 kbit/s on. It depends only on the frame index, and drawing allocates nothing.
/// </summary>
internal static class TestPattern
{
    private const int Noise = 5;

    public static VideoFrame Create(int width, int height)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height };
        return VideoFrame.CreateContiguous(format, new byte[format.ByteLength]);
    }

    /// <summary>Draws frame <paramref name="index"/> at 30 frames per second into a frame and stamps its times.</summary>
    public static VideoFrame Draw(in VideoFrame frame, int index)
    {
        int width = frame.Format.Width;
        int height = frame.Format.Height;
        uint random = 0x9E3779B9u + (uint)index;
        Span<byte> y = frame.Y.Data.Span;
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                random ^= random << 13;
                random ^= random >> 17;
                random ^= random << 5;
                int value = 40 + ((column + row + (index * 2)) / 4 % 160);
                if (Inside(column, row, (index * 4) % width, height / 4, 64))
                {
                    value = 225;
                }
                else if (Inside(column, row, width - 80 - ((index * 3) % (width - 80)), height / 2, 80))
                {
                    value = 30 + ((column / 8 + row / 8) % 2 * 90);
                }

                value += (int)(random % ((2 * Noise) + 1)) - Noise;
                y[(row * frame.Y.Stride) + column] = (byte)Math.Clamp(value, 0, 255);
            }
        }

        for (int row = 0; row < frame.Format.ChromaHeight; row++)
        {
            for (int column = 0; column < frame.Format.ChromaWidth; column++)
            {
                frame.U.Data.Span[(row * frame.U.Stride) + column] = (byte)(96 + (column / 8 % 64));
                frame.V.Data.Span[(row * frame.V.Stride) + column] = (byte)(160 - (row / 8 % 64));
            }
        }

        return new VideoFrame
        {
            Format = frame.Format,
            Y = frame.Y,
            U = frame.U,
            V = frame.V,
            RtpTimestamp = (uint)(index * 3000),
            CaptureTime = TimeSpan.FromTicks(index * TimeSpan.TicksPerSecond / 30),
        };
    }

    public static double LumaPsnr(in VideoFrame expected, in VideoFrame actual)
    {
        // Not Assert.Equal, which allocates and would be counted by the allocation gate.
        if (expected.Format.Width != actual.Format.Width || expected.Format.Height != actual.Format.Height)
        {
            throw new InvalidOperationException($"A {actual.Format.Width}x{actual.Format.Height} frame for a source of another size.");
        }

        int width = expected.Format.Width;
        long sum = 0;
        for (int row = 0; row < expected.Format.Height; row++)
        {
            ReadOnlySpan<byte> first = expected.Y.Data.Span.Slice(row * expected.Y.Stride, width);
            ReadOnlySpan<byte> second = actual.Y.Data.Span.Slice(row * actual.Y.Stride, width);
            for (int column = 0; column < width; column++)
            {
                int difference = first[column] - second[column];
                sum += difference * difference;
            }
        }

        double mse = (double)sum / (width * expected.Format.Height);
        return mse == 0 ? 100 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    private static bool Inside(int column, int row, int left, int top, int size) =>
        (uint)(column - left) < (uint)size && (uint)(row - top) < (uint)size;
}
