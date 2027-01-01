namespace HPD.ML.NeuralNetworks;

public sealed partial class Tensor
{
    /// <summary>Fixed numbers, which training leaves alone.</summary>
    public static Tensor Constant(float[] values, params int[] shape)
        => Count(Checked(shape)) == values.Length
            ? new(Op.Constant, shape) { Data = [.. values] }
            : throw new ArgumentException(
                $"{values.Length} numbers do not fill {Describe(shape)}, which takes {Count(shape)}.");

    /// <summary>0, 1, 2 and so on.</summary>
    public static Tensor Range(int count) => Constant([.. Enumerable.Range(0, count).Select(i => (float)i)], count);

    /// <summary>New random numbers from 0 to 1 at every run. They come from the seed of the step.</summary>
    public static Tensor Random(IReadOnlyList<int> shape) => Draw(shape, normal: false, nameof(Random));

    /// <summary>New random numbers around 0, most between -1 and 1. They come from the seed of the step.</summary>
    public static Tensor RandomNormal(IReadOnlyList<int> shape) => Draw(shape, normal: true, nameof(RandomNormal));

    // HPD-ML draws them and passes them in, so that all engines get the same ones.
    private static Tensor Draw(IReadOnlyList<int> shape, bool normal, string what)
    {
        var numbers = new Tensor(Op.Input, Checked(shape));
        Recording.NeedOutsideLoop(what).Randoms.Add((numbers, normal));
        return numbers;
    }

    /// <summary>e to the power of each number.</summary>
    public static Tensor Exp(Tensor x) => Each(Op.Exp, x);
    /// <summary>The natural logarithm of each number, which must be above 0.</summary>
    public static Tensor Log(Tensor x) => Each(Op.Log, x);
    /// <summary>The square root of each number, which must not be below 0. Its slope at 0 is infinite.</summary>
    public static Tensor Sqrt(Tensor x) => Each(Op.Sqrt, x);
    /// <summary>The cosine of each number.</summary>
    public static Tensor Cos(Tensor x) => Each(Op.Cos, x);
    /// <summary>Squeezes each number to between 0 and 1. 0 becomes 0.5.</summary>
    public static Tensor Sigmoid(Tensor x) => Each(Op.Sigmoid, x);
    /// <summary>Squeezes each number to between -1 and 1. 0 stays 0.</summary>
    public static Tensor Tanh(Tensor x) => Each(Op.Tanh, x);

    /// <summary>x where it is above 0, and 0 elsewhere. NaN stays NaN.</summary>
    public static Tensor Relu(Tensor x) => Named(nameof(Relu), Each(Op.Relu, x));

    /// <summary>Log(1 + Exp(x)), also where Exp(x) would be too large.</summary>
    public static Tensor Softplus(Tensor x)
    {
        var size = x * ((x > 0f) * 2f - 1f);
        return Named(nameof(Softplus), Relu(x) + Log(1f + Exp(-size)));
    }

    private static Tensor Named(string function, Tensor x) => new(x.Op, x.Sizes, x.Inputs, x.Args, x.Value) { Custom = x.Custom, Function = function };

    /// <summary>
    /// The nearest whole number of each, and of two as near, the even one. NaN stays NaN. No gradient goes through it,
    /// because it hardly ever changes: give it one of your own with <see cref="WithGradient"/>.
    /// </summary>
    public static Tensor RoundToWhole(Tensor x) => Each(Op.Round, x);

    // The most numbers of a row whose sum of products of bytes and -1, 0 or 1 is still exact as a float.
    internal const int MostByteInner = 1 << 17;

    /// <summary>See <see cref="Op.ByteMatMul"/>.</summary>
    internal static Tensor ByteMatMul(Tensor rows, Tensor matrix)
        => Bytes(Op.ByteMatMul, rows, matrix);

    /// <summary>
    /// <see cref="MatMul"/> of a table of whole numbers from -127 to 127 and a matrix of -1, 0 and 1, which is exact:
    /// it is added up in 32 bits, whatever the <see cref="Precision"/> of the step.
    /// </summary>
    internal static Tensor ExactMatMul(Tensor rows, Tensor matrix)
        => Bytes(Op.MatMul, rows, matrix);

    private static Tensor Bytes(Op op, Tensor rows, Tensor matrix)
    {
        if (rows.Sizes.Length != 2 || matrix.Sizes.Length != 2 || rows.Sizes[1] != matrix.Sizes[0])
            throw new ArgumentException($"Cannot multiply {rows} by {matrix}.");
        if (rows.Sizes[1] > MostByteInner)
            throw new ArgumentException($"A row of {rows} is too long for ternary weights: at most {MostByteInner} numbers.");
        return new(op, [rows.Sizes[0], matrix.Sizes[1]], [rows, matrix]);
    }

    /// <summary>Cuts everything to between -limit and limit. NaN stays NaN.</summary>
    public static Tensor Clamp(Tensor x, float limit)
        => limit >= 0
            ? Where(x > limit, limit, Where(x < -limit, -limit, x))
            : throw new ArgumentOutOfRangeException(nameof(limit), limit, "Clamp and Clip cut to between -limit and limit, so limit must be 0 or more.");

    /// <summary>Turns the numbers along the last axis into parts of 1.</summary>
    public static Tensor Softmax(Tensor x) => Named(nameof(Softmax), Exp(LogSoftmax(x)));

    /// <summary>The logarithm of <see cref="Softmax"/>, without its rounding errors.</summary>
    public static Tensor LogSoftmax(Tensor x)
    {
        var shifted = x - Max(x, -1);
        return shifted - Log(Sum(Exp(shifted), -1));
    }

    /// <summary>Adds up over the given axes, or over everything. The axes stay, with size 1.</summary>
    public static Tensor Sum(Tensor x, params int[] axes)
    {
        // Each row first, and then the rows. A row is still near to the core that made it.
        var sum = Reduce(Op.Sum, x, axes);
        int[] inRow = [.. sum.Args.Where(a => a > 0)];
        return sum.Args.Contains(0) && x.Sizes[0] > 1 && x.Length / x.Sizes[0] > 1 && inRow.Any(a => x.Sizes[a] > 1)
            ? Reduce(Op.Sum, Reduce(Op.Sum, x, inRow), [0])
            : sum;
    }

    /// <summary>The largest over the given axes, or over everything. The axes stay, with size 1.</summary>
    public static Tensor Max(Tensor x, params int[] axes) => Reduce(Op.Max, x, axes);

    /// <summary>The average over the given axes, or over everything. The axes stay, with size 1.</summary>
    public static Tensor Mean(Tensor x, params int[] axes)
    {
        var sum = Sum(x, axes);
        return sum * ((float)sum.Length / x.Length);
    }

    private static Tensor Reduce(Op op, Tensor x, int[] axes)
    {
        int[] over = axes.Length == 0
            ? [.. Enumerable.Range(0, x.Sizes.Length)]
            : [.. axes.Select(a => Axis(x, a)).Distinct().Order()];
        return new(op, [.. x.Sizes.Select((size, axis) => over.Contains(axis) ? 1 : size)], [x], over);
    }

    /// <summary>The same numbers in another shape. One size may be -1: whatever is left.</summary>
    public static Tensor Reshape(Tensor x, params int[] sizes)
    {
        int known = Count(Checked([.. sizes.Where(s => s != -1)]));
        int[] full = [.. sizes.Select(s => s == -1 ? x.Length / known : s)];
        return sizes.Count(s => s == -1) < 2 && Count(full) == x.Length
            ? new(Op.Reshape, full, [x])
            : throw new ArgumentException(
                $"Cannot reshape {x} to {Describe(sizes)}. Both must hold {x.Length} numbers, and only one size may be -1.");
    }

    /// <summary>Everything about one row in one line.</summary>
    public static Tensor Flatten(Tensor x) => Reshape(x, x.Sizes[0], -1);

    /// <summary>The axes in another order: the first one named becomes the first axis.</summary>
    public static Tensor Permute(Tensor x, params int[] axes)
        => axes.Order().SequenceEqual(Enumerable.Range(0, x.Sizes.Length))
            ? new(Op.Permute, [.. axes.Select(a => x.Sizes[a])], [x], axes)
            : throw new ArgumentException(
                $"Name every axis of {x} once, from 0 to {x.Sizes.Length - 1}, not {Describe(axes)}.");

    /// <summary>Exchanges the last two axes.</summary>
    public static Tensor Transpose(Tensor x)
    {
        int n = x.Sizes.Length;
        return n >= 2
            ? Permute(x, [.. Enumerable.Range(0, n - 2), n - 1, n - 2])
            : throw new ArgumentException($"Transpose needs at least two axes, but got {x}.");
    }

    /// <summary>A part of one axis.</summary>
    public static Tensor Slice(Tensor x, int axis, int start, int length)
    {
        axis = Axis(x, axis);
        if (start < 0 || length < 1 || start + length > x.Sizes[axis])
            throw new ArgumentException(
                $"There is no part of length {length} from {start} on axis {axis} of {x}, which goes from 0 to {x.Sizes[axis] - 1}.");
        return new(Op.Slice, Set(x.Sizes, axis, length), [x], [axis, start]);
    }

    /// <summary>Adds zeros before and after one axis.</summary>
    public static Tensor Pad(Tensor x, int axis, int before, int after)
    {
        axis = Axis(x, axis);
        if (before < 0 || after < 0)
            throw new ArgumentException($"Pad cannot add {before} and {after} zeros. Use Slice to take numbers away.");
        return new(Op.Pad, Set(x.Sizes, axis, x.Sizes[axis] + before + after), [x], [axis, before]);
    }

    /// <summary>Puts the parts one after another on one axis. Their other sizes must be the same.</summary>
    public static Tensor Concat(int axis, params Tensor[] parts)
    {
        if (parts.Length == 0)
            throw new ArgumentException("Concat needs at least one part.");
        axis = Axis(parts[0], axis);
        if (parts.FirstOrDefault(p => p.Sizes.Length != parts[0].Sizes.Length
                || !Set(p.Sizes, axis, 1).SequenceEqual(Set(parts[0].Sizes, axis, 1))) is { } other)
            throw new ArgumentException(
                $"Cannot put {parts[0]} and {other} together on axis {axis}. All other sizes must be the same.");

        int total = parts.Sum(p => p.Sizes[axis]);
        int at = 0;
        Tensor? all = null;
        foreach (var part in parts)
        {
            var padded = Pad(part, axis, at, total - at - part.Sizes[axis]);
            all = all is null ? padded : all + padded;
            at += part.Sizes[axis];
        }
        return all!;
    }

    /// <summary>Multiplies matrices: the last two axes. Axes before them are repeated where needed.</summary>
    public static Tensor MatMul(Tensor a, Tensor b)
    {
        int n = a.Sizes.Length, m = b.Sizes.Length;
        if (n < 2 || m < 2 || a.Sizes[^1] != b.Sizes[^2])
            throw new ArgumentException(
                $"Cannot multiply {a} by {b}. The last size of the first must be the last but one of the second.");
        if (m == 2 && n > 2)
            return Reshape(MatMul(Reshape(a, -1, a.Sizes[^1]), b), [.. a.Sizes[..^1], b.Sizes[^1]]);

        int[] lead = Common(a, b, a.Sizes[..^2], b.Sizes[..^2]);
        return new(Op.MatMul, [.. lead, a.Sizes[^2], b.Sizes[^1]],
            [Expand(a, [.. lead, .. a.Sizes[^2..]]), Expand(b, [.. lead, .. b.Sizes[^2..]])],
            PrecisionArgs());
    }

    /// <summary>
    /// Moves every filter over the images. x is rows, channels, height, width; filters is out, in, height, width.
    /// </summary>
    /// <param name="stride">How far a filter moves from one place to the next.</param>
    /// <param name="padding">How many zeros are around an image, on every side.</param>
    /// <param name="dilation">How far apart the pixels are that neighbours in a filter meet. Above 1, a filter covers more of an image.</param>
    /// <param name="groups">
    /// Divides the channels and the filters into so many parts, and each part of the filters only looks at its part of
    /// the channels. So the second size of the filters is the channels / groups. With as many groups as channels, every
    /// channel has filters of its own.
    /// </param>
    public static Tensor Conv(Tensor x, Tensor filters, int stride = 1, int padding = 0, int dilation = 1, int groups = 1)
    {
        if (x.Sizes.Length != 4)
            throw new ArgumentException(
                $"An image is rows, channels, height and width, not {x}. Declare the column's size as (channels, height, width), or use Reshape.");
        if (filters.Sizes.Length != 4)
            throw new ArgumentException($"Filters are out, in, height and width, not {filters}.");
        if (stride < 1 || padding < 0 || dilation < 1 || groups < 1)
            throw new ArgumentException(
                $"The stride, dilation and groups must be at least 1 and the padding at least 0, not stride {stride}, dilation {dilation}, " +
                $"groups {groups} and padding {padding}.");
        if (x.Sizes[1] != (long)filters.Sizes[1] * groups || filters.Sizes[0] % groups != 0)
            throw new ArgumentException(
                $"Filters of {filters} do not fit {x} in {groups} groups. The channels must be the second size of the filters " +
                "times the groups, and the groups must divide the number of filters.");

        // How much of an image a filter covers. In long, because a large dilation reaches far.
        long height = x.Sizes[2] + 2L * padding - (dilation * (filters.Sizes[2] - 1L) + 1);
        long width = x.Sizes[3] + 2L * padding - (dilation * (filters.Sizes[3] - 1L) + 1);
        if (height < 0 || width < 0)
            throw new ArgumentException(
                $"Filters of {filters} with a dilation of {dilation} are larger than {x} with a padding of {padding}.");
        return new(Op.Conv, [x.Sizes[0], filters.Sizes[0], (int)(height / stride) + 1, (int)(width / stride) + 1], [x, filters],
            [stride, padding, dilation, groups]);
    }

    /// <summary>
    /// Adds up along one axis, each number with all before it: 1, 2, 3 becomes 1, 3, 6. The shape stays.
    /// </summary>
    public static Tensor CumSum(Tensor x, int axis = -1) => new(Op.CumSum, x.Sizes, [x], [Axis(x, axis), 0]);

    /// <summary>The largest value in every square of the images. A rest at the right or bottom edge is dropped.</summary>
    public static Tensor MaxPool(Tensor x, int size)
    {
        if (x.Sizes.Length != 4)
            throw new ArgumentException($"An image is rows, channels, height and width, not {x}.");
        if (size < 1 || size > x.Sizes[2] || size > x.Sizes[3])
            throw new ArgumentException($"Squares of {size} do not fit images of {x}.");

        int height = x.Sizes[2] / size, width = x.Sizes[3] / size;
        x = x[.., .., ..(height * size), ..(width * size)];
        return new(Op.MaxPool, [x.Sizes[0], x.Sizes[1], height, width], [x], [size]);
    }

    /// <summary>For every number in ids, that line of the table.</summary>
    public static Tensor Take(Tensor table, Tensor ids)
    {
        if (table.Sizes.Length != 2)
            throw new ArgumentException($"A table has lines and columns, not {table}.");
        if (ids.Data is { } known && known.Any(id => !IsLine(id, table.Sizes[0])))
            throw new ArgumentException(
                $"The network reads line {known.First(id => !IsLine(id, table.Sizes[0]))} of a table that has only {table.Sizes[0]}. Make the table larger. If the lines are " +
                "places in a text, count to the next power of two: texts are filled up to that length.");
        return new(Op.Take, [.. ids.Sizes, table.Sizes[1]], [table, ids]);
    }

    /// <summary>What an engine says about a class number of <see cref="Losses.Classes"/> that names no class.</summary>
    internal static string NotAClass(int classes)
        => $"A class number is not a whole number from 0 to {classes - 1}, which name the {classes} classes, or -1 for a place " +
           "without an answer. Check the numbers.";

    /// <summary>Whether a table with this many lines has this one.</summary>
    internal static bool IsLine(float id, int lines) => id >= 0 && id < lines && float.IsInteger(id);

    /// <summary>The first where the condition is above 0, and the second elsewhere. Both are computed.</summary>
    public static Tensor Where(Tensor condition, Tensor yes, Tensor no)
    {
        int[] sizes = Common(condition, yes, condition.Sizes, yes.Sizes);
        sizes = Common(condition, no, sizes, no.Sizes);
        return new(Op.Select, sizes, [Expand(condition, sizes), Expand(yes, sizes), Expand(no, sizes)]);
    }

    /// <summary>
    /// Repeats body as long as keepGoing gives a number above 0, but at most max times. How often may depend on
    /// the data. The body is recorded once, so Random, Print, Update and State.Set cannot be used in it.
    /// </summary>
    /// <param name="max">A gradient through the loop remembers this many rounds, so do not make it larger than needed.</param>
    /// <returns>What body gave last, or start if it never ran.</returns>
    public static Tensor[] While(Tensor[] start, Func<Tensor[], Tensor> keepGoing, Func<Tensor[], Tensor[]> body, int max)
    {
        if (start.Length == 0)
            throw new ArgumentException("A loop needs at least one value to start with.");
        if (max < 1)
            throw new ArgumentException($"max is {max}, but a loop must be allowed at least one round.");
        if (max > 1 << 24)
            throw new ArgumentException($"max is {max}, but rounds are counted as float, which only works up to {1 << 24}. Make max smaller.");

        // An engine sees one list of numbers: all values one after another, and the number of rounds so far.
        int[][] shapes = [.. start.Select(x => x.Sizes)];

        Tensor[] Unpack(Tensor all)
        {
            var parts = new Tensor[shapes.Length];
            int at = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                parts[i] = Reshape(Slice(all, 0, at, start[i].Length), shapes[i]);
                at += start[i].Length;
            }
            return parts;
        }

        Tensor Pack(Tensor[] parts, Tensor rounds) => Concat(0, [.. parts.Select(p => Reshape(p, -1)), Reshape(rounds, 1)]);

        Tensor Rounds(Tensor all) => Slice(all, 0, all.Length - 1, 1);

        Tensor Going(Tensor all)
        {
            var going = keepGoing(Unpack(all));
            return going.Length == 1
                ? (Reshape(going, 1) > 0f) * (Rounds(all) < max)
                : throw new ArgumentException($"keepGoing must give one number, not {going}. Use Max to go on while any row needs it.");
        }

        Tensor Round(Tensor all)
        {
            var next = body(Unpack(all));
            return next.Length == start.Length && next.Zip(shapes).All(p => p.First.Sizes.SequenceEqual(p.Second))
                ? Pack(next, Rounds(all) + 1f)
                : throw new ArgumentException(
                    $"The loop started with {string.Join(" ", start.AsEnumerable())}, but one round gives " +
                    $"{string.Join(" ", next.AsEnumerable())}. Every round must give the same shapes.");
        }

        return Unpack(Loop.Run(Pack(start, 0f), max, Going, Round));
    }

    /// <summary>The target with a slice along one axis replaced by these values, from a position on. See <see cref="Cache.Write"/>.</summary>
    internal static Tensor Put(Tensor target, Tensor values, int axis, Tensor at)
    {
        axis = Axis(target, axis);
        if (at.Length != 1)
            throw new ArgumentException($"The position is one number, not {at}.");
        if (values.Sizes.Length != target.Sizes.Length
            || Enumerable.Range(0, target.Sizes.Length).Any(d => d == axis ? values.Sizes[d] > target.Sizes[d] : values.Sizes[d] != target.Sizes[d]))
            throw new ArgumentException(
                $"{values} cannot be written into {target} along axis {axis}. All other sizes must be the same, and that one not larger.");
        return new(Op.Put, target.Sizes, [target, values, at], [axis]);
    }

    /// <summary>The numbers of value, but with your own gradient for x.</summary>
    /// <param name="gradient">Takes the gradient of the loss for value, and gives the one for x.</param>
    public static Tensor WithGradient(Tensor value, Tensor x, Func<Tensor, Tensor> gradient)
        => new(Op.Reshape, value.Sizes, [value]) { Custom = ([x], g => [gradient(g)]) };

    /// <summary>The same numbers, but no gradient goes through them.</summary>
    public static Tensor StopGradient(Tensor x) => new(Op.Reshape, x.Sizes, [x]) { Custom = ([], _ => []) };

    /// <summary>Writes the numbers to the console at every run, and returns x.</summary>
    public static Tensor Print(Tensor x, string name)
    {
        Recording.NeedOutsideLoop(nameof(Print)).Prints.Add((name, x));
        return x;
    }
}
