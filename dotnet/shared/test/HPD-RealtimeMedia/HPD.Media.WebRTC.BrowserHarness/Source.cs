// The pictures of the video harness, 1280x720 unless --size says otherwise, each computable from the video it belongs to and its number, so that both ends
// compare what they decode with what was sent. video-source.js has the same generator; a change here is a change there.
//
// The top quarter is 20 large blocks, 4 bits saying which video and 16 the frame number. Below it: a background of 16x16 tiles
// that moves 3 pixels right-to-left and 1 up each frame, a 320x320 field of 8x8 blocks that are new in every frame (what costs
// an encoder real bits), and a square that is white in three frames of each thirty (the flash of the lip-sync measurement).

using HPD.Video.Primitives;

internal static class Source
{
    public const int PageCamera = 1;
    public const int PageScreen = 2;
    public const int ServerCamera = 3;
    public const int ServerScreen = 4;

    public static int Width { get; private set; } = 1280;
    public static int Height { get; private set; } = 720;

    private static int Top => Height / 4;

    // The noise field, at the left below the flash's top; it and the flash square take the same share of every size.
    private static int Field => Width / 4;
    private static int FieldTop => Height / 2;
    private static int FlashX => Width * 3 / 4;
    private static int FlashWidth => Width / 5;
    private static int FlashHeight => Height / 4;

    /// <summary>Sets the size of the pictures, before any is made: 16:9, the width a multiple of 640.</summary>
    public static void Resize(int width, int height)
    {
        if (width <= 0 || width % 640 != 0 || height * 16 != width * 9)
        {
            throw new ArgumentException($"The harness's pictures are 640x360 or a multiple of it, not {width}x{height}.");
        }

        (Width, Height) = (width, height);
    }
    private const byte Black = 16;
    private const byte White = 235;

    public static uint Hash(uint a, uint b, uint c, uint d)
    {
        unchecked
        {
            uint x = (a * 0x9E3779B1) ^ (b * 0x85EBCA77) ^ (c * 0xC2B2AE3D) ^ (d * 0x27D4EB2F);
            x ^= x >> 15;
            x *= 0x2C1B3C6D;
            x ^= x >> 12;
            x *= 0x297A2D39;
            x ^= x >> 15;
            return x;
        }
    }

    /// <summary>Writes the luma of picture <paramref name="number"/> of video <paramref name="source"/>.</summary>
    public static void Render(Span<byte> luma, int source, int number)
    {
        int bits = (source << 16) | (number & 0xFFFF);
        Span<byte> row = stackalloc byte[Width];
        for (int block = 0; block < 20; block++)
        {
            row.Slice(block * Width / 20, Width / 20).Fill((bits & (1 << (19 - block))) != 0 ? White : Black);
        }

        for (int y = 0; y < Top; y++)
        {
            row.CopyTo(luma.Slice(y * Width, Width));
        }

        int tileRow = -1;
        for (int y = Top; y < Height; y++)
        {
            int ty = ((y + number) >> 4) & 127;
            if (ty != tileRow)
            {
                tileRow = ty;
                for (int x = 0; x < Width;)
                {
                    int shifted = x + (3 * number);
                    int run = Math.Min(16 - (shifted & 15), Width - x);
                    row.Slice(x, run).Fill((byte)(70 + (Hash(7, (uint)source, (uint)((shifted >> 4) & 127), (uint)ty) % 111)));
                    x += run;
                }
            }

            row.CopyTo(luma.Slice(y * Width, Width));
        }

        for (int by = 0; by < Field / 8; by++)
        {
            for (int bx = 0; bx < Field / 8; bx++)
            {
                row.Slice(bx * 8, 8).Fill((byte)(60 + (Hash((uint)source, (uint)number, (uint)bx, (uint)by) % 137)));
            }

            for (int y = 0; y < 8; y++)
            {
                row[..Field].CopyTo(luma.Slice((FieldTop + (by * 8) + y) * Width, Field));
            }
        }

        byte flash = number % 30 < 3 ? White : Black;
        for (int y = FieldTop; y < FieldTop + FlashHeight; y++)
        {
            luma.Slice((y * Width) + FlashX, FlashWidth).Fill(flash);
        }
    }

    public static (int Source, int Number) Read(in VideoFrame frame)
    {
        ReadOnlySpan<byte> luma = frame.Y.Data.Span;
        int width = frame.Format.Width;
        int row = frame.Format.Height / 8 * frame.Y.Stride;
        int bits = 0;
        for (int block = 0; block < 20; block++)
        {
            bits = (bits << 1) | (luma[row + (((2 * block) + 1) * width / 40)] > 128 ? 1 : 0);
        }

        return (bits >> 16, bits & 0xFFFF);
    }

    /// <summary>Whether the flash square is lit.</summary>
    public static bool Flash(in VideoFrame frame) =>
        frame.Y.Data.Span[(frame.Format.Height * 5 / 8 * frame.Y.Stride) + (frame.Format.Width * 17 / 20)] > 128;

    /// <summary>
    /// The PSNR of the frame's luma against the picture it says it is, or null when it has another size. A sender's capture may
    /// map the levels (full or limited range): the black and white of the number blocks, as received, give that mapping.
    /// </summary>
    public static double? Psnr(in VideoFrame frame, byte[] expected)
    {
        if (frame.Format.Width != Width || frame.Format.Height != Height)
        {
            return null;
        }

        (int source, int number) = Read(frame);
        Render(expected, source, number);
        ReadOnlySpan<byte> luma = frame.Y.Data.Span;
        int stride = frame.Y.Stride;
        double black = 0, white = 0;
        int blacks = 0, whites = 0;
        for (int block = 0; block < 20; block++)
        {
            int x = ((2 * block) + 1) * Width / 40;
            double value = luma[(Top / 2 * stride) + x];
            if (expected[(Top / 2 * Width) + x] == White)
            {
                white += value;
                whites++;
            }
            else
            {
                black += value;
                blacks++;
            }
        }

        double low = blacks > 0 ? black / blacks : Black;
        double high = whites > 0 ? white / whites : White;
        Span<int> level = stackalloc int[256];
        for (int v = 0; v < 256; v++)
        {
            level[v] = (int)Math.Round(low + ((v - Black) * (high - low) / (White - Black)));
        }

        long sum = 0;
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> got = luma.Slice(y * stride, Width);
            ReadOnlySpan<byte> want = expected.AsSpan(y * Width, Width);
            for (int x = 0; x < Width; x++)
            {
                int difference = got[x] - level[want[x]];
                sum += difference * difference;
            }
        }

        double mse = sum / (double)(Width * Height);
        return mse <= 0 ? 99 : Math.Round(10 * Math.Log10(255.0 * 255.0 / mse), 2);
    }
}
