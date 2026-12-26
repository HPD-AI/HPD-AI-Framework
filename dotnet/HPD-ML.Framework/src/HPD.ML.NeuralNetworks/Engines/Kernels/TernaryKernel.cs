namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

/// <summary>
/// <see cref="Op.ByteMatMul"/> with a ternary matrix, which stays in 2 bits a number. Its columns are laid out in
/// blocks of 16: for each 4 numbers of a row, one byte for each column of the block, with the value plus 1 in 2 bits for
/// each of the 4. A block is made into bytes of 0, 1 and 2 once for all rows that use it, and then multiplied with the
/// rounded rows 64 numbers at a time. All sums are of whole numbers, so it gives the bits of the plain kernel.
/// </summary>
internal sealed class TernaryKernel : IKernel
{
    public string Name => "ternary bytes";

    public bool Accepts(Tensor node, Processor processor) => Ternary.IsProduct(node);

    public int Prepares(Tensor node) => 1;

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new TernaryPlan(node, mostTiles);
}

internal sealed class TernaryPlan : IKernelPlan
{
    private const int Width = 16; // columns of a block
    private const int Header = 64; // the scale, and room so that the blocks start on a boundary
    private const int Together = 8; // rows that go through a block at the same time

    // Below this many multiplications, telling another core costs more than it saves.
    private const long LeastWork = 1_000_000;

    private readonly int _rows, _inner, _columns;
    private readonly int _fours, _blocks, _rowGroups, _parts;

    public TernaryPlan(Tensor node, int mostTiles)
    {
        (_rows, _inner, _columns) = (node.Sizes[0], node.Inputs[0].Sizes[1], node.Sizes[1]);
        _fours = (_inner + 3) / 4;
        _blocks = (_columns + Width - 1) / Width;
        _rowGroups = (_rows + Together - 1) / Together;
        _parts = (int)Math.Clamp((long)_rows * _inner * _columns / LeastWork, 1, Math.Min(mostTiles, (long)_blocks * _rowGroups));
    }

    // Scratch: for each row the step, the sum of its bytes and the bytes; then for each part one block as bytes.
    private long Rounded => (long)_rows * (2 * sizeof(int) + _fours * 4);
    private long Spread => (long)_fours * Width * 4;

    public KernelSizes Sizes => new(Header + (long)_blocks * _fours * Width, Rounded + _parts * (Spread + Cores.Apart * sizeof(float)), _parts);

    public void Prepare(StoredWeight weight, Span<byte> prepared)
    {
        prepared[..Header].Clear();
        MemoryMarshal.Write(prepared, weight.Scales.Span[0]);
        var from = weight.Values.Span;
        var blocks = prepared[Header..];
        blocks.Fill(0b01_01_01_01); // zeros where the matrix has no number
        for (int b = 0; b < _blocks; b++)
        for (int k = 0; k < _inner; k++)
        for (int j = 0; j < Math.Min(Width, _columns - b * Width); j++)
        {
            ref byte into = ref blocks[(b * _fours + k / 4) * Width + j];
            into = (byte)(into & ~(3 << (k % 4 * 2)) | (Ternary.At(from, k * _columns + b * Width + j) + 1) << (k % 4 * 2));
        }
    }

    /// <summary>Rounds the rows to bytes.</summary>
    public void Setup(in KernelCall call)
    {
        var scratch = MemoryMarshal.AsBytes(call.Scratch.AsSpan());
        var factors = MemoryMarshal.Cast<byte, float>(scratch[..(_rows * sizeof(float))]);
        var sums = MemoryMarshal.Cast<byte, int>(scratch.Slice(_rows * sizeof(float), _rows * sizeof(int)));
        var bytes = MemoryMarshal.Cast<byte, sbyte>(scratch.Slice(_rows * 2 * sizeof(int), _rows * _fours * 4));
        for (int r = 0; r < _rows; r++)
        {
            ReadOnlySpan<float> row = call.A.Floats.AsSpan(r * _inner, _inner);
            var into = bytes.Slice(r * _fours * 4, _fours * 4);
            float largest = Largest(row);
            if (!float.IsFinite(largest))
            {
                into.Clear();
                (factors[r], sums[r]) = (float.NaN, 0);
                continue;
            }
            float step = Ternary.Step(largest);
            (factors[r], sums[r]) = (step, ToBytes(row, 1 / step, into));
        }
    }

    /// <summary>The largest size of the numbers, or one that is not finite if any of them is not.</summary>
    private static float Largest(ReadOnlySpan<float> row)
    {
        // Without its sign, a NaN is above an infinity, and that is above every number.
        var bits = MemoryMarshal.Cast<float, uint>(row);
        int at = 0, n = Vector<uint>.Count;
        Vector<uint> most = default, size = new(int.MaxValue);
        for (; at <= bits.Length - n; at += n)
            most = Vector.Max(most, new Vector<uint>(bits[at..]) & size);
        uint largest = 0;
        for (int i = 0; i < n; i++)
            largest = Math.Max(largest, most[i]);
        for (; at < bits.Length; at++)
            largest = Math.Max(largest, bits[at] & int.MaxValue);
        return BitConverter.UInt32BitsToSingle(largest);
    }

    /// <summary>Multiplies each number and rounds it, as far as -127 and 127. Gives the sum of the bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ToBytes(ReadOnlySpan<float> row, float factor, Span<sbyte> bytes)
    {
        int at = 0, sum = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<int> sums = default;
            for (; at <= row.Length - 16; at += 16)
            {
                // It rounds as MathF.Round does: to the nearest, and of two as near to the even one.
                var x = Vector512.Create<float>(row.Slice(at, 16)) * factor;
                var rounded = Avx512F.ConvertToVector512Int32(
                    Vector512.Min(Vector512.Max(x, Vector512.Create(-127f)), Vector512.Create(127f)));
                sums += rounded;
                Avx512F.ConvertToVector128SByte(rounded).CopyTo(bytes[at..]);
            }
            sum = Vector512.Sum(sums);
        }
        for (; at < row.Length; at++)
        {
            int rounded = (int)Math.Clamp(MathF.Round(row[at] * factor), -127, 127);
            bytes[at] = (sbyte)rounded;
            sum += rounded;
        }
        bytes[row.Length..].Clear();
        return sum;
    }

    public void Run(in KernelCall call, int part)
    {
        long items = (long)_blocks * _rowGroups;
        int first = (int)(items * part / _parts), end = (int)(items * (part + 1) / _parts);
        var scratch = MemoryMarshal.AsBytes(call.Scratch.AsSpan());
        var steps = MemoryMarshal.Cast<byte, float>(scratch[..(_rows * sizeof(float))]);
        var sums = MemoryMarshal.Cast<byte, int>(scratch.Slice(_rows * sizeof(float), _rows * sizeof(int)));
        var bytes = MemoryMarshal.Cast<byte, int>(scratch.Slice(_rows * 2 * sizeof(int), _rows * _fours * 4));
        var spread = scratch.Slice((int)(Rounded + part * (Spread + Cores.Apart * sizeof(float))), (int)Spread);
        float scale = MemoryMarshal.Read<float>(call.Prepared.Span);
        var prepared = call.Prepared.Span[Header..];

        Span<int> totals = stackalloc int[Together * Width];
        Span<float> line = stackalloc float[Width];
        for (int item = first; item < end;)
        {
            int block = item / _rowGroups, group = item % _rowGroups, groups = Math.Min(end - item, _rowGroups - group);
            SpreadOut(prepared.Slice(block * _fours * Width, _fours * Width), spread);
            int count = Math.Min(Width, _columns - block * Width);
            for (int row = group * Together, last = Math.Min(_rows, (group + groups) * Together); row < last;)
            {
                int together = last - row >= Together ? Together : last - row >= 4 ? 4 : 1;
                Multiply(spread, bytes.Slice(row * _fours, together * _fours), together, totals);
                for (int r = 0; r < together; r++, row++)
                {
                    var sum = Vector256.Create(sums[row]);
                    var step = Vector256.Create(steps[row]);
                    var first8 = Vector256.ConvertToSingle(Vector256.Create<int>(totals.Slice(r * Width, 8)) - sum) * step * scale;
                    var second8 = Vector256.ConvertToSingle(Vector256.Create<int>(totals.Slice(r * Width + 8, 8)) - sum) * step * scale;
                    var output = call.Output.Floats.AsSpan(row * _columns + block * Width, count);
                    if (count == Width)
                    {
                        first8.CopyTo(output);
                        second8.CopyTo(output[8..]);
                    }
                    else
                    {
                        first8.CopyTo(line);
                        second8.CopyTo(line[8..]);
                        line[..count].CopyTo(output);
                    }
                }
            }
            item += groups;
        }
    }

    /// <summary>The bytes of 2-bit values of a block, each value in a byte of its own.</summary>
    private static void SpreadOut(ReadOnlySpan<byte> packed, Span<byte> spread)
    {
        ref byte from = ref MemoryMarshal.GetReference(packed);
        ref byte to = ref MemoryMarshal.GetReference(spread[..(packed.Length * 4)]);
        // Each packed byte becomes a number of 32 bits, whose 4 bytes each take 2 of its bits.
        if (Vector512.IsHardwareAccelerated)
            for (int at = 0; at < packed.Length; at += Width)
            {
                var v = Avx512F.ConvertToVector512Int32(Vector128.LoadUnsafe(ref from, (nuint)at)).AsUInt32();
                v |= v << 12;
                v |= v << 6;
                (v & Vector512.Create(0x03030303u)).AsByte().StoreUnsafe(ref to, (nuint)at * 4);
            }
        else if (Avx2.IsSupported)
            for (int at = 0; at < packed.Length; at += 8)
            {
                var eight = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref from, at))).AsByte();
                var v = Avx2.ConvertToVector256Int32(eight).AsUInt32();
                v |= v << 12;
                v |= v << 6;
                (v & Vector256.Create(0x03030303u)).AsByte().StoreUnsafe(ref to, (nuint)at * 4);
            }
        else
            for (int at = 0; at < packed.Length; at += 4)
            {
                var v = Vector128.Create(
                    (uint)Unsafe.Add(ref from, at), Unsafe.Add(ref from, at + 1), Unsafe.Add(ref from, at + 2), Unsafe.Add(ref from, at + 3));
                v |= v << 12;
                v |= v << 6;
                (v & Vector128.Create(0x03030303u)).AsByte().StoreUnsafe(ref to, (nuint)at * 4);
            }
    }

    /// <summary>For each of these rows and each column of the block, the sum of the row's bytes times the values plus 1.</summary>
    private void Multiply(ReadOnlySpan<byte> spread, ReadOnlySpan<int> rows, int count, Span<int> totals)
    {
        // The loops below do not check anything, so this does.
        spread = spread[..(_fours * Width * 4)];
        rows = rows[..(count * _fours)];
        totals = totals[..(count * Width)];
        ref byte u = ref MemoryMarshal.GetReference(spread);
        ref int q = ref MemoryMarshal.GetReference(rows);
        ref int o = ref MemoryMarshal.GetReference(totals);
        if (Vector512.IsHardwareAccelerated)
        {
            if (count != Together)
                for (int r = 0; r < count; r++)
                    One(ref u, ref Unsafe.Add(ref q, r * _fours), _fours, ref Unsafe.Add(ref o, r * Width));
            else if (Has512)
                Eight(ref u, ref q, _fours, ref o);
            else
                EightInSteps(ref u, ref q, _fours, ref o);
            return;
        }
        int done = 0;
        if (Avx2.IsSupported)
            for (; done <= count - 4; done += 4)
                FourNarrow(ref u, ref Unsafe.Add(ref q, done * _fours), _fours, ref Unsafe.Add(ref o, done * Width));
        for (; done < count; done++)
            OneNarrow(ref u, ref Unsafe.Add(ref q, done * _fours), _fours, ref Unsafe.Add(ref o, done * Width));
    }

    /// <summary>Whether one instruction adds the products of 64 pairs of bytes to 16 sums.</summary>
    private static bool Has512
#if NET11_0_OR_GREATER
        => AvxVnni.V512.IsSupported;
#else
        => false;
#endif

    /// <summary>
    /// To each of 16 sums, the products of 4 values, from 0 to 2, and 4 bytes of a row. Two such products are at most
    /// 508, so the steps in 16 bits of a processor without the one instruction cut nothing off.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<int> Add(Vector512<int> sums, Vector512<byte> values, Vector512<sbyte> row)
    {
#if NET11_0_OR_GREATER
        if (AvxVnni.V512.IsSupported)
            return AvxVnni.V512.MultiplyWideningAndAdd(sums, values, row);
#endif
        return sums + Avx512BW.MultiplyAddAdjacent(Avx512BW.MultiplyAddAdjacent(values, row), Vector512.Create((short)1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Add(Vector256<int> sums, Vector256<byte> values, Vector256<sbyte> row)
        => AvxVnni.IsSupported
            ? AvxVnni.MultiplyWideningAndAdd(sums, values, row)
            : sums + Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(values, row), Vector256.Create((short)1));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Eight(ref byte u, ref int q, int fours, ref int o)
    {
        Vector512<int> a0 = default, a1 = default, a2 = default, a3 = default, a4 = default, a5 = default, a6 = default, a7 = default;
        ref int q1 = ref Unsafe.Add(ref q, fours), q2 = ref Unsafe.Add(ref q1, fours), q3 = ref Unsafe.Add(ref q2, fours);
        ref int q4 = ref Unsafe.Add(ref q3, fours), q5 = ref Unsafe.Add(ref q4, fours), q6 = ref Unsafe.Add(ref q5, fours), q7 = ref Unsafe.Add(ref q6, fours);
        for (int k = 0; k < fours; k++)
        {
            var x = Vector512.LoadUnsafe(ref u, (nuint)k * 64);
            a0 = Add(a0, x, Vector512.Create(Unsafe.Add(ref q, k)).AsSByte());
            a1 = Add(a1, x, Vector512.Create(Unsafe.Add(ref q1, k)).AsSByte());
            a2 = Add(a2, x, Vector512.Create(Unsafe.Add(ref q2, k)).AsSByte());
            a3 = Add(a3, x, Vector512.Create(Unsafe.Add(ref q3, k)).AsSByte());
            a4 = Add(a4, x, Vector512.Create(Unsafe.Add(ref q4, k)).AsSByte());
            a5 = Add(a5, x, Vector512.Create(Unsafe.Add(ref q5, k)).AsSByte());
            a6 = Add(a6, x, Vector512.Create(Unsafe.Add(ref q6, k)).AsSByte());
            a7 = Add(a7, x, Vector512.Create(Unsafe.Add(ref q7, k)).AsSByte());
        }
        a0.StoreUnsafe(ref o);
        a1.StoreUnsafe(ref o, 16);
        a2.StoreUnsafe(ref o, 32);
        a3.StoreUnsafe(ref o, 48);
        a4.StoreUnsafe(ref o, 64);
        a5.StoreUnsafe(ref o, 80);
        a6.StoreUnsafe(ref o, 96);
        a7.StoreUnsafe(ref o, 112);
    }

    /// <summary>
    /// The same without the one instruction: the products are added up in 16 bits first, for as many groups as cannot
    /// overflow them, so that most steps take two instructions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EightInSteps(ref byte u, ref int q, int fours, ref int o)
    {
        const int most = short.MaxValue / (2 * 2 * 127);
        Vector512<int> a0 = default, a1 = default, a2 = default, a3 = default, a4 = default, a5 = default, a6 = default, a7 = default;
        ref int q1 = ref Unsafe.Add(ref q, fours), q2 = ref Unsafe.Add(ref q1, fours), q3 = ref Unsafe.Add(ref q2, fours);
        ref int q4 = ref Unsafe.Add(ref q3, fours), q5 = ref Unsafe.Add(ref q4, fours), q6 = ref Unsafe.Add(ref q5, fours), q7 = ref Unsafe.Add(ref q6, fours);
        var ones = Vector512.Create((short)1);
        for (int k = 0; k < fours;)
        {
            Vector512<short> b0 = default, b1 = default, b2 = default, b3 = default, b4 = default, b5 = default, b6 = default, b7 = default;
            for (int end = Math.Min(fours, k + most); k < end; k++)
            {
                var x = Vector512.LoadUnsafe(ref u, (nuint)k * 64);
                b0 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q, k)).AsSByte());
                b1 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q1, k)).AsSByte());
                b2 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q2, k)).AsSByte());
                b3 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q3, k)).AsSByte());
                b4 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q4, k)).AsSByte());
                b5 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q5, k)).AsSByte());
                b6 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q6, k)).AsSByte());
                b7 += Avx512BW.MultiplyAddAdjacent(x, Vector512.Create(Unsafe.Add(ref q7, k)).AsSByte());
            }
            a0 += Avx512BW.MultiplyAddAdjacent(b0, ones);
            a1 += Avx512BW.MultiplyAddAdjacent(b1, ones);
            a2 += Avx512BW.MultiplyAddAdjacent(b2, ones);
            a3 += Avx512BW.MultiplyAddAdjacent(b3, ones);
            a4 += Avx512BW.MultiplyAddAdjacent(b4, ones);
            a5 += Avx512BW.MultiplyAddAdjacent(b5, ones);
            a6 += Avx512BW.MultiplyAddAdjacent(b6, ones);
            a7 += Avx512BW.MultiplyAddAdjacent(b7, ones);
        }
        a0.StoreUnsafe(ref o);
        a1.StoreUnsafe(ref o, 16);
        a2.StoreUnsafe(ref o, 32);
        a3.StoreUnsafe(ref o, 48);
        a4.StoreUnsafe(ref o, 64);
        a5.StoreUnsafe(ref o, 80);
        a6.StoreUnsafe(ref o, 96);
        a7.StoreUnsafe(ref o, 112);
    }

    /// <summary>Four rows with vectors of 32 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FourNarrow(ref byte u, ref int q, int fours, ref int o)
    {
        Vector256<int> a0 = default, a1 = default, a2 = default, a3 = default, b0 = default, b1 = default, b2 = default, b3 = default;
        ref int q1 = ref Unsafe.Add(ref q, fours), q2 = ref Unsafe.Add(ref q1, fours), q3 = ref Unsafe.Add(ref q2, fours);
        for (int k = 0; k < fours; k++)
        {
            var x = Vector256.LoadUnsafe(ref u, (nuint)k * 64);
            var y = Vector256.LoadUnsafe(ref u, (nuint)k * 64 + 32);
            var w = Vector256.Create(Unsafe.Add(ref q, k)).AsSByte();
            a0 = Add(a0, x, w);
            b0 = Add(b0, y, w);
            w = Vector256.Create(Unsafe.Add(ref q1, k)).AsSByte();
            a1 = Add(a1, x, w);
            b1 = Add(b1, y, w);
            w = Vector256.Create(Unsafe.Add(ref q2, k)).AsSByte();
            a2 = Add(a2, x, w);
            b2 = Add(b2, y, w);
            w = Vector256.Create(Unsafe.Add(ref q3, k)).AsSByte();
            a3 = Add(a3, x, w);
            b3 = Add(b3, y, w);
        }
        a0.StoreUnsafe(ref o);
        b0.StoreUnsafe(ref o, 8);
        a1.StoreUnsafe(ref o, 16);
        b1.StoreUnsafe(ref o, 24);
        a2.StoreUnsafe(ref o, 32);
        b2.StoreUnsafe(ref o, 40);
        a3.StoreUnsafe(ref o, 48);
        b3.StoreUnsafe(ref o, 56);
    }

    // Several sums at once, because an addition has to wait for the one before it.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void One(ref byte u, ref int q, int fours, ref int o)
    {
        Vector512<int> a0 = default, a1 = default, a2 = default, a3 = default;
        int k = 0;
        for (; k <= fours - 4; k += 4)
        {
            a0 = Add(a0, Vector512.LoadUnsafe(ref u, (nuint)k * 64), Vector512.Create(Unsafe.Add(ref q, k)).AsSByte());
            a1 = Add(a1, Vector512.LoadUnsafe(ref u, (nuint)(k + 1) * 64), Vector512.Create(Unsafe.Add(ref q, k + 1)).AsSByte());
            a2 = Add(a2, Vector512.LoadUnsafe(ref u, (nuint)(k + 2) * 64), Vector512.Create(Unsafe.Add(ref q, k + 2)).AsSByte());
            a3 = Add(a3, Vector512.LoadUnsafe(ref u, (nuint)(k + 3) * 64), Vector512.Create(Unsafe.Add(ref q, k + 3)).AsSByte());
        }
        for (; k < fours; k++)
            a0 = Add(a0, Vector512.LoadUnsafe(ref u, (nuint)k * 64), Vector512.Create(Unsafe.Add(ref q, k)).AsSByte());
        (a0 + a1 + (a2 + a3)).StoreUnsafe(ref o);
    }

    /// <summary>One row, with vectors of 32 bytes or 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void OneNarrow(ref byte u, ref int q, int fours, ref int o)
    {
        if (Avx2.IsSupported)
        {
            Vector256<int> a0 = default, a1 = default, a2 = default, a3 = default;
            int k = 0;
            for (; k <= fours - 2; k += 2)
            {
                var x = Vector256.Create(Unsafe.Add(ref q, k)).AsSByte();
                var y = Vector256.Create(Unsafe.Add(ref q, k + 1)).AsSByte();
                a0 = Add(a0, Vector256.LoadUnsafe(ref u, (nuint)k * 64), x);
                a1 = Add(a1, Vector256.LoadUnsafe(ref u, (nuint)k * 64 + 32), x);
                a2 = Add(a2, Vector256.LoadUnsafe(ref u, (nuint)k * 64 + 64), y);
                a3 = Add(a3, Vector256.LoadUnsafe(ref u, (nuint)k * 64 + 96), y);
            }
            if (k < fours)
            {
                var x = Vector256.Create(Unsafe.Add(ref q, k)).AsSByte();
                a0 = Add(a0, Vector256.LoadUnsafe(ref u, (nuint)k * 64), x);
                a1 = Add(a1, Vector256.LoadUnsafe(ref u, (nuint)k * 64 + 32), x);
            }
            (a0 + a2).StoreUnsafe(ref o);
            (a1 + a3).StoreUnsafe(ref o, 8);
            return;
        }

        Vector128<int> a = default, b = default, c = default, d = default;
        for (int k = 0; k < fours; k++)
        {
            var (row, _) = Vector128.Widen(Vector128.Create(Unsafe.Add(ref q, k)).AsSByte());
            // 16 bytes are the values of 4 columns, 4 of each. A column's sum is that of its 4 products with the row.
            Four(Vector128.LoadUnsafe(ref u, (nuint)k * 64), row, ref a);
            Four(Vector128.LoadUnsafe(ref u, (nuint)k * 64 + 16), row, ref b);
            Four(Vector128.LoadUnsafe(ref u, (nuint)k * 64 + 32), row, ref c);
            Four(Vector128.LoadUnsafe(ref u, (nuint)k * 64 + 48), row, ref d);
        }
        a.StoreUnsafe(ref o);
        b.StoreUnsafe(ref o, 4);
        c.StoreUnsafe(ref o, 8);
        d.StoreUnsafe(ref o, 12);

        static void Four(Vector128<byte> values, Vector128<short> row, ref Vector128<int> sums)
        {
            var (low, high) = Vector128.Widen(values);
            var (first, second) = Vector128.Widen(low.AsInt16() * row);
            var (third, fourth) = Vector128.Widen(high.AsInt16() * row);
            sums += Vector128.Create(Vector128.Sum(first), Vector128.Sum(second), Vector128.Sum(third), Vector128.Sum(fourth));
        }
    }
}
