namespace HPD.ML.NeuralNetworks;

// Functions that are made of other operations, so every engine has them and gives the same numbers.
public sealed partial class Tensor
{
    /// <summary>The sine of each number.</summary>
    public static Tensor Sin(Tensor x) => Each(Op.Sin, x);

    /// <summary>
    /// Each number to the power of its partner. A negative number has a result only for a whole power. The gradient for
    /// the power is 0 where the number is not above 0.
    /// </summary>
    public static Tensor Pow(Tensor x, Tensor power) => Pair(Op.Power, x, power);

    /// <summary>Each number times itself.</summary>
    public static Tensor Square(Tensor x) => x * x;

    /// <summary>1 / Sqrt(x).</summary>
    public static Tensor ReciprocalSqrt(Tensor x) => (Tensor)1f / Sqrt(x);

    /// <summary>Each number without its sign. NaN stays NaN.</summary>
    public static Tensor Abs(Tensor x) => Relu(x) + Relu(-x);

    /// <summary>1 where a number is above 0, -1 where it is below, and the number itself where it is 0 or NaN.</summary>
    public static Tensor Sign(Tensor x) => Where(x, 1f, Where(-x, -1f, x));

    /// <summary>The largest whole number that is not above each number. It has no gradient.</summary>
    public static Tensor Floor(Tensor x)
    {
        var near = RoundToWhole(x);
        return near - (near > x);
    }

    /// <summary>The smallest whole number that is not below each number. It has no gradient.</summary>
    public static Tensor Ceiling(Tensor x) => -Floor(-x);

    /// <summary>1 where a number equals its partner and 0 elsewhere. NaN equals nothing.</summary>
    public static Tensor Equal(Tensor a, Tensor b) => Pair(Op.IsEqual, a, b);

    /// <summary>1 where they differ and 0 elsewhere. NaN differs from everything.</summary>
    public static Tensor NotEqual(Tensor a, Tensor b) => 1f - Equal(a, b);

    /// <summary>1 where a is above b or equals it.</summary>
    public static Tensor GreaterOrEqual(Tensor a, Tensor b) => Where(a > b, 1f, Equal(a, b));

    /// <summary>1 where a is below b or equals it.</summary>
    public static Tensor LessOrEqual(Tensor a, Tensor b) => GreaterOrEqual(b, a);

    // As for Where, a condition holds where a number is above 0.

    /// <summary>1 where both are above 0, and 0 elsewhere.</summary>
    public static Tensor And(Tensor a, Tensor b) => (a > 0f) * (b > 0f);

    /// <summary>1 where one of them is above 0, and 0 elsewhere.</summary>
    public static Tensor Or(Tensor a, Tensor b) => Where(a, 1f, b > 0f);

    /// <summary>1 where the number is not above 0, and 0 elsewhere.</summary>
    public static Tensor Not(Tensor x) => 1f - (x > 0f);

    /// <summary>The smaller of each number and its partner. NaN stays NaN.</summary>
    public static Tensor Minimum(Tensor a, Tensor b) => Where(Equal(a, a), Where(a < b, a, b), a);

    /// <summary>The larger of each number and its partner. NaN stays NaN.</summary>
    public static Tensor Maximum(Tensor a, Tensor b) => Where(Equal(a, a), Where(a > b, a, b), a);

    /// <summary>The smallest over the given axes, or over everything. The axes stay, with size 1.</summary>
    public static Tensor Min(Tensor x, params int[] axes) => -Max(-x, axes);

    /// <summary>The average squared distance from the average, over the given axes. The axes stay, with size 1.</summary>
    public static Tensor Variance(Tensor x, params int[] axes) => Mean(Square(x - Mean(x, axes)), axes);

    /// <summary>The square root of the sum of the squares, over the given axes. The axes stay, with size 1.</summary>
    public static Tensor Norm(Tensor x, params int[] axes) => Sqrt(Sum(x * x, axes));

    /// <summary>Log(Sum(Exp(x))) without numbers that are too large for Exp. The axes stay, with size 1.</summary>
    public static Tensor LogSumExp(Tensor x, params int[] axes)
    {
        var top = Max(x, axes);
        return top + Log(Sum(Exp(x - top), axes));
    }

    /// <summary>
    /// A smooth <see cref="Relu"/> that transformers use, as x * 0.5 * (1 + Tanh(...)): the usual close form of it.
    /// </summary>
    public static Tensor Gelu(Tensor x) => Named(nameof(Gelu), x * 0.5f * (1f + Tanh((x + x * x * x * 0.044715f) * 0.79788456f)));

    /// <summary>x * Sigmoid(x), also called swish.</summary>
    public static Tensor Silu(Tensor x) => Named(nameof(Silu), x * Sigmoid(x));

    /// <summary>A new last axis of this size, with 1 at each number's place and 0 elsewhere.</summary>
    public static Tensor OneHot(Tensor ids, int size)
        => size >= 1
            ? Equal(Reshape(ids, [.. ids.Sizes, 1]), Range(size))
            : throw new ArgumentOutOfRangeException(nameof(size), size, "The size must be at least 1.");

    /// <summary>The average of every square of the images. A rest at the right or bottom edge is dropped.</summary>
    public static Tensor AveragePool(Tensor x, int size)
    {
        if (x.Sizes.Length != 4)
            throw new ArgumentException($"An image is rows, channels, height and width, not {x}.");
        if (size < 1 || size > x.Sizes[2] || size > x.Sizes[3])
            throw new ArgumentException($"Squares of {size} do not fit images of {x}.");

        int rows = x.Sizes[0], channels = x.Sizes[1], height = x.Sizes[2] / size, width = x.Sizes[3] / size;
        x = x[.., .., ..(height * size), ..(width * size)];
        return Reshape(Mean(Reshape(x, rows, channels, height, size, width, size), 3, 5), rows, channels, height, width);
    }

    /// <summary>Cuts one axis into this many parts of the same size.</summary>
    public static Tensor[] Split(Tensor x, int axis, int parts)
    {
        axis = Axis(x, axis);
        if (parts < 1 || x.Sizes[axis] % parts != 0)
            throw new ArgumentException($"Axis {axis} of {x} cannot be cut into {parts} parts of the same size.");
        int size = x.Sizes[axis] / parts;
        return [.. Enumerable.Range(0, parts).Select(i => Slice(x, axis, i * size, size))];
    }

    /// <summary>Puts parts of the same shape together along a new axis.</summary>
    public static Tensor Stack(int axis, params Tensor[] parts)
    {
        if (parts.Length == 0)
            throw new ArgumentException("Stack needs at least one part.");
        int rank = parts[0].Sizes.Length;
        if (axis < -rank - 1 || axis > rank)
            throw new ArgumentException($"There is no place {axis} for a new axis in {parts[0]}.");
        if (parts.FirstOrDefault(p => !p.Sizes.SequenceEqual(parts[0].Sizes)) is { } other)
            throw new ArgumentException($"Cannot stack {parts[0]} and {other}. The shapes must be the same.");
        if (axis < 0)
            axis += rank + 1;
        return Concat(axis, [.. parts.Select(p => Reshape(p, [.. p.Sizes[..axis], 1, .. p.Sizes[axis..]]))]);
    }

    /// <summary>Each part along the axis this many times in a row: 1 2 becomes 1 1 2 2.</summary>
    public static Tensor Repeat(Tensor x, int axis, int times) => Copies(x, axis, times, after: true);

    /// <summary>The whole axis this many times: 1 2 becomes 1 2 1 2.</summary>
    public static Tensor Tile(Tensor x, int axis, int times) => Copies(x, axis, times, after: false);

    private static Tensor Copies(Tensor x, int axis, int times, bool after)
    {
        axis = Axis(x, axis);
        if (times < 1)
            throw new ArgumentOutOfRangeException(nameof(times), times, "It must be at least 1.");
        int at = after ? axis + 1 : axis;
        var wide = Reshape(x, [.. x.Sizes[..at], 1, .. x.Sizes[at..]]);
        var copies = Expand(wide, Set(wide.Sizes, at, times));
        return Reshape(copies, Set(x.Sizes, axis, x.Sizes[axis] * times));
    }

    /// <summary>One axis back to front.</summary>
    public static Tensor Reverse(Tensor x, int axis)
    {
        axis = Axis(x, axis);
        int size = x.Sizes[axis];
        return Pick(x, axis, [.. Enumerable.Range(0, size).Select(i => size - 1 - i)]);
    }

    // These places of one axis, in this order. A place may be named more than once.
    private static Tensor Pick(Tensor x, int axis, int[] places)
    {
        int[] front = [axis, .. Enumerable.Range(0, x.Sizes.Length).Where(d => d != axis)];
        int[] home = [.. Enumerable.Range(0, front.Length).OrderBy(d => front[d])];
        var turned = Permute(x, front);
        var picked = Take(Reshape(turned, x.Sizes[axis], -1), Constant([.. places.Select(i => (float)i)], places.Length));
        return Permute(Reshape(picked, Set(turned.Sizes, 0, places.Length)), home);
    }

    /// <summary>
    /// For every query, the values added up, each as far as its key fits the query: Softmax(query x key / Sqrt(width)) x value.
    /// The last two axes are positions and width; axes before them are repeated where needed.
    /// </summary>
    /// <param name="causal">Whether a position may only look at itself and those before it, as in writing text.</param>
    /// <param name="before">
    /// For causal attention over keys that were kept from earlier: how many of them come before the first query, a whole
    /// number. A query then looks at those and at the ones up to its own position, and at none after, which need not be
    /// written yet. The built-in engine does no work for them.
    /// </param>
    public static Tensor Attend(Tensor query, Tensor key, Tensor value, bool causal = false, Tensor? before = null)
    {
        if (before is not null && (!causal || before.Length != 1))
            throw new ArgumentException($"Only causal attention has positions before its queries, and {before} must be one number.");

        if (query.Sizes.Length < 2 || key.Sizes.Length < 2 || value.Sizes.Length < 2 || query.Sizes[^1] != key.Sizes[^1]
            || key.Sizes[^2] != value.Sizes[^2])
            throw new ArgumentException(
                $"Attention takes positions and width in the last two axes. Query {query} and key {key} need the same width, " +
                $"and key {key} and value {value} the same positions.");

        int queries = query.Sizes[^2], keys = key.Sizes[^2], width = query.Sizes[^1], size = value.Sizes[^1];
        // Axes before the last two are repeated where needed, as for MatMul.
        int[] lead = Common(query, key, query.Sizes[..^2], key.Sizes[..^2]);
        lead = Common(query, value, lead, value.Sizes[..^2]);
        Tensor[] inputs = [Expand(query, [.. lead, queries, width]), Expand(key, [.. lead, keys, width]), Expand(value, [.. lead, keys, size])];
        return new(Op.Attend, [.. lead, queries, size], before is null ? inputs : [.. inputs, before],
            [causal ? 1 : 0, (int)(Recording.Current?.Precision ?? Precision.Float32)]);
    }

    // With more lines on the left than this, turning the table over once costs less than it saves.
    private const int FewLines = 64;

    /// <summary>
    /// <c>MatMul(a, Transpose(table))</c>: for every line of a, its product with every line of the table, such as a score
    /// for every word. With few lines in a, as when a text is written word by word, the table is not turned over each time.
    /// </summary>
    /// <param name="table">A matrix whose lines are as wide as those of a.</param>
    public static Tensor MatMulTransposed(Tensor a, Tensor table)
    {
        if (a.Sizes.Length < 2 || table.Sizes.Length != 2 || a.Sizes[^1] != table.Sizes[1])
            throw new ArgumentException($"It takes lines and a matrix of lines of the same width, not {a} and {table}.");
        // A table in 8 or 4 bits is read as it is stored, so it is never turned over.
        bool turn = a.Length / a.Sizes[^1] > FewLines && table.Op != Op.Widen;
        return turn
            ? MatMul(a, Transpose(table))
            : new(Op.MatMulTransposed, [.. a.Sizes[..^1], table.Sizes[0]], [a, table], PrecisionArgs());
    }

    /// <summary>What a matrix product notes about the precision it may be computed in: nothing for 32 bits.</summary>
    private static int[] PrecisionArgs()
        => Recording.Current is { Precision: not Precision.Float32 and var precision } ? [(int)precision] : [];

    /// <summary>The floats that a stored matrix in 8 or 4 bits stands for.</summary>
    internal static Tensor Widen(Tensor weight) => new(Op.Widen, weight.Sizes, [weight]);

    /// <summary>The share that each query gives each key, from the scores, as <see cref="Attend"/> does it.</summary>
    /// <summary>
    /// The most shares that are made at once where all of attention's cannot be avoided, in numbers: 256 MiB of them. All
    /// of them grow with the square of the length of a text, and 8192 words are already 8 GiB with 32 heads.
    /// </summary>
    private const int SharesAtOnce = 1 << 26;

    /// <summary>Set by tests, to take attention apart where it is small.</summary>
    [ThreadStatic] internal static int? SharesAtOnceHere;

    /// <summary>Attention's queries, cut into blocks whose shares are not more than are made at once.</summary>
    internal static List<(int Start, int Count)> QueryBlocks(Tensor query, Tensor key)
    {
        int queries = query.Sizes[^2], lines = query.Length / (queries * query.Sizes[^1]);
        int block = (int)Math.Max(1, (SharesAtOnceHere ?? SharesAtOnce) / ((long)lines * key.Sizes[^2]));
        return [.. Enumerable.Range(0, (queries + block - 1) / block).Select(i => (i * block, Math.Min(block, queries - i * block)))];
    }

    /// <summary>
    /// <paramref name="x"/> itself, made a value of its own that is not there before all of <paramref name="earlier"/> are:
    /// a Reshape with more inputs, which are only waited for. A compiler that finds one calculation twice does it once and
    /// keeps the result, unless the two read values like this one. So what one of attention's blocks makes is made again
    /// in the backward pass instead of being held until then, and one block is done with before the next begins.
    /// </summary>
    internal static Tensor After(Tensor x, params Tensor[] earlier)
        => earlier.Length == 0 ? x : new(Op.Reshape, x.Sizes, [x, .. earlier]) { Type = x.Type };

    /// <summary>The shares of one block of queries, those from <paramref name="start"/> on.</summary>
    internal static Tensor Shares(
        Tensor query, Tensor key, bool causal, Tensor? before, (int Start, int Count) block, params Tensor[] after)
    {
        if (block.Count == query.Sizes[^2])
            return Shares(query, key, causal, before);
        // For causal attention, a block is queries that come after what was there before it.
        Tensor? earlier = causal ? before is null ? Constant([block.Start], 1) : before + block.Start : null;
        return Shares(After(Slice(query, -2, block.Start, block.Count), after), key, causal, earlier);
    }

    internal static Tensor Shares(Tensor query, Tensor key, bool causal, Tensor? before = null)
    {
        var scores = MatMul(query, Transpose(key)) * (1 / MathF.Sqrt(query.Sizes[^1]));
        if (before is not null)
        {
            // The last key each query may look at moves on with what came before.
            var last = Reshape(Range(query.Sizes[^2]), query.Sizes[^2], 1) + before;
            scores = Where(Reshape(Range(key.Sizes[^2]), 1, key.Sizes[^2]) > last, -1e30f, scores);
        }
        else if (causal)
        {
            int queries = query.Sizes[^2], keys = key.Sizes[^2];
            var allowed = Constant(
                [.. Enumerable.Range(0, queries * keys).Select(i => i % keys <= i / keys ? 1f : 0f)], queries, keys);
            // Far below any score, so that its share is 0.
            scores = Where(allowed, scores, -1e30f);
        }
        return Softmax(scores);
    }

    /// <summary>
    /// How much of each frequency is in the last axis, as its real and imaginary parts: the discrete Fourier transform of
    /// real numbers, with half the length, rounded down, plus 1 frequencies.
    /// </summary>
    public static (Tensor Real, Tensor Imaginary) Fourier(Tensor x)
    {
        int length = x.Sizes[^1], frequencies = length / 2 + 1;
        var rows = Reshape(x, x.Length / length, length);
        int[] sizes = Set(x.Sizes, x.Sizes.Length - 1, frequencies);

        Tensor Part(Func<double, double> wave)
        {
            var waves = new float[length * frequencies];
            for (int n = 0; n < length; n++)
            for (int k = 0; k < frequencies; k++)
                // The remainder keeps the angle small, and so exact.
                waves[n * frequencies + k] = (float)wave(2 * Math.PI * ((long)n * k % length) / length);
            return Reshape(MatMul(rows, Constant(waves, length, frequencies)), sizes);
        }

        return (Part(Math.Cos), Part(angle => -Math.Sin(angle)));
    }

    /// <summary>Makes images, rows, channels, height and width, another height and width.</summary>
    /// <param name="smooth">Whether to mix the pixels around each place (bilinear), or to take the nearest one.</param>
    public static Tensor Resize(Tensor x, int height, int width, bool smooth = true)
    {
        if (x.Sizes.Length != 4)
            throw new ArgumentException($"An image is rows, channels, height and width, not {x}.");
        if (height < 1 || width < 1)
            throw new ArgumentException($"A size of {height} by {width} holds no image.");
        return Along(Along(x, 2, height), 3, width);

        Tensor Along(Tensor image, int axis, int to)
        {
            int from = image.Sizes[axis];
            if (from == to)
                return image;
            // The middle of each new pixel, in the old ones.
            double[] at = [.. Enumerable.Range(0, to).Select(i => Math.Clamp((i + 0.5) * from / to - 0.5, 0, from - 1))];
            if (!smooth)
                return Pick(image, axis, [.. Enumerable.Range(0, to).Select(i => (int)((long)i * from / to))]);
            var low = Pick(image, axis, [.. at.Select(p => (int)p)]);
            var high = Pick(image, axis, [.. at.Select(p => Math.Min((int)p + 1, from - 1))]);
            var share = Constant(
                [.. at.Select(p => (float)(p - (int)p))], [.. Enumerable.Range(0, 4).Select(d => d == axis ? to : 1)]);
            return low + (high - low) * share;
        }
    }

    // Choosing by size. Equal numbers keep their order, and NaN comes after all numbers, going up or down.

    /// <summary>The positions that would put one axis in order, from smallest to largest, or the other way.</summary>
    public static Tensor ArgSort(Tensor x, int axis = -1, bool descending = false)
    {
        axis = Axis(x, axis);
        var (turned, home) = Last(x, axis);
        var by = descending ? -turned : turned;
        return Permute(new Tensor(Op.Order, by.Sizes, [by]), home);
    }

    /// <summary>One axis in order, from smallest to largest, or the other way.</summary>
    public static Tensor Sort(Tensor x, int axis = -1, bool descending = false)
        => TopK(x, x.Sizes[Axis(x, axis)], axis, smallest: !descending).Values;

    /// <summary>The largest numbers along one axis, largest first, and their positions. The gradient goes to the values.</summary>
    public static (Tensor Values, Tensor Positions) TopK(Tensor x, int count, int axis = -1, bool smallest = false)
    {
        axis = Axis(x, axis);
        int length = x.Sizes[axis];
        if (count < 1 || count > length)
            throw new ArgumentOutOfRangeException(nameof(count), count, $"Axis {axis} of {x} has {length} numbers.");

        var (turned, home) = Last(x, axis);
        var by = smallest ? turned : -turned;
        var positions = Slice(new Tensor(Op.Order, by.Sizes, [by]), by.Sizes.Length - 1, 0, count);

        // The numbers of all lines in one list, and in it the place of each chosen one.
        int lines = x.Length / length;
        if (x.Length > 1 << 24)
            throw new ArgumentException($"{x} has too many numbers to choose from: at most {1 << 24}.");
        var starts = Constant([.. Enumerable.Range(0, lines).Select(i => (float)(i * length))], lines, 1);
        var places = Reshape(Reshape(positions, lines, count) + starts, lines * count);
        var values = Reshape(Take(Reshape(turned, x.Length, 1), places), positions.Sizes);
        return (Permute(values, home), Permute(positions, home));
    }

    /// <summary>The position of the first largest number along one axis. The axis stays, with size 1.</summary>
    public static Tensor ArgMax(Tensor x, int axis = -1)
    {
        axis = Axis(x, axis);
        int length = x.Sizes[axis];
        int[] shape = [.. x.Sizes.Select((_, d) => d == axis ? length : 1)];
        // Where the number is the largest, its position, and elsewhere one past the end. The smallest of those is the first.
        var hit = Where(Equal(x, x), Equal(x, Max(x, axis)), 1f);
        return Min(Where(hit, Reshape(Range(length), shape), length), axis);
    }

    /// <summary>The position of the first smallest number along one axis. The axis stays, with size 1.</summary>
    public static Tensor ArgMin(Tensor x, int axis = -1) => ArgMax(-x, axis);

    // x with this axis last, and how to turn it back.
    private static (Tensor Turned, int[] Home) Last(Tensor x, int axis)
    {
        int[] front = [.. Enumerable.Range(0, x.Sizes.Length).Where(d => d != axis), axis];
        int[] home = [.. Enumerable.Range(0, front.Length).OrderBy(d => front[d])];
        return (Permute(x, front), home);
    }

    /// <summary>Moves one axis on by this many places. What falls off one end comes back at the other.</summary>
    public static Tensor Roll(Tensor x, int axis, int shift)
    {
        axis = Axis(x, axis);
        int size = x.Sizes[axis], by = (shift % size + size) % size;
        return by == 0 ? x : Concat(axis, Slice(x, axis, size - by, by), Slice(x, axis, 0, size - by));
    }
}
