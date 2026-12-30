namespace HPD.ML.NeuralNetworks;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

/// <summary>Which instructions the products of 8-bit numbers are added up with. All give the same bits.</summary>
internal enum Int8Path
{
    Plain,
    Ssse3,
    Avx2,
    AvxVnni,
    AdvSimd,
    Dp
}

/// <summary>
/// The products of rows of 8-bit numbers with the lines of a stored matrix in 8 or 4 bits (<see cref="SmallWeights"/>).
/// The rows are cut into blocks of 32 numbers, and each is rounded to whole numbers from -127 to 127, which times its scale
/// are near the numbers. The products of two blocks are added up in whole numbers, which is exact, and then multiplied by
/// the scale of the line and that of the row. Those are added up in floats block after block, so every number of the result
/// has the same bits on every processor.
/// </summary>
/// <remarks>A rounded row is its 32 bytes for each block, then the scales, and then the sum of the bytes of each block.</remarks>
internal static class Int8Products
{
    public const int Block = SmallWeights.Block, Lines = SmallWeights.Lines, Rows = 4, Abreast = 4;

    private const int Half = Lines / 2; // the lines that 8 sums are of

    public static Int8Path Best { get; } =
        System.Runtime.Intrinsics.X86.AvxVnni.IsSupported ? Int8Path.AvxVnni
        : System.Runtime.Intrinsics.X86.Avx2.IsSupported ? Int8Path.Avx2
        : System.Runtime.Intrinsics.X86.Ssse3.IsSupported ? Int8Path.Ssse3
        : System.Runtime.Intrinsics.Arm.Dp.IsSupported ? Int8Path.Dp
        : System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported ? Int8Path.AdvSimd
        : Int8Path.Plain;

    /// <summary>Those that run here.</summary>
    public static IEnumerable<Int8Path> Supported => Enum.GetValues<Int8Path>().Where(path => path switch
    {
        Int8Path.Ssse3 => System.Runtime.Intrinsics.X86.Ssse3.IsSupported,
        Int8Path.Avx2 => System.Runtime.Intrinsics.X86.Avx2.IsSupported,
        Int8Path.AvxVnni => System.Runtime.Intrinsics.X86.AvxVnni.IsSupported,
        Int8Path.AdvSimd => System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported,
        Int8Path.Dp => System.Runtime.Intrinsics.Arm.Dp.IsSupported,
        _ => true
    });

    public static int RowBytes(int blocks) => blocks * (Block + sizeof(float) + sizeof(int));

    // ---- Rounding ----

    /// <summary>Rounds a block, and gives its scale: NaN if a number is not finite, which its products then are too.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static float Round(ReadOnlySpan<float> numbers, Span<sbyte> rounded)
    {
        numbers = numbers[..Block];
        rounded = rounded[..Block];
        ref float x = ref MemoryMarshal.GetReference(numbers);
        // The largest without its sign, taken from the bits, where NaN and infinity are above all numbers.
        var largest = Vector128<int>.Zero;
        for (nuint i = 0; i < Block; i += 4)
            largest = Vector128.Max(largest, Vector128.LoadUnsafe(ref x, i).AsInt32() & Vector128.Create(int.MaxValue));
        int bits = Math.Max(Math.Max(largest[0], largest[1]), Math.Max(largest[2], largest[3]));
        float max = BitConverter.Int32BitsToSingle(bits);
        // So small that the inverse of the scale would not be finite counts as 0.
        if (bits >= 0x7F800000 || max < 1e-30f)
        {
            rounded.Clear();
            return bits >= 0x7F800000 ? float.NaN : 0;
        }
        var factor = Vector128.Create(127 / max);
        ref sbyte to = ref MemoryMarshal.GetReference(rounded);
        for (nuint i = 0; i < Block; i += 16)
        {
            var a = Whole(ref x, i);
            var b = Whole(ref x, i + 4);
            var c = Whole(ref x, i + 8);
            var d = Whole(ref x, i + 12);
            Vector128.Narrow(Vector128.Narrow(a, b), Vector128.Narrow(c, d)).StoreUnsafe(ref to, i);
        }
        return max / 127;

        // To the nearest, and to the even one of two that are as near.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector128<int> Whole(ref float start, nuint at)
            => Vector128.ConvertToInt32(Vector128.Round(Vector128.LoadUnsafe(ref start, at) * factor));
    }

    public static void RoundRow(ReadOnlySpan<float> numbers, Span<byte> row)
    {
        int blocks = (numbers.Length + Block - 1) / Block;
        var values = MemoryMarshal.Cast<byte, sbyte>(row[..(blocks * Block)]);
        var scales = MemoryMarshal.Cast<byte, float>(row.Slice(blocks * Block, blocks * sizeof(float)));
        var sums = MemoryMarshal.Cast<byte, int>(row.Slice(blocks * (Block + sizeof(float)), blocks * sizeof(int)));
        Span<float> last = stackalloc float[Block];
        for (int b = 0; b < blocks; b++)
        {
            var rounded = values.Slice(b * Block, Block);
            if (numbers.Length - b * Block >= Block)
                scales[b] = Round(numbers[(b * Block)..], rounded);
            else
            {
                last.Clear();
                numbers[(b * Block)..].CopyTo(last);
                scales[b] = Round(last, rounded);
            }
            int sum = 0;
            foreach (sbyte value in rounded)
                sum += value;
            sums[b] = sum;
        }
    }

    // ---- Products ----

    /// <summary>
    /// Writes rows x lines of the panels. Some columns of the last panel may not be there.
    /// </summary>
    /// <param name="rows">Rounded rows, one after another.</param>
    /// <param name="panels">Panel after panel, as they are stored.</param>
    /// <param name="result">Starts at the first row and the first column of the first panel.</param>
    /// <param name="stride">How far apart the rows of the result are.</param>
    /// <param name="columns">How many columns there are from the first of the first panel on.</param>
    public static void Multiply(
        Int8Path path, ElementType form, ReadOnlySpan<byte> rows, ReadOnlySpan<byte> panels, int blocks, int count, int panelCount,
        Span<float> result, int stride, int columns)
    {
        // The loops below do not check anything, so this does.
        int row = RowBytes(blocks), panel = blocks * SmallWeights.BlockBytes(form);
        bool four = form == ElementType.Int4;
        columns = Math.Min(columns, panelCount * Lines);
        rows = rows[..(count * row)];
        panels = panels[..(panelCount * panel)];
        result = result[..((count - 1) * stride + columns)];
        ref byte a = ref MemoryMarshal.GetReference(rows);
        ref byte b = ref MemoryMarshal.GetReference(panels);
        Span<float> aside = stackalloc float[Rows * Abreast * Lines];

        for (int r = 0; r < count;)
        {
            // Four rows with one panel at a time, or one row with four panels: enough sums to keep the processor busy.
            int together = count - r >= Rows ? Rows : 1;
            for (int p = 0; p < panelCount;)
            {
                int abreast = together == 1 && panelCount - p >= Abreast ? Abreast : 1;
                int width = abreast * Lines, there = Math.Min(width, columns - p * Lines);
                bool whole = there == width;
                ref float o = ref whole ? ref result[r * stride + p * Lines] : ref aside[0];
                Group(
                    path, four, ref Unsafe.Add(ref a, r * row), row, together, ref Unsafe.Add(ref b, p * panel), panel, abreast, blocks,
                    ref o, whole ? stride : width);
                if (!whole)
                    for (int i = 0; i < together; i++)
                        aside.Slice(i * width, there).CopyTo(result[((r + i) * stride + p * Lines)..]);
                p += abreast;
            }
            r += together;
        }
    }

    /// <summary>Four rows with one panel, one row with four panels, or one row with one.</summary>
    private static void Group(
        Int8Path path, bool four, ref byte rows, int row, int count, ref byte panels, int panel, int abreast, int blocks,
        ref float result, int stride)
    {
        switch (path)
        {
            case Int8Path.AvxVnni when four:
                Run<Vnni, Four256, Wide, Vector256<int>, Vector256<byte>, Vector256<sbyte>, Vector256<float>>(
                    ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.AvxVnni:
                Run<Vnni, Shifted256, Wide, Vector256<int>, Vector256<byte>, Vector256<sbyte>, Vector256<float>>(
                    ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.Avx2 when four:
                Run<Pairs256, Four256, Wide, Vector256<int>, Vector256<byte>, Vector256<sbyte>, Vector256<float>>(
                    ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.Avx2:
                Run<Pairs256, Eight256, Wide, Vector256<int>, Vector256<byte>, Vector256<sbyte>, Vector256<float>>(
                    ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.Ssse3 when four:
                Narrowly<Pairs128, Four128>(ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.Ssse3:
                Narrowly<Pairs128, Eight128>(ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.Dp when four:
                Narrowly<DotProducts, Four128>(ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.Dp:
                Narrowly<DotProducts, Eight128>(ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.AdvSimd when four:
                Narrowly<Widening, Four128>(ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            case Int8Path.AdvSimd:
                Narrowly<Widening, Eight128>(ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
            default:
                Plain(four, ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);
                break;
        }
    }

    private static void Narrowly<TAdd, TForm>(
        ref byte rows, int row, int count, ref byte panels, int panel, int abreast, int blocks, ref float result, int stride)
        where TAdd : IAdd<Two<Vector128<int>>, Two<Vector128<byte>>, Vector128<sbyte>>
        where TForm : IForm<Two<Vector128<int>>, Two<Vector128<byte>>, Two<Vector128<float>>>
        => Run<TAdd, TForm, Narrow, Two<Vector128<int>>, Two<Vector128<byte>>, Vector128<sbyte>, Two<Vector128<float>>>(
            ref rows, row, count, ref panels, panel, abreast, blocks, ref result, stride);

    private static void Plain(
        bool four, ref byte rows, int row, int count, ref byte panels, int panel, int abreast, int blocks, ref float result, int stride)
    {
        var form = four ? ElementType.Int4 : ElementType.Int8;
        int blockBytes = SmallWeights.BlockBytes(form), start = SmallWeights.Values(form);
        for (int r = 0; r < count; r++)
        for (int j = 0; j < abreast * Lines; j++)
        {
            ref byte a = ref Unsafe.Add(ref rows, r * row);
            ref byte mine = ref Unsafe.Add(ref panels, j / Lines * panel);
            int line = j % Lines;
            float total = 0;
            for (int b = 0; b < blocks; b++)
            {
                ref byte block = ref Unsafe.Add(ref mine, b * blockBytes);
                int zero = four ? (sbyte)Unsafe.Add(ref block, Lines * sizeof(ushort) + line) : 0;
                int sum = 0;
                for (int k = 0; k < Block; k++)
                {
                    int number = four
                        ? ((Unsafe.Add(ref block, start + k / 4 * 32 + line % Half * 4 + k % 4) >> (line / Half * 4)) & 15) - zero
                        : (sbyte)Unsafe.Add(ref block, start + k / 4 * Lines * 4 + line * 4 + k % 4);
                    sum += (sbyte)Unsafe.Add(ref a, b * Block + k) * number;
                }
                float scale = four
                    ? BitConverter.UInt32BitsToSingle((uint)Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref block, line * sizeof(ushort))) << 16)
                    : Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref block, line * sizeof(float)));
                float rowScale = Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref a, blocks * Block + b * sizeof(float)));
                total += sum * scale * rowScale;
            }
            Unsafe.Add(ref result, r * stride + j) = total;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Run<TAdd, TForm, TTotal, TSum, TWeights, TFour, TFloats>(
        ref byte rows, int row, int count, ref byte panels, int panel, int abreast, int blocks, ref float result, int stride)
        where TAdd : IAdd<TSum, TWeights, TFour>
        where TForm : IForm<TSum, TWeights, TFloats>
        where TTotal : ITotal<TSum, TFloats>
        where TSum : struct
        where TWeights : struct
        where TFour : struct
        where TFloats : struct
    {
        if (count == Rows)
            FourRows<TAdd, TForm, TTotal, TSum, TWeights, TFour, TFloats>(ref rows, row, ref panels, blocks, ref result, stride);
        else if (abreast == Abreast)
            FourPanels<TAdd, TForm, TTotal, TSum, TWeights, TFour, TFloats>(ref rows, ref panels, panel, blocks, ref result);
        else
            One<TAdd, TForm, TTotal, TSum, TWeights, TFour, TFloats>(ref rows, ref panels, blocks, ref result);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FourRows<TAdd, TForm, TTotal, TSum, TWeights, TFour, TFloats>(
        ref byte rows, int row, ref byte panel, int blocks, ref float result, int stride)
        where TAdd : IAdd<TSum, TWeights, TFour>
        where TForm : IForm<TSum, TWeights, TFloats>
        where TTotal : ITotal<TSum, TFloats>
        where TSum : struct
        where TWeights : struct
        where TFour : struct
        where TFloats : struct
    {
        ref byte a0 = ref rows, a1 = ref Unsafe.Add(ref a0, row), a2 = ref Unsafe.Add(ref a1, row), a3 = ref Unsafe.Add(ref a2, row);
        nint scales = blocks * Block, sums = blocks * (Block + sizeof(float));
        TFloats x0 = default, y0 = default, x1 = default, y1 = default, x2 = default, y2 = default, x3 = default, y3 = default;
        for (int b = 0; b < blocks; b++)
        {
            ref byte block = ref Unsafe.Add(ref panel, b * TForm.BlockBytes);
            nint sum = sums + b * sizeof(int);
            var (s0, t0) = (TForm.Start(ref block, 0, ref a0, sum), TForm.Start(ref block, Half, ref a0, sum));
            var (s1, t1) = (TForm.Start(ref block, 0, ref a1, sum), TForm.Start(ref block, Half, ref a1, sum));
            var (s2, t2) = (TForm.Start(ref block, 0, ref a2, sum), TForm.Start(ref block, Half, ref a2, sum));
            var (s3, t3) = (TForm.Start(ref block, 0, ref a3, sum), TForm.Start(ref block, Half, ref a3, sum));
            for (nint at = 0; at < Block; at += 4)
            {
                TForm.Load(ref block, at, out var v, out var w);
                nint from = b * Block + at;
                var four = TAdd.Four(ref a0, from);
                (s0, t0) = (TAdd.Add(s0, v, four), TAdd.Add(t0, w, four));
                four = TAdd.Four(ref a1, from);
                (s1, t1) = (TAdd.Add(s1, v, four), TAdd.Add(t1, w, four));
                four = TAdd.Four(ref a2, from);
                (s2, t2) = (TAdd.Add(s2, v, four), TAdd.Add(t2, w, four));
                four = TAdd.Four(ref a3, from);
                (s3, t3) = (TAdd.Add(s3, v, four), TAdd.Add(t3, w, four));
            }
            nint scale = scales + b * sizeof(float);
            var (low, high) = (TForm.Scales(ref block, 0), TForm.Scales(ref block, Half));
            x0 = TTotal.Add(x0, s0, low, ref a0, scale);
            y0 = TTotal.Add(y0, t0, high, ref a0, scale);
            x1 = TTotal.Add(x1, s1, low, ref a1, scale);
            y1 = TTotal.Add(y1, t1, high, ref a1, scale);
            x2 = TTotal.Add(x2, s2, low, ref a2, scale);
            y2 = TTotal.Add(y2, t2, high, ref a2, scale);
            x3 = TTotal.Add(x3, s3, low, ref a3, scale);
            y3 = TTotal.Add(y3, t3, high, ref a3, scale);
        }
        TTotal.Store(x0, ref result, 0);
        TTotal.Store(y0, ref result, Half);
        TTotal.Store(x1, ref result, stride);
        TTotal.Store(y1, ref result, stride + Half);
        TTotal.Store(x2, ref result, 2 * stride);
        TTotal.Store(y2, ref result, 2 * stride + Half);
        TTotal.Store(x3, ref result, 3 * stride);
        TTotal.Store(y3, ref result, 3 * stride + Half);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FourPanels<TAdd, TForm, TTotal, TSum, TWeights, TFour, TFloats>(
        ref byte row, ref byte panels, int panel, int blocks, ref float result)
        where TAdd : IAdd<TSum, TWeights, TFour>
        where TForm : IForm<TSum, TWeights, TFloats>
        where TTotal : ITotal<TSum, TFloats>
        where TSum : struct
        where TWeights : struct
        where TFour : struct
        where TFloats : struct
    {
        nint scales = blocks * Block, sums = blocks * (Block + sizeof(float));
        TFloats x0 = default, y0 = default, x1 = default, y1 = default, x2 = default, y2 = default, x3 = default, y3 = default;
        for (int b = 0; b < blocks; b++)
        {
            ref byte block0 = ref Unsafe.Add(ref panels, b * TForm.BlockBytes), block1 = ref Unsafe.Add(ref block0, panel);
            ref byte block2 = ref Unsafe.Add(ref block1, panel), block3 = ref Unsafe.Add(ref block2, panel);
            nint sum = sums + b * sizeof(int);
            var (s0, t0) = (TForm.Start(ref block0, 0, ref row, sum), TForm.Start(ref block0, Half, ref row, sum));
            var (s1, t1) = (TForm.Start(ref block1, 0, ref row, sum), TForm.Start(ref block1, Half, ref row, sum));
            var (s2, t2) = (TForm.Start(ref block2, 0, ref row, sum), TForm.Start(ref block2, Half, ref row, sum));
            var (s3, t3) = (TForm.Start(ref block3, 0, ref row, sum), TForm.Start(ref block3, Half, ref row, sum));
            for (nint at = 0; at < Block; at += 4)
            {
                var four = TAdd.Four(ref row, b * Block + at);
                TForm.Load(ref block0, at, out var v, out var w);
                (s0, t0) = (TAdd.Add(s0, v, four), TAdd.Add(t0, w, four));
                TForm.Load(ref block1, at, out v, out w);
                (s1, t1) = (TAdd.Add(s1, v, four), TAdd.Add(t1, w, four));
                TForm.Load(ref block2, at, out v, out w);
                (s2, t2) = (TAdd.Add(s2, v, four), TAdd.Add(t2, w, four));
                TForm.Load(ref block3, at, out v, out w);
                (s3, t3) = (TAdd.Add(s3, v, four), TAdd.Add(t3, w, four));
            }
            nint scale = scales + b * sizeof(float);
            x0 = TTotal.Add(x0, s0, TForm.Scales(ref block0, 0), ref row, scale);
            y0 = TTotal.Add(y0, t0, TForm.Scales(ref block0, Half), ref row, scale);
            x1 = TTotal.Add(x1, s1, TForm.Scales(ref block1, 0), ref row, scale);
            y1 = TTotal.Add(y1, t1, TForm.Scales(ref block1, Half), ref row, scale);
            x2 = TTotal.Add(x2, s2, TForm.Scales(ref block2, 0), ref row, scale);
            y2 = TTotal.Add(y2, t2, TForm.Scales(ref block2, Half), ref row, scale);
            x3 = TTotal.Add(x3, s3, TForm.Scales(ref block3, 0), ref row, scale);
            y3 = TTotal.Add(y3, t3, TForm.Scales(ref block3, Half), ref row, scale);
        }
        TTotal.Store(x0, ref result, 0);
        TTotal.Store(y0, ref result, Half);
        TTotal.Store(x1, ref result, Lines);
        TTotal.Store(y1, ref result, Lines + Half);
        TTotal.Store(x2, ref result, 2 * Lines);
        TTotal.Store(y2, ref result, 2 * Lines + Half);
        TTotal.Store(x3, ref result, 3 * Lines);
        TTotal.Store(y3, ref result, 3 * Lines + Half);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void One<TAdd, TForm, TTotal, TSum, TWeights, TFour, TFloats>(ref byte row, ref byte panel, int blocks, ref float result)
        where TAdd : IAdd<TSum, TWeights, TFour>
        where TForm : IForm<TSum, TWeights, TFloats>
        where TTotal : ITotal<TSum, TFloats>
        where TSum : struct
        where TWeights : struct
        where TFour : struct
        where TFloats : struct
    {
        nint scales = blocks * Block, sums = blocks * (Block + sizeof(float));
        TFloats x = default, y = default;
        for (int b = 0; b < blocks; b++)
        {
            ref byte block = ref Unsafe.Add(ref panel, b * TForm.BlockBytes);
            nint sum = sums + b * sizeof(int);
            var (s, t) = (TForm.Start(ref block, 0, ref row, sum), TForm.Start(ref block, Half, ref row, sum));
            for (nint at = 0; at < Block; at += 4)
            {
                var four = TAdd.Four(ref row, b * Block + at);
                TForm.Load(ref block, at, out var v, out var w);
                (s, t) = (TAdd.Add(s, v, four), TAdd.Add(t, w, four));
            }
            nint scale = scales + b * sizeof(float);
            x = TTotal.Add(x, s, TForm.Scales(ref block, 0), ref row, scale);
            y = TTotal.Add(y, t, TForm.Scales(ref block, Half), ref row, scale);
        }
        TTotal.Store(x, ref result, 0);
        TTotal.Store(y, ref result, Half);
    }

    // ---- What the loops need of the instructions and of the two forms ----

    /// <summary>Adds up, for 8 lines, four products into each of 8 whole numbers.</summary>
    private interface IAdd<TSum, TWeights, TFour>
    {
        /// <summary>Four numbers of a row, for every line.</summary>
        static abstract TFour Four(ref byte row, nint at);

        static abstract TSum Add(TSum sum, TWeights weights, TFour four);
    }

    /// <summary>How a block of a stored matrix is read.</summary>
    private interface IForm<TSum, TWeights, TFloats>
    {
        static abstract int BlockBytes { get; }

        /// <summary>Numbers at to at + 3 of the first 8 lines, and of the other 8.</summary>
        static abstract void Load(ref byte block, nint at, out TWeights low, out TWeights high);

        /// <summary>What the sums of 8 lines begin with.</summary>
        /// <param name="line">The first of them.</param>
        static abstract TSum Start(ref byte block, nint line, ref byte row, nint sum);

        /// <summary>The scales of 8 lines.</summary>
        static abstract TFloats Scales(ref byte block, nint line);
    }

    /// <summary>The 8 results as floats: to each is added its whole number, times the scale of its line and that of the row.</summary>
    private interface ITotal<TSum, TFloats>
    {
        static abstract TFloats Add(TFloats total, TSum sum, TFloats scales, ref byte row, nint rowScale);
        static abstract void Store(TFloats total, ref float result, nint at);
    }

    private readonly record struct Two<T>(T Low, T High);

    // ---- The forms: 8 bits and 4 bits ----

    private const int Values8 = Lines * sizeof(float), Bytes8 = Values8 + Lines * Block;
    private const int Zeros4 = Lines * sizeof(ushort), Values4 = Zeros4 + Lines, Bytes4 = Values4 + Lines * Block / 2;

    private readonly struct Eight256 : IForm<Vector256<int>, Vector256<byte>, Vector256<float>>
    {
        public static int BlockBytes => Bytes8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Load(ref byte block, nint at, out Vector256<byte> low, out Vector256<byte> high)
        {
            ref byte values = ref Unsafe.Add(ref block, Values8 + at * Lines);
            low = Vector256.LoadUnsafe(ref values);
            high = Vector256.LoadUnsafe(ref values, 32);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> Start(ref byte block, nint line, ref byte row, nint sum) => default;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Scales(ref byte block, nint line)
            => Vector256.LoadUnsafe(ref block, (nuint)line * sizeof(float)).AsSingle();
    }

    /// <summary>
    /// 8 bits for AVX-VNNI, which multiplies unsigned bytes with signed ones: 128 is added to each weight as it is read,
    /// and each sum begins with what that will add too much.
    /// </summary>
    private readonly struct Shifted256 : IForm<Vector256<int>, Vector256<byte>, Vector256<float>>
    {
        public static int BlockBytes => Bytes8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Load(ref byte block, nint at, out Vector256<byte> low, out Vector256<byte> high)
        {
            Eight256.Load(ref block, at, out low, out high);
            low ^= Vector256.Create((byte)128);
            high ^= Vector256.Create((byte)128);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> Start(ref byte block, nint line, ref byte row, nint sum)
            => Vector256.Create(-128 * Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, sum)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Scales(ref byte block, nint line) => Eight256.Scales(ref block, line);
    }

    private readonly struct Four256 : IForm<Vector256<int>, Vector256<byte>, Vector256<float>>
    {
        public static int BlockBytes => Bytes4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Load(ref byte block, nint at, out Vector256<byte> low, out Vector256<byte> high)
        {
            var both = Vector256.LoadUnsafe(ref block, (nuint)(Values4 + at * 8));
            low = both & Vector256.Create((byte)15);
            high = Vector256.ShiftRightLogical(both.AsUInt16(), 4).AsByte() & Vector256.Create((byte)15);
        }

        // The sum of (number - zero) x row is that of number x row, less zero x the sum of the row.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> Start(ref byte block, nint line, ref byte row, nint sum)
        {
            var zeros = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref block, Zeros4 + line))).AsSByte();
            var (low, _) = Vector128.Widen(zeros);
            var (first, second) = Vector128.Widen(low);
            return Vector256.Create(first, second) * Vector256.Create(-Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, sum)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Scales(ref byte block, nint line)
        {
            var halves = Vector128.LoadUnsafe(ref block, (nuint)line * sizeof(ushort)).AsUInt16();
            var (first, second) = Vector128.Widen(halves);
            return Vector256.ShiftLeft(Vector256.Create(first, second), 16).AsSingle();
        }
    }

    private readonly struct Eight128 : IForm<Two<Vector128<int>>, Two<Vector128<byte>>, Two<Vector128<float>>>
    {
        public static int BlockBytes => Bytes8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Load(ref byte block, nint at, out Two<Vector128<byte>> low, out Two<Vector128<byte>> high)
        {
            ref byte values = ref Unsafe.Add(ref block, Values8 + at * Lines);
            low = new(Vector128.LoadUnsafe(ref values), Vector128.LoadUnsafe(ref values, 16));
            high = new(Vector128.LoadUnsafe(ref values, 32), Vector128.LoadUnsafe(ref values, 48));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<int>> Start(ref byte block, nint line, ref byte row, nint sum) => default;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<float>> Scales(ref byte block, nint line)
            => new(
                Vector128.LoadUnsafe(ref block, (nuint)line * sizeof(float)).AsSingle(),
                Vector128.LoadUnsafe(ref block, (nuint)line * sizeof(float) + 16).AsSingle());
    }

    private readonly struct Four128 : IForm<Two<Vector128<int>>, Two<Vector128<byte>>, Two<Vector128<float>>>
    {
        public static int BlockBytes => Bytes4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Load(ref byte block, nint at, out Two<Vector128<byte>> low, out Two<Vector128<byte>> high)
        {
            ref byte values = ref Unsafe.Add(ref block, Values4 + at * 8);
            var (first, second) = (Vector128.LoadUnsafe(ref values), Vector128.LoadUnsafe(ref values, 16));
            var mask = Vector128.Create((byte)15);
            low = new(first & mask, second & mask);
            high = new(
                Vector128.ShiftRightLogical(first.AsUInt16(), 4).AsByte() & mask,
                Vector128.ShiftRightLogical(second.AsUInt16(), 4).AsByte() & mask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<int>> Start(ref byte block, nint line, ref byte row, nint sum)
        {
            var zeros = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref block, Zeros4 + line))).AsSByte();
            var (low, _) = Vector128.Widen(zeros);
            var (first, second) = Vector128.Widen(low);
            var less = Vector128.Create(-Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, sum)));
            return new(first * less, second * less);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<float>> Scales(ref byte block, nint line)
        {
            var halves = Vector128.LoadUnsafe(ref block, (nuint)line * sizeof(ushort)).AsUInt16();
            var (first, second) = Vector128.Widen(halves);
            return new(Vector128.ShiftLeft(first, 16).AsSingle(), Vector128.ShiftLeft(second, 16).AsSingle());
        }
    }

    // ---- The sums ----

    private readonly struct Wide : ITotal<Vector256<int>, Vector256<float>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Add(Vector256<float> total, Vector256<int> sum, Vector256<float> scales, ref byte row, nint rowScale)
            => total + Vector256.ConvertToSingle(sum) * scales
                * Vector256.Create(Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref row, rowScale)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(Vector256<float> total, ref float result, nint at) => total.StoreUnsafe(ref result, (nuint)at);
    }

    private readonly struct Narrow : ITotal<Two<Vector128<int>>, Two<Vector128<float>>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<float>> Add(
            Two<Vector128<float>> total, Two<Vector128<int>> sum, Two<Vector128<float>> scales, ref byte row, nint rowScale)
        {
            var scale = Vector128.Create(Unsafe.ReadUnaligned<float>(ref Unsafe.Add(ref row, rowScale)));
            return new(
                total.Low + Vector128.ConvertToSingle(sum.Low) * scales.Low * scale,
                total.High + Vector128.ConvertToSingle(sum.High) * scales.High * scale);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Store(Two<Vector128<float>> total, ref float result, nint at)
        {
            total.Low.StoreUnsafe(ref result, (nuint)at);
            total.High.StoreUnsafe(ref result, (nuint)at + 4);
        }
    }

    // ---- The instructions ----

    /// <summary>x64 with AVX-VNNI: one instruction, of unsigned weights with signed rows.</summary>
    private readonly struct Vnni : IAdd<Vector256<int>, Vector256<byte>, Vector256<sbyte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<sbyte> Four(ref byte row, nint at)
            => Vector256.Create(Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, at))).AsSByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> Add(Vector256<int> sum, Vector256<byte> weights, Vector256<sbyte> four)
            => System.Runtime.Intrinsics.X86.AvxVnni.MultiplyWideningAndAdd(sum, weights, four);
    }

    // Without VNNI, x64 adds two products into 16 bits, and cuts off what does not fit. With the sign moved to the weight,
    // both sides are at most 127, so a sum of two always fits.
    private readonly struct Pairs256 : IAdd<Vector256<int>, Vector256<byte>, Vector256<sbyte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<sbyte> Four(ref byte row, nint at) => Vnni.Four(ref row, at);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> Add(Vector256<int> sum, Vector256<byte> weights, Vector256<sbyte> four)
        {
            var pairs = System.Runtime.Intrinsics.X86.Avx2.MultiplyAddAdjacent(
                System.Runtime.Intrinsics.X86.Avx2.Abs(four), System.Runtime.Intrinsics.X86.Avx2.Sign(weights.AsSByte(), four));
            return sum + System.Runtime.Intrinsics.X86.Avx2.MultiplyAddAdjacent(pairs, Vector256<short>.One);
        }
    }

    private readonly struct Pairs128 : IAdd<Two<Vector128<int>>, Two<Vector128<byte>>, Vector128<sbyte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<sbyte> Four(ref byte row, nint at)
            => Vector128.Create(Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, at))).AsSByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<int>> Add(Two<Vector128<int>> sum, Two<Vector128<byte>> weights, Vector128<sbyte> four)
        {
            return new(sum.Low + Four32(weights.Low.AsSByte(), four), sum.High + Four32(weights.High.AsSByte(), four));

            static Vector128<int> Four32(Vector128<sbyte> w, Vector128<sbyte> a)
                => Sse2.MultiplyAddAdjacent(
                    System.Runtime.Intrinsics.X86.Ssse3.MultiplyAddAdjacent(
                        System.Runtime.Intrinsics.X86.Ssse3.Abs(a), System.Runtime.Intrinsics.X86.Ssse3.Sign(w, a)),
                    Vector128<short>.One);
        }
    }

    /// <summary>Arm with the dot product instructions.</summary>
    private readonly struct DotProducts : IAdd<Two<Vector128<int>>, Two<Vector128<byte>>, Vector128<sbyte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<sbyte> Four(ref byte row, nint at) => Pairs128.Four(ref row, at);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<int>> Add(Two<Vector128<int>> sum, Two<Vector128<byte>> weights, Vector128<sbyte> four)
            => new(
                System.Runtime.Intrinsics.Arm.Dp.DotProduct(sum.Low, weights.Low.AsSByte(), four),
                System.Runtime.Intrinsics.Arm.Dp.DotProduct(sum.High, weights.High.AsSByte(), four));
    }

    /// <summary>An older Arm: the products in 16 bits, and then added up two by two.</summary>
    private readonly struct Widening : IAdd<Two<Vector128<int>>, Two<Vector128<byte>>, Vector128<sbyte>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<sbyte> Four(ref byte row, nint at) => Pairs128.Four(ref row, at);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Two<Vector128<int>> Add(Two<Vector128<int>> sum, Two<Vector128<byte>> weights, Vector128<sbyte> four)
        {
            return new(sum.Low + Four32(weights.Low.AsSByte(), four), sum.High + Four32(weights.High.AsSByte(), four));

            static Vector128<int> Four32(Vector128<sbyte> w, Vector128<sbyte> a)
            {
                var low = System.Runtime.Intrinsics.Arm.AdvSimd.MultiplyWideningLower(w.GetLower(), a.GetLower());
                var high = System.Runtime.Intrinsics.Arm.AdvSimd.MultiplyWideningUpper(w, a);
                return System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.AddPairwise(
                    System.Runtime.Intrinsics.Arm.AdvSimd.AddPairwiseWidening(low),
                    System.Runtime.Intrinsics.Arm.AdvSimd.AddPairwiseWidening(high));
            }
        }
    }
}
