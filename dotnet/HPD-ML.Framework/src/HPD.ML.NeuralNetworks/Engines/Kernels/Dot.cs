namespace HPD.ML.NeuralNetworks;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>
/// The sum of the products of two lines, to the same bits on every processor: whatever the width of its vectors, it keeps
/// 32 sums, the number at place i going into sum i % 32, and adds them up in one order. TensorPrimitives.Dot does not.
/// </summary>
internal static class Dot
{
    private const int Sums = 32;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static float Of(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        // The loops below do not check anything, so this does.
        b = b[..a.Length];
        ref float x = ref MemoryMarshal.GetReference(a);
        ref float y = ref MemoryMarshal.GetReference(b);
        int whole = a.Length & ~(Sums - 1);
        Vector128<float> s0, s1, s2, s3, s4, s5, s6, s7; // the 32 sums, four at a time

        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<float> low = default, high = default;
            for (int i = 0; i < whole; i += Sums)
            {
                low = Vector512.FusedMultiplyAdd(Vector512.LoadUnsafe(ref x, (nuint)i), Vector512.LoadUnsafe(ref y, (nuint)i), low);
                high = Vector512.FusedMultiplyAdd(Vector512.LoadUnsafe(ref x, (nuint)i + 16), Vector512.LoadUnsafe(ref y, (nuint)i + 16), high);
            }
            (s0, s1, s2, s3) = (low.GetLower().GetLower(), low.GetLower().GetUpper(), low.GetUpper().GetLower(), low.GetUpper().GetUpper());
            (s4, s5, s6, s7) = (high.GetLower().GetLower(), high.GetLower().GetUpper(), high.GetUpper().GetLower(), high.GetUpper().GetUpper());
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<float> a0 = default, a1 = default, a2 = default, a3 = default;
            for (int i = 0; i < whole; i += Sums)
            {
                a0 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref x, (nuint)i), Vector256.LoadUnsafe(ref y, (nuint)i), a0);
                a1 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref x, (nuint)i + 8), Vector256.LoadUnsafe(ref y, (nuint)i + 8), a1);
                a2 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref x, (nuint)i + 16), Vector256.LoadUnsafe(ref y, (nuint)i + 16), a2);
                a3 = Vector256.FusedMultiplyAdd(Vector256.LoadUnsafe(ref x, (nuint)i + 24), Vector256.LoadUnsafe(ref y, (nuint)i + 24), a3);
            }
            (s0, s1, s2, s3) = (a0.GetLower(), a0.GetUpper(), a1.GetLower(), a1.GetUpper());
            (s4, s5, s6, s7) = (a2.GetLower(), a2.GetUpper(), a3.GetLower(), a3.GetUpper());
        }
        else
        {
            s0 = s1 = s2 = s3 = s4 = s5 = s6 = s7 = default;
            for (int i = 0; i < whole; i += Sums)
            {
                s0 = Four(ref x, ref y, i, s0);
                s1 = Four(ref x, ref y, i + 4, s1);
                s2 = Four(ref x, ref y, i + 8, s2);
                s3 = Four(ref x, ref y, i + 12, s3);
                s4 = Four(ref x, ref y, i + 16, s4);
                s5 = Four(ref x, ref y, i + 20, s5);
                s6 = Four(ref x, ref y, i + 24, s6);
                s7 = Four(ref x, ref y, i + 28, s7);
            }
        }

        var four = ((s0 + s4) + (s2 + s6)) + ((s1 + s5) + (s3 + s7));
        float sum = (four.GetElement(0) + four.GetElement(2)) + (four.GetElement(1) + four.GetElement(3));
        for (int i = whole; i < a.Length; i++)
            sum = MathF.FusedMultiplyAdd(a[i], b[i], sum);
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Four(ref float x, ref float y, int at, Vector128<float> sum)
        => Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref x, (nuint)at), Vector128.LoadUnsafe(ref y, (nuint)at), sum);
}
