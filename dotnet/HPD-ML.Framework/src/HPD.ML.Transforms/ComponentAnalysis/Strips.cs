namespace HPD.ML.Transforms;

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// Fast products of matrices that are stored in strips: 16 columns side by side, row after row, and then the next 16.
/// Missing columns of the last strip are 0. Every sum adds its terms row by row, so it does not depend on how many numbers
/// the processor handles at once.
/// </summary>
internal static class Strips
{
    public const int Width = 16;

    /// <summary>So many rows are multiplied at a time that two strips fit in the fastest memory of a core.</summary>
    public const int Depth = 128;

    public static int RoundUp(int count) => (count + Width - 1) / Width * Width;

    /// <summary>Where a number is in a matrix whose strips are <paramref name="rows"/> long.</summary>
    public static int At(int row, int column, int rows)
        => column / Width * Width * rows + row * Width + column % Width;

    public static double[] Padded(double[] values)
    {
        var padded = new double[RoundUp(values.Length)];
        values.CopyTo(padded, 0);
        return padded;
    }

    /// <summary>values - mean, where mean and result are longer, up to a whole strip.</summary>
    public static void Subtract(ReadOnlySpan<float> values, ReadOnlySpan<double> mean, Span<double> result)
    {
        int i = 0;
        for (; i <= values.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            Vector.Widen(new Vector<float>(values[i..]), out var low, out var high);
            (low - new Vector<double>(mean[i..])).CopyTo(result[i..]);
            (high - new Vector<double>(mean[(i + Vector<double>.Count)..])).CopyTo(result[(i + Vector<double>.Count)..]);
        }
        for (; i < values.Length; i++)
            result[i] = values[i] - mean[i];
    }

    /// <summary>sums += values</summary>
    public static void Add(ReadOnlySpan<float> values, Span<double> sums)
    {
        int i = 0;
        for (; i <= values.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            Vector.Widen(new Vector<float>(values[i..]), out var low, out var high);
            (low + new Vector<double>(sums[i..])).CopyTo(sums[i..]);
            (high + new Vector<double>(sums[(i + Vector<double>.Count)..])).CopyTo(sums[(i + Vector<double>.Count)..]);
        }
        for (; i < values.Length; i++)
            sums[i] += values[i];
    }

    /// <summary>
    /// Adds aᵀ · b to a block of 16 x 16 numbers, where a and b are one strip each.
    /// </summary>
    /// <param name="stride">How far apart two rows of the block are.</param>
    public static void AddProduct(ReadOnlySpan<double> a, ReadOnlySpan<double> b, int rows, Span<double> block, int stride)
    {
        if (a.Length < rows * Width || b.Length < rows * Width || block.Length < (Width - 1) * stride + Width)
            throw new ArgumentException("A strip or the block is too short.");

        ref double left = ref MemoryMarshal.GetReference(a);
        ref double right = ref MemoryMarshal.GetReference(b);
        nuint count = (nuint)Vector<double>.Count;
        for (int i = 0; i < Width; i += 4)
            for (nuint j = 0; j < Width; j += 2 * count)
            {
                ref double target = ref Unsafe.Add(ref MemoryMarshal.GetReference(block), i * stride + (int)j);
                nuint row1 = (nuint)stride, row2 = 2 * row1, row3 = 3 * row1;
                var s00 = Vector.LoadUnsafe(ref target);
                var s01 = Vector.LoadUnsafe(ref target, count);
                var s10 = Vector.LoadUnsafe(ref target, row1);
                var s11 = Vector.LoadUnsafe(ref target, row1 + count);
                var s20 = Vector.LoadUnsafe(ref target, row2);
                var s21 = Vector.LoadUnsafe(ref target, row2 + count);
                var s30 = Vector.LoadUnsafe(ref target, row3);
                var s31 = Vector.LoadUnsafe(ref target, row3 + count);

                nuint end = (nuint)rows * Width;
                for (nuint at = 0; at < end; at += Width)
                {
                    var b0 = Vector.LoadUnsafe(ref right, at + j);
                    var b1 = Vector.LoadUnsafe(ref right, at + j + count);
                    ref double from = ref Unsafe.Add(ref left, at + (nuint)i);
                    var a0 = new Vector<double>(from);
                    s00 = Vector.MultiplyAddEstimate(a0, b0, s00);
                    s01 = Vector.MultiplyAddEstimate(a0, b1, s01);
                    var a1 = new Vector<double>(Unsafe.Add(ref from, 1));
                    s10 = Vector.MultiplyAddEstimate(a1, b0, s10);
                    s11 = Vector.MultiplyAddEstimate(a1, b1, s11);
                    var a2 = new Vector<double>(Unsafe.Add(ref from, 2));
                    s20 = Vector.MultiplyAddEstimate(a2, b0, s20);
                    s21 = Vector.MultiplyAddEstimate(a2, b1, s21);
                    var a3 = new Vector<double>(Unsafe.Add(ref from, 3));
                    s30 = Vector.MultiplyAddEstimate(a3, b0, s30);
                    s31 = Vector.MultiplyAddEstimate(a3, b1, s31);
                }

                s00.StoreUnsafe(ref target);
                s01.StoreUnsafe(ref target, count);
                s10.StoreUnsafe(ref target, row1);
                s11.StoreUnsafe(ref target, row1 + count);
                s20.StoreUnsafe(ref target, row2);
                s21.StoreUnsafe(ref target, row2 + count);
                s30.StoreUnsafe(ref target, row3);
                s31.StoreUnsafe(ref target, row3 + count);
            }
    }
}
