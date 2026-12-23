namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>
/// The one fast loop, for matrix products and everything that can be written as one. The right matrix comes in
/// panels: some of its columns, stored line after line, so that the loop reads memory in order.
/// </summary>
/// <remarks>
/// It adds the products of every number in order, with a rounding after each multiplication and each addition. So the
/// bits do not depend on the processor, on the panel a column is in, or on the rows next to it.
/// </remarks>
internal static class Panels
{
    /// <summary>How many columns a panel has.</summary>
    public static int Width { get; } = 2 * (Vector512.IsHardwareAccelerated ? Vector512<float>.Count : Vector<float>.Count);

    /// <summary>How many rows of the result go together.</summary>
    public const int Rows = 4;

    /// <summary>How many panels hold this many columns.</summary>
    public static int CountFor(int columns) => (columns + Width - 1) / Width;

    /// <summary>
    /// Adds left x panel to some columns of the result.
    /// </summary>
    /// <param name="left">Starts at the first of the rows.</param>
    /// <param name="leftStride">How far apart its rows are.</param>
    /// <param name="panel">Lines of Width numbers, 'inner' of them.</param>
    /// <param name="inner">How many products go into each number.</param>
    /// <param name="rows">How many rows to do.</param>
    /// <param name="result">Starts at the first of the columns.</param>
    /// <param name="stride">How far apart the rows of the result are.</param>
    /// <param name="columns">How many columns of the panel count.</param>
    public static void AddProduct(
        ReadOnlySpan<float> left, int leftStride, ReadOnlySpan<float> panel, int inner, int rows,
        Span<float> result, int stride, int columns)
    {
        // The loop below does not check anything, so this does.
        left = left[..((rows - 1) * leftStride + inner)];
        panel = panel[..(inner * Width)];
        result = result[..((rows - 1) * stride + columns)];

        Span<float> aside = stackalloc float[Rows * Width];
        for (int row = 0; row < rows; row += Rows)
        {
            int last = Math.Min(Rows, rows - row) - 1;
            ref float a = ref MemoryMarshal.GetReference(left[(row * leftStride)..]);
            int a1 = Math.Min(1, last) * leftStride, a2 = Math.Min(2, last) * leftStride, a3 = Math.Min(3, last) * leftStride;
            if (last == Rows - 1 && columns == Width)
            {
                Loop(ref a, a1, a2, a3, ref MemoryMarshal.GetReference(panel), inner, ref result[row * stride], stride);
                continue;
            }

            // The loop always does whole rows of a panel, so what does not count goes somewhere else.
            aside.Clear();
            for (int r = 0; r <= last; r++)
                result.Slice((row + r) * stride, columns).CopyTo(aside[(r * Width)..]);
            Loop(ref a, a1, a2, a3, ref MemoryMarshal.GetReference(panel), inner, ref aside[0], Width);
            for (int r = 0; r <= last; r++)
                aside.Slice(r * Width, columns).CopyTo(result[((row + r) * stride)..]);
        }
    }

    // The next two are the same, once for the widest vectors. They are compiled at their best at once, because the first
    // training steps would otherwise be many times slower.
    private static void Loop(ref float a, int a1, int a2, int a3, ref float panel, int inner, ref float o, int stride)
    {
        if (Vector512.IsHardwareAccelerated)
            Loop512(ref a, a1, a2, a3, ref panel, inner, ref o, stride);
        else
            LoopAny(ref a, a1, a2, a3, ref panel, inner, ref o, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Loop512(ref float a, int a1, int a2, int a3, ref float panel, int inner, ref float o, int stride)
    {
        ref float o1 = ref Unsafe.Add(ref o, stride), o2 = ref Unsafe.Add(ref o1, stride), o3 = ref Unsafe.Add(ref o2, stride);
        var (x0, y0) = (Vector512.LoadUnsafe(ref o), Vector512.LoadUnsafe(ref o, (nuint)Vector512<float>.Count));
        var (x1, y1) = (Vector512.LoadUnsafe(ref o1), Vector512.LoadUnsafe(ref o1, (nuint)Vector512<float>.Count));
        var (x2, y2) = (Vector512.LoadUnsafe(ref o2), Vector512.LoadUnsafe(ref o2, (nuint)Vector512<float>.Count));
        var (x3, y3) = (Vector512.LoadUnsafe(ref o3), Vector512.LoadUnsafe(ref o3, (nuint)Vector512<float>.Count));
        for (int k = 0; k < inner; k++)
        {
            var (x, y) = (Vector512.LoadUnsafe(ref panel), Vector512.LoadUnsafe(ref panel, (nuint)Vector512<float>.Count));
            var w0 = Vector512.Create(a);
            x0 += x * w0;
            y0 += y * w0;
            var w1 = Vector512.Create(Unsafe.Add(ref a, a1));
            x1 += x * w1;
            y1 += y * w1;
            var w2 = Vector512.Create(Unsafe.Add(ref a, a2));
            x2 += x * w2;
            y2 += y * w2;
            var w3 = Vector512.Create(Unsafe.Add(ref a, a3));
            x3 += x * w3;
            y3 += y * w3;
            a = ref Unsafe.Add(ref a, 1);
            panel = ref Unsafe.Add(ref panel, 2 * Vector512<float>.Count);
        }
        x0.StoreUnsafe(ref o);
        y0.StoreUnsafe(ref o, (nuint)Vector512<float>.Count);
        x1.StoreUnsafe(ref o1);
        y1.StoreUnsafe(ref o1, (nuint)Vector512<float>.Count);
        x2.StoreUnsafe(ref o2);
        y2.StoreUnsafe(ref o2, (nuint)Vector512<float>.Count);
        x3.StoreUnsafe(ref o3);
        y3.StoreUnsafe(ref o3, (nuint)Vector512<float>.Count);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void LoopAny(ref float a, int a1, int a2, int a3, ref float panel, int inner, ref float o, int stride)
    {
        ref float o1 = ref Unsafe.Add(ref o, stride), o2 = ref Unsafe.Add(ref o1, stride), o3 = ref Unsafe.Add(ref o2, stride);
        var (x0, y0) = (Vector.LoadUnsafe(ref o), Vector.LoadUnsafe(ref o, (nuint)Vector<float>.Count));
        var (x1, y1) = (Vector.LoadUnsafe(ref o1), Vector.LoadUnsafe(ref o1, (nuint)Vector<float>.Count));
        var (x2, y2) = (Vector.LoadUnsafe(ref o2), Vector.LoadUnsafe(ref o2, (nuint)Vector<float>.Count));
        var (x3, y3) = (Vector.LoadUnsafe(ref o3), Vector.LoadUnsafe(ref o3, (nuint)Vector<float>.Count));
        for (int k = 0; k < inner; k++)
        {
            var (x, y) = (Vector.LoadUnsafe(ref panel), Vector.LoadUnsafe(ref panel, (nuint)Vector<float>.Count));
            var w0 = new Vector<float>(a);
            x0 += x * w0;
            y0 += y * w0;
            var w1 = new Vector<float>(Unsafe.Add(ref a, a1));
            x1 += x * w1;
            y1 += y * w1;
            var w2 = new Vector<float>(Unsafe.Add(ref a, a2));
            x2 += x * w2;
            y2 += y * w2;
            var w3 = new Vector<float>(Unsafe.Add(ref a, a3));
            x3 += x * w3;
            y3 += y * w3;
            a = ref Unsafe.Add(ref a, 1);
            panel = ref Unsafe.Add(ref panel, 2 * Vector<float>.Count);
        }
        x0.StoreUnsafe(ref o);
        y0.StoreUnsafe(ref o, (nuint)Vector<float>.Count);
        x1.StoreUnsafe(ref o1);
        y1.StoreUnsafe(ref o1, (nuint)Vector<float>.Count);
        x2.StoreUnsafe(ref o2);
        y2.StoreUnsafe(ref o2, (nuint)Vector<float>.Count);
        x3.StoreUnsafe(ref o3);
        y3.StoreUnsafe(ref o3, (nuint)Vector<float>.Count);
    }
}
