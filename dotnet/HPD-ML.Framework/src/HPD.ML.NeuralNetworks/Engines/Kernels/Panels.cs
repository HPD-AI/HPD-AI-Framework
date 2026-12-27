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
/// It adds the products of every number in order, and rounds once for each: after the addition, not after the
/// multiplication. So the bits do not depend on the processor, on the panel a column is in, or on the rows next to it.
/// A processor from before about 2013 cannot do that in one instruction. It gives the same bits, but slowly.
/// </remarks>
internal static class Panels
{
    /// <summary>How many columns a panel has.</summary>
    public static int Width { get; } = 2 * (Vector512.IsHardwareAccelerated ? Vector512<float>.Count : Vector<float>.Count);

    /// <summary>How many rows of the result go together at least. <see cref="FilterGradientKernel"/> uses this many.</summary>
    public const int Rows = 4;

    /// <summary>
    /// How many go together in a long product: 12 sums, which with the 2 vectors of a panel and one number of the left
    /// side fill the 16 registers that the smallest x64 processors have. Four rows leave the processor waiting for
    /// additions.
    /// </summary>
    public const int Tall = 6;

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

        Span<float> aside = stackalloc float[Tall * Width];
        for (int row = 0; row < rows;)
        {
            // Six rows while there are that many, but not for eight, which are two groups of four.
            int remaining = rows - row, together = remaining > Rows && remaining != 2 * Rows ? Tall : Rows;
            int count = Math.Min(together, remaining), last = count - 1;
            ref float a = ref MemoryMarshal.GetReference(left[(row * leftStride)..]);
            int a1 = Math.Min(1, last) * leftStride, a2 = Math.Min(2, last) * leftStride, a3 = Math.Min(3, last) * leftStride;
            int a4 = Math.Min(4, last) * leftStride, a5 = Math.Min(5, last) * leftStride;

            // The loops always do whole rows of a panel, so what does not count goes somewhere else.
            bool whole = count == together && columns == Width;
            if (!whole)
            {
                aside.Clear();
                for (int r = 0; r < count; r++)
                    result.Slice((row + r) * stride, columns).CopyTo(aside[(r * Width)..]);
            }
            ref float o = ref whole ? ref result[row * stride] : ref aside[0];
            int apart = whole ? stride : Width;
            if (together == Tall)
                SixRows(ref a, a1, a2, a3, a4, a5, ref MemoryMarshal.GetReference(panel), inner, ref o, apart);
            else
                FourRows(ref a, a1, a2, a3, 1, ref MemoryMarshal.GetReference(panel), inner, ref o, apart);
            if (!whole)
                for (int r = 0; r < count; r++)
                    aside.Slice(r * Width, columns).CopyTo(result[((row + r) * stride)..]);
            row += count;
        }
    }

    /// <summary>How many panels <see cref="AddRow"/> takes at once.</summary>
    public const int Abreast = 4;

    /// <summary>
    /// The product of one row with <see cref="Abreast"/> panels that follow each other, added to their columns. It reads the
    /// right numbers in the order they lie in, and each column comes to the same bits as in <see cref="AddProduct(ReadOnlySpan{float}, int, ReadOnlySpan{float}, int, int, Span{float}, int, int)"/>.
    /// </summary>
    /// <param name="left">'inner' numbers.</param>
    /// <param name="panels">Panel after panel, each 'inner' lines of Width numbers.</param>
    /// <param name="result">Abreast x Width numbers.</param>
    public static void AddRow(ReadOnlySpan<float> left, ReadOnlySpan<float> panels, int inner, Span<float> result)
    {
        // The loop below does not check anything, so this does.
        left = left[..inner];
        panels = panels[..(Abreast * inner * Width)];
        result = result[..(Abreast * Width)];
        ref float a = ref MemoryMarshal.GetReference(left);
        ref float panel = ref MemoryMarshal.GetReference(panels);
        ref float o = ref MemoryMarshal.GetReference(result);
        if (Vector512.IsHardwareAccelerated)
            Row<Widest, Vector512<float>>(ref a, ref panel, inner, ref o);
        else
            Row<Usual, Vector<float>>(ref a, ref panel, inner, ref o);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Row<TLanes, TVector>(ref float a, ref float panel, int inner, ref float o)
        where TLanes : ILanes<TVector>
        where TVector : struct
    {
        nuint lanes = TLanes.Count, width = 2 * lanes;
        nuint apart = (nuint)inner * width; // from one panel to the next
        var (x0, y0) = (TLanes.Load(ref o, 0), TLanes.Load(ref o, lanes));
        var (x1, y1) = (TLanes.Load(ref o, width), TLanes.Load(ref o, width + lanes));
        var (x2, y2) = (TLanes.Load(ref o, 2 * width), TLanes.Load(ref o, 2 * width + lanes));
        var (x3, y3) = (TLanes.Load(ref o, 3 * width), TLanes.Load(ref o, 3 * width + lanes));
        for (int k = 0; k < inner; k++)
        {
            var w = TLanes.All(Unsafe.Add(ref a, k));
            nuint line = (nuint)k * width;
            x0 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line), w, x0);
            y0 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line + lanes), w, y0);
            x1 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line + apart), w, x1);
            y1 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line + apart + lanes), w, y1);
            x2 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line + 2 * apart), w, x2);
            y2 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line + 2 * apart + lanes), w, y2);
            x3 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line + 3 * apart), w, x3);
            y3 = TLanes.MultiplyAdd(TLanes.Load(ref panel, line + 3 * apart + lanes), w, y3);
        }
        TLanes.Store(x0, ref o, 0);
        TLanes.Store(y0, ref o, lanes);
        TLanes.Store(x1, ref o, width);
        TLanes.Store(y1, ref o, width + lanes);
        TLanes.Store(x2, ref o, 2 * width);
        TLanes.Store(y2, ref o, 2 * width + lanes);
        TLanes.Store(x3, ref o, 3 * width);
        TLanes.Store(y3, ref o, 3 * width + lanes);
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
        FourRows(ref MemoryMarshal.GetReference(left), a1, a2, a3, step, ref MemoryMarshal.GetReference(panel), inner, ref MemoryMarshal.GetReference(result), Width);
    }

    // Each loop is written once, for any width. The compiler makes one for each width that is used here, also ahead of
    // time. They are compiled at their best at once, because the first training steps would otherwise be many times slower.
    private static void SixRows(
        ref float a, int a1, int a2, int a3, int a4, int a5, ref float panel, int inner, ref float o, int stride)
    {
        if (Vector512.IsHardwareAccelerated)
            Six<Widest, Vector512<float>>(ref a, a1, a2, a3, a4, a5, ref panel, inner, ref o, stride);
        else
            Six<Usual, Vector<float>>(ref a, a1, a2, a3, a4, a5, ref panel, inner, ref o, stride);
    }

    private static void FourRows(ref float a, int a1, int a2, int a3, int step, ref float panel, int inner, ref float o, int stride)
    {
        if (Vector512.IsHardwareAccelerated)
            Four<Widest, Vector512<float>>(ref a, a1, a2, a3, step, ref panel, inner, ref o, stride);
        else
            Four<Usual, Vector<float>>(ref a, a1, a2, a3, step, ref panel, inner, ref o, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Four<TLanes, TVector>(
        ref float a, int a1, int a2, int a3, int step, ref float panel, int inner, ref float o, int stride)
        where TLanes : ILanes<TVector>
        where TVector : struct
    {
        ref float o1 = ref Unsafe.Add(ref o, stride), o2 = ref Unsafe.Add(ref o1, stride), o3 = ref Unsafe.Add(ref o2, stride);
        var (x0, y0) = (TLanes.Load(ref o, 0), TLanes.Load(ref o, TLanes.Count));
        var (x1, y1) = (TLanes.Load(ref o1, 0), TLanes.Load(ref o1, TLanes.Count));
        var (x2, y2) = (TLanes.Load(ref o2, 0), TLanes.Load(ref o2, TLanes.Count));
        var (x3, y3) = (TLanes.Load(ref o3, 0), TLanes.Load(ref o3, TLanes.Count));
        for (int k = 0; k < inner; k++)
        {
            var (x, y) = (TLanes.Load(ref panel, 0), TLanes.Load(ref panel, TLanes.Count));
            var w0 = TLanes.All(a);
            x0 = TLanes.MultiplyAdd(x, w0, x0);
            y0 = TLanes.MultiplyAdd(y, w0, y0);
            var w1 = TLanes.All(Unsafe.Add(ref a, a1));
            x1 = TLanes.MultiplyAdd(x, w1, x1);
            y1 = TLanes.MultiplyAdd(y, w1, y1);
            var w2 = TLanes.All(Unsafe.Add(ref a, a2));
            x2 = TLanes.MultiplyAdd(x, w2, x2);
            y2 = TLanes.MultiplyAdd(y, w2, y2);
            var w3 = TLanes.All(Unsafe.Add(ref a, a3));
            x3 = TLanes.MultiplyAdd(x, w3, x3);
            y3 = TLanes.MultiplyAdd(y, w3, y3);
            a = ref Unsafe.Add(ref a, step);
            panel = ref Unsafe.Add(ref panel, (int)(2 * TLanes.Count));
        }
        TLanes.Store(x0, ref o, 0);
        TLanes.Store(y0, ref o, TLanes.Count);
        TLanes.Store(x1, ref o1, 0);
        TLanes.Store(y1, ref o1, TLanes.Count);
        TLanes.Store(x2, ref o2, 0);
        TLanes.Store(y2, ref o2, TLanes.Count);
        TLanes.Store(x3, ref o3, 0);
        TLanes.Store(y3, ref o3, TLanes.Count);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Six<TLanes, TVector>(
        ref float a, int a1, int a2, int a3, int a4, int a5, ref float panel, int inner, ref float o, int stride)
        where TLanes : ILanes<TVector>
        where TVector : struct
    {
        ref float o1 = ref Unsafe.Add(ref o, stride), o2 = ref Unsafe.Add(ref o1, stride), o3 = ref Unsafe.Add(ref o2, stride), o4 = ref Unsafe.Add(ref o3, stride), o5 = ref Unsafe.Add(ref o4, stride);
        var (x0, y0) = (TLanes.Load(ref o, 0), TLanes.Load(ref o, TLanes.Count));
        var (x1, y1) = (TLanes.Load(ref o1, 0), TLanes.Load(ref o1, TLanes.Count));
        var (x2, y2) = (TLanes.Load(ref o2, 0), TLanes.Load(ref o2, TLanes.Count));
        var (x3, y3) = (TLanes.Load(ref o3, 0), TLanes.Load(ref o3, TLanes.Count));
        var (x4, y4) = (TLanes.Load(ref o4, 0), TLanes.Load(ref o4, TLanes.Count));
        var (x5, y5) = (TLanes.Load(ref o5, 0), TLanes.Load(ref o5, TLanes.Count));
        for (int k = 0; k < inner; k++)
        {
            var (x, y) = (TLanes.Load(ref panel, 0), TLanes.Load(ref panel, TLanes.Count));
            var w0 = TLanes.All(a);
            x0 = TLanes.MultiplyAdd(x, w0, x0);
            y0 = TLanes.MultiplyAdd(y, w0, y0);
            var w1 = TLanes.All(Unsafe.Add(ref a, a1));
            x1 = TLanes.MultiplyAdd(x, w1, x1);
            y1 = TLanes.MultiplyAdd(y, w1, y1);
            var w2 = TLanes.All(Unsafe.Add(ref a, a2));
            x2 = TLanes.MultiplyAdd(x, w2, x2);
            y2 = TLanes.MultiplyAdd(y, w2, y2);
            var w3 = TLanes.All(Unsafe.Add(ref a, a3));
            x3 = TLanes.MultiplyAdd(x, w3, x3);
            y3 = TLanes.MultiplyAdd(y, w3, y3);
            var w4 = TLanes.All(Unsafe.Add(ref a, a4));
            x4 = TLanes.MultiplyAdd(x, w4, x4);
            y4 = TLanes.MultiplyAdd(y, w4, y4);
            var w5 = TLanes.All(Unsafe.Add(ref a, a5));
            x5 = TLanes.MultiplyAdd(x, w5, x5);
            y5 = TLanes.MultiplyAdd(y, w5, y5);
            a = ref Unsafe.Add(ref a, 1);
            panel = ref Unsafe.Add(ref panel, (int)(2 * TLanes.Count));
        }
        TLanes.Store(x0, ref o, 0);
        TLanes.Store(y0, ref o, TLanes.Count);
        TLanes.Store(x1, ref o1, 0);
        TLanes.Store(y1, ref o1, TLanes.Count);
        TLanes.Store(x2, ref o2, 0);
        TLanes.Store(y2, ref o2, TLanes.Count);
        TLanes.Store(x3, ref o3, 0);
        TLanes.Store(y3, ref o3, TLanes.Count);
        TLanes.Store(x4, ref o4, 0);
        TLanes.Store(y4, ref o4, TLanes.Count);
        TLanes.Store(x5, ref o5, 0);
        TLanes.Store(y5, ref o5, TLanes.Count);
    }

    /// <summary>What a loop needs of a vector of floats.</summary>
    private interface ILanes<TVector>
    {
        static abstract nuint Count { get; }
        static abstract TVector Load(ref float start, nuint at);
        static abstract TVector All(float number);
        static abstract TVector MultiplyAdd(TVector x, TVector y, TVector addend);
        static abstract void Store(TVector x, ref float start, nuint at);
    }

    /// <summary>64 bytes, where the processor has them.</summary>
    private readonly struct Widest : ILanes<Vector512<float>>
    {
        public static nuint Count => (nuint)Vector512<float>.Count;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<float> Load(ref float start, nuint at) => Vector512.LoadUnsafe(ref start, at);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<float> All(float number) => Vector512.Create(number);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector512<float> MultiplyAdd(Vector512<float> x, Vector512<float> y, Vector512<float> addend) => Vector512.FusedMultiplyAdd(x, y, addend);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(Vector512<float> x, ref float start, nuint at) => x.StoreUnsafe(ref start, at);
    }

    /// <summary>What the processor has otherwise: 32 bytes, or 16 as on Arm.</summary>
    private readonly struct Usual : ILanes<Vector<float>>
    {
        public static nuint Count => (nuint)Vector<float>.Count;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector<float> Load(ref float start, nuint at) => Vector.LoadUnsafe(ref start, at);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector<float> All(float number) => new Vector<float>(number);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector<float> MultiplyAdd(Vector<float> x, Vector<float> y, Vector<float> addend) => Vector.FusedMultiplyAdd(x, y, addend);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(Vector<float> x, ref float start, nuint at) => x.StoreUnsafe(ref start, at);
    }
}
