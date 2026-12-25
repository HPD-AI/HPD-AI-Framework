namespace HPD.ML.NeuralNetworks;

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

/// <summary>Rows that become columns.</summary>
internal static class Turning
{
    /// <summary>How many rows and columns go together.</summary>
    public const int Block = 8;

    /// <summary>Number c of row r goes to number r of row c.</summary>
    /// <param name="stride">How far apart the rows are that it reads.</param>
    /// <param name="toStride">And those that it writes.</param>
    public static void Turn(ReadOnlySpan<float> from, int stride, int rows, int columns, Span<float> to, int toStride)
    {
        if (rows == 0 || columns == 0)
            return;
        // The fast loop does not check anything, so this does.
        from = from[..((rows - 1) * stride + columns)];
        to = to[..((columns - 1) * toStride + rows)];

        int whole = Avx.IsSupported ? rows / Block * Block : 0, wide = Avx.IsSupported ? columns / Block * Block : 0;
        for (int c = 0; c < wide; c += Block)
        for (int r = 0; r < whole; r += Block)
            TurnBlock(ref MemoryMarshal.GetReference(from[(r * stride + c)..]), stride, ref MemoryMarshal.GetReference(to[(c * toStride + r)..]), toStride);
        // What is left at the bottom and at the right.
        for (int c = 0; c < columns; c++)
        for (int r = c < wide ? whole : 0; r < rows; r++)
            to[c * toStride + r] = from[r * stride + c];
    }

    private static void TurnBlock(ref float from, nint stride, ref float to, nint toStride)
    {
        Vector256<float> r0 = Load(ref from, 0), r1 = Load(ref from, stride), r2 = Load(ref from, 2 * stride), r3 = Load(ref from, 3 * stride);
        Vector256<float> r4 = Load(ref from, 4 * stride), r5 = Load(ref from, 5 * stride), r6 = Load(ref from, 6 * stride), r7 = Load(ref from, 7 * stride);
        // Pairs, then fours, then eights.
        Vector256<float> a0 = Avx.UnpackLow(r0, r1), a1 = Avx.UnpackHigh(r0, r1), a2 = Avx.UnpackLow(r2, r3), a3 = Avx.UnpackHigh(r2, r3);
        Vector256<float> a4 = Avx.UnpackLow(r4, r5), a5 = Avx.UnpackHigh(r4, r5), a6 = Avx.UnpackLow(r6, r7), a7 = Avx.UnpackHigh(r6, r7);
        Vector256<float> b0 = Avx.Shuffle(a0, a2, 0x44), b1 = Avx.Shuffle(a0, a2, 0xEE), b2 = Avx.Shuffle(a1, a3, 0x44), b3 = Avx.Shuffle(a1, a3, 0xEE);
        Vector256<float> b4 = Avx.Shuffle(a4, a6, 0x44), b5 = Avx.Shuffle(a4, a6, 0xEE), b6 = Avx.Shuffle(a5, a7, 0x44), b7 = Avx.Shuffle(a5, a7, 0xEE);
        Store(Avx.Permute2x128(b0, b4, 0x20), ref to, 0);
        Store(Avx.Permute2x128(b1, b5, 0x20), ref to, toStride);
        Store(Avx.Permute2x128(b2, b6, 0x20), ref to, 2 * toStride);
        Store(Avx.Permute2x128(b3, b7, 0x20), ref to, 3 * toStride);
        Store(Avx.Permute2x128(b0, b4, 0x31), ref to, 4 * toStride);
        Store(Avx.Permute2x128(b1, b5, 0x31), ref to, 5 * toStride);
        Store(Avx.Permute2x128(b2, b6, 0x31), ref to, 6 * toStride);
        Store(Avx.Permute2x128(b3, b7, 0x31), ref to, 7 * toStride);

        static Vector256<float> Load(ref float start, nint at) => Vector256.LoadUnsafe(ref start, (nuint)at);
        static void Store(Vector256<float> x, ref float start, nint at) => x.StoreUnsafe(ref start, (nuint)at);
    }
}
