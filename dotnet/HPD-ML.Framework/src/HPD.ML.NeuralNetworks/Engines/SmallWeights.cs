namespace HPD.ML.NeuralNetworks;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>
/// The stored form of a matrix in 8 or 4 bits (<see cref="ElementType.Int8"/>, <see cref="ElementType.Int4"/>). It is what
/// a network holds, what a file holds and what the kernels of the built-in engine read, so nothing is copied or laid out
/// again. <see cref="Op.Widen"/> gives the floats that it stands for.
/// </summary>
/// <remarks>
/// A matrix is cut into lines: its columns, or its rows if it is read as a table (the leaf of such a weight has the
/// argument 1). 16 lines that are next to each other make a panel, and each panel is cut along the lines into blocks of 32
/// numbers. A block holds, for 4 numbers at a time, those of all 16 lines together.
/// <para>
/// In 8 bits a block is 16 float scales and 8 x 64 signed bytes, and a number is its byte times the scale of its line.
/// </para>
/// <para>
/// In 4 bits a block is 16 scales in bfloat16, 16 signed zero points and 8 x 32 bytes, and a number is (its 4 bits - the
/// zero point) x the scale. In the 32 bytes of 4 numbers, byte line x 4 + i holds number i of that line in its low half,
/// and of the line 8 further in its high half.
/// </para>
/// </remarks>
internal static class SmallWeights
{
    public const int Block = 32, Lines = 16;

    private const int ScaleBytes8 = Lines * sizeof(float), ScaleBytes4 = Lines * sizeof(ushort), ZeroBytes = Lines;

    public static bool Is(ElementType type) => type is ElementType.Int8 or ElementType.Int4;

    public static int BlockBytes(ElementType type)
        => type == ElementType.Int8 ? ScaleBytes8 + Lines * Block : ScaleBytes4 + ZeroBytes + Lines * Block / 2;

    /// <summary>Where the numbers start in a block.</summary>
    public static int Values(ElementType type) => type == ElementType.Int8 ? ScaleBytes8 : ScaleBytes4 + ZeroBytes;

    /// <summary>Whether the lines of this matrix are its rows.</summary>
    public static bool ByRows(Tensor weight) => weight.Args is [1];

    private static (int Lines, int Inner) Shape(Tensor weight)
        => ByRows(weight) ? (weight.Sizes[0], weight.Sizes[1]) : (weight.Sizes[1], weight.Sizes[0]);

    public static int Blocks(int inner) => (inner + Block - 1) / Block;

    public static int Panels(int lines) => (lines + Lines - 1) / Lines;

    /// <summary>How many bytes a matrix of this shape takes.</summary>
    public static int Bytes(Tensor weight)
    {
        var (lines, inner) = Shape(weight);
        return checked(Panels(lines) * Blocks(inner) * BlockBytes(weight.Type));
    }

    /// <summary>Rounds a matrix into its stored form.</summary>
    /// <param name="numbers">Row after row.</param>
    /// <param name="weight">The leaf that stands for the result: its sizes, type and direction.</param>
    public static StoredWeight Pack(float[] numbers, Tensor weight)
    {
        var (lines, inner) = Shape(weight);
        // How far apart the numbers of a line are, and the lines.
        var (apart, next) = ByRows(weight) ? (1, inner) : (lines, 1);
        var type = weight.Type;
        int blocks = Blocks(inner), size = BlockBytes(type);
        var bytes = Weights.Aligned(Bytes(weight));
        var failed = Cores.ForEach(Panels(lines), panel =>
        {
            Span<float> line = stackalloc float[Block];
            Span<sbyte> rounded = stackalloc sbyte[Block];
            for (int b = 0; b < blocks; b++)
            {
                var block = bytes.Span.Slice((panel * blocks + b) * size, size);
                block.Clear();
                int from = b * Block, count = Math.Min(Block, inner - from);
                for (int j = 0, l = panel * Lines; j < Lines && l < lines; j++, l++)
                {
                    line.Clear();
                    for (int k = 0; k < count; k++)
                        line[k] = numbers[(from + k) * apart + l * next];
                    if (type == ElementType.Int8)
                    {
                        MemoryMarshal.Cast<byte, float>(block)[j] = Int8Products.Round(line, rounded);
                        for (int i = 0; i < Block; i++)
                            block[ScaleBytes8 + At8(j, i)] = (byte)rounded[i];
                    }
                    else
                        Pack4(line, count, block, j);
                }
            }
        });
        return failed is { } error ? throw error.Error : new(type, bytes, default);
    }

    /// <summary>Where number i of line j is, from the start of the numbers of a block of 8 bits.</summary>
    private static int At8(int j, int i) => i / 4 * Lines * 4 + j * 4 + i % 4;

    // The scale and zero point that lose the least, weighted towards the larger numbers, which matter more in a product.
    private static void Pack4(ReadOnlySpan<float> line, int count, Span<byte> block, int j)
    {
        double least = 0, most = 0, total = 0;
        bool finite = true;
        for (int i = 0; i < count; i++)
        {
            float x = line[i];
            finite &= float.IsFinite(x);
            least = i == 0 ? x : Math.Min(least, x);
            most = i == 0 ? x : Math.Max(most, x);
            total += (double)x * x;
        }
        double largest = Math.Max(-least, most), rms = Math.Sqrt(total / count);

        Span<float> best = stackalloc float[Block];
        best.Clear();
        ushort scale = 0;
        int zero = 0;
        if (!finite)
            scale = 0x7FC0; // NaN, which every product with this line then is
        else if (most == least && largest >= 1e-30)
        {
            scale = Brain((float)most);
            best[..count].Fill(1);
        }
        else if (largest >= 1e-30)
            Fit(line, count, least, most, (float)rms, best, ref scale, ref zero);

        MemoryMarshal.Cast<byte, ushort>(block)[j] = scale;
        block[ScaleBytes4 + j] = (byte)(sbyte)zero;
        for (int i = 0; i < Block; i++)
            block[ScaleBytes4 + ZeroBytes + i / 4 * 32 + j % 8 * 4 + i % 4] |= (byte)((int)best[i] << (j / 8 * 4));
    }

    // Four numbers at a time, and added up in one order, so that it is fast and the same on every processor.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Fit(
        ReadOnlySpan<float> line, int count, double least, double most, float rms, Span<float> best, ref ushort scale, ref int zero)
    {
        const int Fours = Block / 4;
        Span<Vector128<float>> x = stackalloc Vector128<float>[Fours], w = stackalloc Vector128<float>[Fours];
        Span<Vector128<float>> q = stackalloc Vector128<float>[Fours], kept = stackalloc Vector128<float>[Fours];
        Span<float> weights = stackalloc float[Block];
        weights.Clear();
        for (int i = 0; i < count; i++)
            weights[i] = rms + Math.Abs(line[i]);
        for (int i = 0; i < Fours; i++)
            (x[i], w[i]) = (Vector128.Create(line.Slice(i * 4, 4)), Vector128.Create((ReadOnlySpan<float>)weights.Slice(i * 4, 4)));

        double largest = Math.Max(-least, most), error = double.MaxValue;
        for (int step = 0; step < 9; step++)
        {
            // A range a little narrower than all of it often fits the rest better. The zero point stays in a byte.
            double s = Math.Max((most - least) * (1 - 0.03 * step) / 15, largest / 112);
            var inverse = Vector128.Create((float)(1 / s));
            int middle = (int)Math.Round(7.5 - (most + least) / 2 / s);
            for (int z = Math.Max(middle - 1, -128); z <= Math.Min(middle + 1, 127); z++)
            {
                var at = Vector128.Create((float)z);
                var (up, down) = (Vector128<float>.Zero, Vector128<float>.Zero);
                for (int i = 0; i < Fours; i++)
                {
                    q[i] = Vector128.Min(Vector128.Max(Vector128.Round(x[i] * inverse) + at, Vector128<float>.Zero), Vector128.Create(15f));
                    var d = q[i] - at;
                    up += w[i] * x[i] * d;
                    down += w[i] * d * d;
                }
                float below = Total(down);
                ushort fitted = Brain(below > 0 ? Total(up) / below : 0);
                var f = Vector128.Create(FromBrain(fitted));
                var off = Vector128<float>.Zero;
                for (int i = 0; i < Fours; i++)
                {
                    var away = x[i] - f * (q[i] - at);
                    off += w[i] * away * away;
                }
                float now = Total(off);
                if (now < error)
                {
                    (error, scale, zero) = (now, fitted, z);
                    q.CopyTo(kept);
                }
            }
        }
        for (int i = 0; i < Fours; i++)
            kept[i].CopyTo(best[(i * 4)..]);

        static float Total(Vector128<float> v) => v[0] + v[1] + (v[2] + v[3]);
    }

    /// <summary>To the nearest bfloat16, which is the upper half of a float.</summary>
    private static ushort Brain(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        uint half = (bits + 0x7FFF + ((bits >> 16) & 1)) >> 16;
        // Not up to infinity from a number that is finite.
        return (ushort)((half & 0x7F80) == 0x7F80 ? half - 1 : half);
    }

    private static float FromBrain(ushort half) => BitConverter.UInt32BitsToSingle((uint)half << 16);

    /// <summary>One line as floats.</summary>
    public static void Line(Tensor weight, ReadOnlySpan<byte> stored, int line, Span<float> result)
    {
        var (_, inner) = Shape(weight);
        var type = weight.Type;
        int blocks = Blocks(inner), size = BlockBytes(type), panel = line / Lines, j = line % Lines;
        for (int b = 0; b < blocks; b++)
        {
            var block = stored.Slice((panel * blocks + b) * size, size);
            int from = b * Block, count = Math.Min(Block, inner - from);
            if (type == ElementType.Int8)
            {
                float scale = MemoryMarshal.Cast<byte, float>(block)[j];
                for (int i = 0; i < count; i++)
                    result[from + i] = (sbyte)block[ScaleBytes8 + At8(j, i)] * scale;
            }
            else
            {
                float scale = FromBrain(MemoryMarshal.Cast<byte, ushort>(block)[j]);
                int zero = (sbyte)block[ScaleBytes4 + j];
                for (int i = 0; i < count; i++)
                    result[from + i] = (((block[ScaleBytes4 + ZeroBytes + i / 4 * 32 + j % 8 * 4 + i % 4] >> (j / 8 * 4)) & 15) - zero) * scale;
            }
        }
    }

    /// <summary>The whole matrix as floats, row after row.</summary>
    public static void Expand(Tensor weight, ReadOnlySpan<byte> stored, Span<float> result)
    {
        var (lines, inner) = Shape(weight);
        bool rows = ByRows(weight);
        var line = rows ? [] : new float[inner];
        for (int l = 0; l < lines; l++)
            if (rows)
                Line(weight, stored, l, result.Slice(l * inner, inner));
            else
            {
                Line(weight, stored, l, line);
                for (int i = 0; i < inner; i++)
                    result[i * lines + l] = line[i];
            }
    }

    public static float[] Expand(Tensor weight, StoredWeight stored)
    {
        var result = new float[weight.Length];
        Expand(weight, stored.Values.Span, result);
        return result;
    }
}
