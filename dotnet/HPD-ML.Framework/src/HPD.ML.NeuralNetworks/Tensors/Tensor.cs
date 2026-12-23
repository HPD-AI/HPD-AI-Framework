namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A description of a computation. It holds no numbers: an engine computes them when the step runs.
/// The first size of a shape is the number of rows.
/// </summary>
public sealed partial class Tensor
{
    internal Tensor(Op op, int[] sizes, Tensor[]? inputs = null, int[]? args = null, float value = 0)
    {
        Op = op;
        Sizes = sizes;
        Inputs = inputs ?? [];
        Args = args ?? [];
        Value = value;
        Length = Count(sizes);
    }

    public IReadOnlyList<int> Shape => Sizes;

    internal Op Op { get; }
    internal int[] Sizes { get; }
    internal int Length { get; }
    internal Tensor[] Inputs { get; }

    /// <summary>What an operation needs to know beside its inputs, such as an axis.</summary>
    internal int[] Args { get; }
    internal float Value { get; }

    /// <summary>The numbers of an <see cref="Op.Constant"/>.</summary>
    internal float[]? Data { get; private init; }
    internal Loop? Loop { get; init; }

    /// <summary>A gradient written by hand: what it belongs to, and how to get it.</summary>
    internal (Tensor[] Of, Func<Tensor, Tensor[]> Back)? Custom { get; init; }

    internal Tensor With(Tensor[] inputs, (Tensor[], Func<Tensor, Tensor[]>)? custom)
        => new(Op, Sizes, inputs, Args, Value) { Data = Data, Loop = Loop, Custom = custom };

    public static implicit operator Tensor(float value) => Fill(value);

    public static Tensor operator +(Tensor a, Tensor b) => Pair(Op.Add, a, b);
    public static Tensor operator -(Tensor a, Tensor b) => Pair(Op.Subtract, a, b);
    public static Tensor operator *(Tensor a, Tensor b) => Pair(Op.Multiply, a, b);
    public static Tensor operator /(Tensor a, Tensor b) => Pair(Op.Divide, a, b);
    public static Tensor operator *(Tensor a, float b) => Each(Op.Scale, a, b);
    public static Tensor operator *(float a, Tensor b) => b * a;
    public static Tensor operator -(Tensor a) => a * -1f;

    /// <summary>1 where it holds and 0 elsewhere.</summary>
    public static Tensor operator >(Tensor a, Tensor b) => Each(Op.IsPositive, a - b);

    /// <summary>1 where it holds and 0 elsewhere.</summary>
    public static Tensor operator <(Tensor a, Tensor b) => b > a;

    /// <summary>"Then": <c>x | hidden | Relu</c> reads from left to right.</summary>
    public static Tensor operator |(Tensor x, Module layer) => layer.Forward(x);

    /// <summary>"Then": <c>x | hidden | Relu</c> reads from left to right.</summary>
    public static Tensor operator |(Tensor x, Func<Tensor, Tensor> function) => function(x);

    /// <summary>A part of every named axis: <c>x[.., ..1]</c> is the first column of all rows. The axes stay.</summary>
    public Tensor this[params ReadOnlySpan<Range> parts]
    {
        get
        {
            if (parts.Length > Sizes.Length)
                throw new ArgumentException($"{parts.Length} ranges are given, but {this} has only {Sizes.Length} axes.");

            var x = this;
            for (int axis = 0; axis < parts.Length; axis++)
            {
                var (start, length) = parts[axis].GetOffsetAndLength(Sizes[axis]);
                if (length != Sizes[axis])
                    x = Slice(x, axis, start, length);
            }
            return x;
        }
    }

    public override string ToString() => Describe(Sizes);

    internal static string Describe(IEnumerable<int> sizes) => $"[{string.Join(", ", sizes)}]";

    /// <summary>How many numbers a shape holds.</summary>
    internal static int Count(IEnumerable<int> sizes) => sizes.Aggregate(1, (a, b) => checked(a * b));

    internal static Tensor Fill(float value, params int[] sizes) => new(Op.Fill, sizes, value: value);

    /// <summary>Repeats x along its axes of size 1, and along new ones in front, until it has these sizes.</summary>
    internal static Tensor Expand(Tensor x, int[] sizes)
    {
        if (x.Sizes.SequenceEqual(sizes))
            return x;
        if (x.Sizes.Length < sizes.Length)
            x = Reshape(x, [.. Enumerable.Repeat(1, sizes.Length - x.Sizes.Length), .. x.Sizes]);
        return x.Sizes.SequenceEqual(sizes) ? x : new(Op.Broadcast, sizes, [x]);
    }

    private static Tensor Each(Op op, Tensor x, float value = 0) => new(op, x.Sizes, [x], value: value);

    private static Tensor Pair(Op op, Tensor a, Tensor b)
    {
        int[] sizes = Common(a, b, a.Sizes, b.Sizes);
        return new(op, sizes, [Expand(a, sizes), Expand(b, sizes)]);
    }

    /// <summary>The sizes that both can be repeated to. A and b are only named in the error.</summary>
    private static int[] Common(Tensor a, Tensor b, int[] x, int[] y)
    {
        var sizes = new int[Math.Max(x.Length, y.Length)];
        for (int i = 1; i <= sizes.Length; i++)
        {
            int p = i <= x.Length ? x[^i] : 1;
            int q = i <= y.Length ? y[^i] : 1;
            if (p != q && p != 1 && q != 1)
                throw new ArgumentException(
                    $"Cannot combine {a} with {b}. Counted from the end, every size must be the same in both, or 1 in one of them.");
            sizes[^i] = p == 1 ? q : p;
        }
        return sizes;
    }

    /// <summary>Turns an axis counted from the end, such as -1, into one counted from the start.</summary>
    private static int Axis(Tensor x, int axis)
        => axis >= -x.Sizes.Length && axis < x.Sizes.Length
            ? (axis + x.Sizes.Length) % x.Sizes.Length
            : throw new ArgumentException(
                $"There is no axis {axis} in {x}. Its axes are 0 to {x.Sizes.Length - 1}, or -1 for the last.");

    private static int[] Set(int[] sizes, int axis, int size)
    {
        int[] copy = [.. sizes];
        copy[axis] = size;
        return copy;
    }
}
