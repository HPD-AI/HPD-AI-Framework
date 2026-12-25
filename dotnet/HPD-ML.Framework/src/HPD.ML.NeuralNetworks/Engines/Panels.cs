namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// The one fast loop, for matrix products and everything that can be written as one. The right matrix comes in
/// panels: some of its columns, stored line after line, so that the loop reads memory in order.
/// </summary>
/// <remarks>
/// It adds the products of every number in order, and rounds once for each: after the addition, not after the
/// multiplication. So the bits do not depend on the processor, on the panel a column is in, or on the rows next to it.
/// <para>
/// An x86 processor from before about 2013 cannot do that in one instruction, and a program compiled ahead of time
/// assumes such a processor unless it says otherwise (<c>IlcInstructionSet</c>). Doing it anyway gives the same bits,
/// but a hundred times slower. So there the multiplication and the addition each round, and the last digits of a result
/// can differ from those of the same program run the usual way.
/// </para>
/// </remarks>
internal static class Panels
{
    /// <summary>Whether each number is rounded twice, after multiplying and after adding. See above.</summary>
    public static bool RoundsTwice => X86Base.IsSupported && !Fma.IsSupported;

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
                Loop(ref a, a1, a2, a3, 1, ref MemoryMarshal.GetReference(panel), inner, ref result[row * stride], stride);
                continue;
            }

            // The loop always does whole rows of a panel, so what does not count goes somewhere else.
            aside.Clear();
            for (int r = 0; r <= last; r++)
                result.Slice((row + r) * stride, columns).CopyTo(aside[(r * Width)..]);
            Loop(ref a, a1, a2, a3, 1, ref MemoryMarshal.GetReference(panel), inner, ref aside[0], Width);
            for (int r = 0; r <= last; r++)
                aside.Slice(r * Width, columns).CopyTo(result[((row + r) * stride)..]);
        }
    }

    /// <summary>
    /// The same for one group of rows that are anywhere in the left numbers, and all columns of the panel.
    /// </summary>
    /// <param name="left">Has all rows.</param>
    /// <param name="starts">Where each of the rows starts, in order.</param>
    /// <param name="step">How far apart the numbers of a row are.</param>
    /// <param name="panel">Lines of Width numbers, 'inner' of them.</param>
    /// <param name="inner">How many products go into each number.</param>
    /// <param name="result">Rows x Width numbers.</param>
    public static void AddProduct(
        ReadOnlySpan<float> left, ReadOnlySpan<int> starts, int step, ReadOnlySpan<float> panel, int inner, Span<float> result)
    {
        // Again the only check.
        int first = starts[0], a1 = starts[1] - first, a2 = starts[2] - first, a3 = starts[3] - first;
        left = left[first..];
        _ = left[(int)Math.Min(int.MaxValue, Math.Max(Math.Max(a1, a2), a3) + (inner - 1L) * step)];
        ArgumentOutOfRangeException.ThrowIfNegative(Math.Min(Math.Min(a1, a2), a3));
        panel = panel[..(inner * Width)];
        result = result[..(Rows * Width)];
        Loop(ref MemoryMarshal.GetReference(left), a1, a2, a3, step, ref MemoryMarshal.GetReference(panel), inner, ref MemoryMarshal.GetReference(result), Width);
    }

    // The next three are the same: for the widest vectors, for any others, and without the one instruction. They are compiled at their best at once, because the first
    // training steps would otherwise be many times slower.
    private static void Loop(ref float a, int a1, int a2, int a3, int step, ref float panel, int inner, ref float o, int stride)
    {
        if (Vector512.IsHardwareAccelerated)
            Loop512(ref a, a1, a2, a3, step, ref panel, inner, ref o, stride);
        else if (RoundsTwice)
            LoopSeparate(ref a, a1, a2, a3, step, ref panel, inner, ref o, stride);
        else
            LoopAny(ref a, a1, a2, a3, step, ref panel, inner, ref o, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Loop512(ref float a, int a1, int a2, int a3, int step, ref float panel, int inner, ref float o, int stride)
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
            x0 = Vector512.FusedMultiplyAdd(x, w0, x0);
            y0 = Vector512.FusedMultiplyAdd(y, w0, y0);
            var w1 = Vector512.Create(Unsafe.Add(ref a, a1));
            x1 = Vector512.FusedMultiplyAdd(x, w1, x1);
            y1 = Vector512.FusedMultiplyAdd(y, w1, y1);
            var w2 = Vector512.Create(Unsafe.Add(ref a, a2));
            x2 = Vector512.FusedMultiplyAdd(x, w2, x2);
            y2 = Vector512.FusedMultiplyAdd(y, w2, y2);
            var w3 = Vector512.Create(Unsafe.Add(ref a, a3));
            x3 = Vector512.FusedMultiplyAdd(x, w3, x3);
            y3 = Vector512.FusedMultiplyAdd(y, w3, y3);
            a = ref Unsafe.Add(ref a, step);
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
    private static void LoopAny(ref float a, int a1, int a2, int a3, int step, ref float panel, int inner, ref float o, int stride)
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
            x0 = Vector.FusedMultiplyAdd(x, w0, x0);
            y0 = Vector.FusedMultiplyAdd(y, w0, y0);
            var w1 = new Vector<float>(Unsafe.Add(ref a, a1));
            x1 = Vector.FusedMultiplyAdd(x, w1, x1);
            y1 = Vector.FusedMultiplyAdd(y, w1, y1);
            var w2 = new Vector<float>(Unsafe.Add(ref a, a2));
            x2 = Vector.FusedMultiplyAdd(x, w2, x2);
            y2 = Vector.FusedMultiplyAdd(y, w2, y2);
            var w3 = new Vector<float>(Unsafe.Add(ref a, a3));
            x3 = Vector.FusedMultiplyAdd(x, w3, x3);
            y3 = Vector.FusedMultiplyAdd(y, w3, y3);
            a = ref Unsafe.Add(ref a, step);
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void LoopSeparate(ref float a, int a1, int a2, int a3, int step, ref float panel, int inner, ref float o, int stride)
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
            x0 = x * w0 + x0;
            y0 = y * w0 + y0;
            var w1 = new Vector<float>(Unsafe.Add(ref a, a1));
            x1 = x * w1 + x1;
            y1 = y * w1 + y1;
            var w2 = new Vector<float>(Unsafe.Add(ref a, a2));
            x2 = x * w2 + x2;
            y2 = y * w2 + y2;
            var w3 = new Vector<float>(Unsafe.Add(ref a, a3));
            x3 = x * w3 + x3;
            y3 = y * w3 + y3;
            a = ref Unsafe.Add(ref a, step);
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
