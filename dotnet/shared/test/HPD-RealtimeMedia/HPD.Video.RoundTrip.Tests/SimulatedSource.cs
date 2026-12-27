#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>
/// The 1280x720 source of the simulator scenarios: a moving gradient with fresh noise in every frame, which an encoder can spend 2.5 Mbit/s on, two
/// moving boxes, and the frame's index in sixteen black or white blocks, so that a delivered frame says which source frame it shows. A frame depends
/// only on its index. Drawing copies rows of a prepared field, so it costs little.
/// </summary>
internal sealed class SimulatedSource
{
    public const int Width = 1280;
    public const int Height = 720;

    private const int GradientPeriod = 640;
    private const int FieldRows = 509;
    private const int FieldWidth = Width + GradientPeriod;
    private const int Block = 64;
    private const int IndexBits = 16;

    private readonly byte[] field = new byte[FieldRows * FieldWidth];
    private readonly VideoFrame frame;

    public SimulatedSource(int noise = 6)
    {
        var random = new Random(1);
        for (int row = 0; row < FieldRows; row++)
        {
            for (int column = 0; column < FieldWidth; column++)
            {
                field[(row * FieldWidth) + column] = (byte)(48 + (column % GradientPeriod / 4) + random.Next(-noise, noise + 1));
            }
        }

        frame = TestPattern.Create(Width, Height);
        for (int row = 0; row < frame.Format.ChromaHeight; row++)
        {
            for (int column = 0; column < frame.Format.ChromaWidth; column++)
            {
                frame.U.Data.Span[(row * frame.U.Stride) + column] = (byte)(96 + (column / 8 % 64));
                frame.V.Data.Span[(row * frame.V.Stride) + column] = (byte)(160 - (row / 8 % 64));
            }
        }
    }

    public static TimeSpan CaptureTime(int index) => TimeSpan.FromTicks(index * TimeSpan.TicksPerSecond / 30);

    /// <summary>Draws the frame of <paramref name="index"/> into the source's one buffer.</summary>
    public VideoFrame Draw(int index)
    {
        Span<byte> y = frame.Y.Data.Span;
        for (int row = 0; row < Height; row++)
        {
            int chosen = (int)((uint)((index * 7919) + (row * 104729) + (index * row)) % FieldRows);
            int shift = (row + (index * 8)) % GradientPeriod;
            field.AsSpan((chosen * FieldWidth) + shift, Width).CopyTo(y[(row * frame.Y.Stride)..]);
        }

        Box(y, index * 8 % (Width - 128), Height / 4, 128, 225);
        Box(y, Width - 160 - (index * 6 % (Width - 160)), Height / 2, 160, 30);
        for (int bit = 0; bit < IndexBits; bit++)
        {
            Box(y, bit * Block, 0, Block, (byte)((index >> bit & 1) != 0 ? 235 : 16));
        }

        return frame with { CaptureTime = CaptureTime(index), RtpTimestamp = (uint)(index * 3000) };
    }

    /// <summary>Reads the index from the luma of a picture of the source's size.</summary>
    public static int ReadIndex(in VideoFrame picture)
    {
        int index = 0;
        ReadOnlySpan<byte> y = picture.Y.Data.Span;
        for (int bit = 0; bit < IndexBits; bit++)
        {
            int sum = 0;
            for (int row = 16; row < 48; row++)
            {
                for (int column = 16; column < 48; column++)
                {
                    sum += y[(row * picture.Y.Stride) + (bit * Block) + column];
                }
            }

            index |= sum > 128 * 32 * 32 ? 1 << bit : 0;
        }

        return index;
    }

    private void Box(Span<byte> y, int left, int top, int size, byte value)
    {
        for (int row = top; row < top + size; row++)
        {
            y.Slice((row * frame.Y.Stride) + left, size).Fill(value);
        }
    }
}
