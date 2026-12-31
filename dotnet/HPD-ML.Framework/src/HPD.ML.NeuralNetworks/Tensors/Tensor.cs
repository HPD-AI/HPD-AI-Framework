namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A description of a computation. It holds no numbers: an engine computes them when the step runs.
/// The first size of a shape is the number of rows.
/// </summary>
public sealed partial class Tensor
{
    internal Tensor(Op op, int[] sizes, Tensor[]? inputs = null, int[]? args = null, float value = 0)
        : this(Operation.Of(op), sizes, inputs, args, value)
    {
    }

    internal Tensor(Operation operation, int[] sizes, Tensor[]? inputs = null, int[]? args = null, float value = 0)
    {
        Operation = operation;
        Sizes = sizes;
        Inputs = inputs ?? [];
        Args = args ?? [];
        Value = value;
        Length = Count(sizes);
        // Inputs and weights belong to no call: one weight can serve several.
        if (operation.Op is not (Op.Input or Op.Weight))
            (Scope, IsBackward) = (Scope.Current, Scope.InBackward);
    }

    /// <summary>How many numbers it has on each axis: for a table, rows and columns.</summary>
    public IReadOnlyList<int> Shape => Sizes;

    internal Operation Operation { get; }
    internal Op Op => Operation.Op;

    /// <summary>The kind of its numbers.</summary>
    internal ElementType Type { get; init; }
    internal int[] Sizes { get; }
    internal int Length { get; }
    internal Tensor[] Inputs { get; }

    /// <summary>What an operation needs to know beside its inputs, such as an axis.</summary>
    internal int[] Args { get; }
    internal float Value { get; }

    /// <summary>The numbers of an <see cref="Op.Constant"/>.</summary>
    internal float[]? Data { get; private init; }
    internal Loop? Loop { get; init; }

    /// <summary>What a planned <see cref="Op.Move"/>, <see cref="Op.Clear"/> or cut inside an operation is about.</summary>
    internal Moving? Moving { get; init; }

    /// <summary>The call of a module that made it, or null outside all of them, and for inputs and weights.</summary>
    internal Scope? Scope { get; private init; }

    /// <summary>Whether it was made to compute a gradient. Its <see cref="Scope"/> is that of the operation it undoes.</summary>
    internal bool IsBackward { get; private init; }

    /// <summary>The function that made it, for some that are more than one operation.</summary>
    internal string? Function { get; private init; }

    /// <summary>A gradient written by hand: what it belongs to, and how to get it.</summary>
    internal (Tensor[] Of, Func<Tensor, Tensor[]> Back)? Custom { get; init; }

    /// <summary>Everything it is connected with: what it is computed from, and what its own gradient goes to.</summary>
    internal IEnumerable<Tensor> Links => Custom is { } custom ? Inputs.Concat(custom.Of) : Inputs;

    internal Tensor With(Tensor[] inputs, (Tensor[], Func<Tensor, Tensor[]>)? custom)
        => new(Operation, Sizes, inputs, Args, Value) { Type = Type, Data = Data, Loop = Loop, Moving = Moving, Custom = custom, Scope = Scope, IsBackward = IsBackward, Function = Function };

    /// <summary>The same operation with other sizes on other inputs, as one device of several runs it.</summary>
    internal Tensor Resized(int[] sizes, Tensor[] inputs, int[] args, Moving? moving = null)
        => new(Operation, sizes, inputs, args, Value) { Type = Type, Data = Data, Loop = Loop, Moving = moving, Scope = Scope, IsBackward = IsBackward, Function = Function };

    /// <summary>One fixed number.</summary>
    public static implicit operator Tensor(float value) => Fill(value);

    /// <summary>Each number plus its partner. An axis of size 1 is repeated to fit: this holds for all of + - * /.</summary>
    public static Tensor operator +(Tensor a, Tensor b) => Pair(Op.Add, a, b);
    /// <summary>Each number minus its partner.</summary>
    public static Tensor operator -(Tensor a, Tensor b) => Pair(Op.Subtract, a, b);
    /// <summary>Each number times its partner. For the product of two matrices, use <see cref="MatMul"/>.</summary>
    public static Tensor operator *(Tensor a, Tensor b) => Pair(Op.Multiply, a, b);
    /// <summary>Each number divided by its partner.</summary>
    public static Tensor operator /(Tensor a, Tensor b) => Pair(Op.Divide, a, b);
    /// <summary>Every number times b.</summary>
    public static Tensor operator *(Tensor a, float b) => Each(Op.Scale, a, b);
    /// <summary>Every number times a.</summary>
    public static Tensor operator *(float a, Tensor b) => b * a;
    /// <summary>Every number with the other sign.</summary>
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
                int size = Sizes[axis], start = parts[axis].Start.GetOffset(size), length = parts[axis].End.GetOffset(size) - start;
                if (start < 0 || length < 1 || start + length > size)
                    throw new ArgumentException($"There is no part {parts[axis]} on axis {axis} of {this}, which has the size {size}.");
                if (length != Sizes[axis])
                    x = Slice(x, axis, start, length);
            }
            return x;
        }
    }

    public override string ToString() => Describe(Sizes);

    internal static string Describe(IEnumerable<int> sizes) => $"[{string.Join(", ", sizes)}]";

    /// <summary>How many numbers a shape holds.</summary>
    internal static int Count(IReadOnlyCollection<int> sizes)
    {
        long count = 1;
        foreach (int size in sizes)
            if ((count *= size) > Array.MaxLength)
                throw new ArgumentException($"{Describe(sizes)} is more numbers than fit in memory. Make a layer or the batch smaller.");
        return (int)count;
    }

    /// <summary>Refuses sizes that hold nothing.</summary>
    internal static int[] Checked(IReadOnlyCollection<int> sizes)
        => sizes.All(size => size >= 1)
            ? [.. sizes]
            : throw new ArgumentException($"A shape cannot be {Describe(sizes)}. Every size must be at least 1, so leave out a batch without rows.");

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
