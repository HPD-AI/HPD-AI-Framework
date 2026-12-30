namespace HPD.ML.NeuralNetworks;

/// <summary>What the numbers of a layer are before any training.</summary>
public enum Start
{
    Zeros,
    Ones,

    /// <summary>Small random numbers, whose size suits the shape.</summary>
    Random
}

/// <summary>
/// Numbers that belong to a layer and are saved with it. Their shape is whatever the layer first asks for.
/// </summary>
public abstract class Stored
{
    private protected Stored(Start start) => Start = start;

    /// <summary>What the numbers are before any training.</summary>
    internal Start Start { get; }

    /// <summary>The fit with checkpoints that trains the network these are part of.</summary>
    internal TrainingData? Run { get; set; }

    /// <summary>
    /// The declared axis along which several devices each hold a part of the numbers, or -1 if each holds all. It becomes
    /// the <see cref="Layout"/> that the numbers are stored in (<see cref="Layout.Declared"/>).
    /// </summary>
    internal int SplitAxis { get; set; } = -1;

    /// <summary>Whether an optimizer remembers these.</summary>
    internal bool IsMemory { get; init; }

    /// <summary>Stands for the numbers in a recorded step, or null while the shape is not known.</summary>
    internal Tensor? Leaf { get; private set; }

    /// <summary>The numbers, as the engine holds them. Null until there are some, and while <see cref="Small"/> is not.</summary>
    internal IHeldValue? Value { get; private set; }

    /// <summary>
    /// The numbers of a weight that is kept in a small form instead of as floats: ternary, or 8 or 4 bits
    /// (<see cref="SmallWeights"/>). Such a weight only predicts.
    /// </summary>
    internal StoredWeight? Small { get; private set; }

    /// <summary>Whether it holds numbers, in either form.</summary>
    internal bool HasNumbers => Value is not null || Small is not null;

    /// <summary>
    /// The float numbers now, to look at. Null if there are none, or only a small form of them. Training may write over this array later, so use <see cref="Keep"/> to hold on to it.
    /// </summary>
    internal float[]? Data => Value?.Read(keep: false).Floats();

    /// <summary>The numbers, in an array that is never changed from here on.</summary>
    internal float[]? Keep() => Value?.Read(keep: true).Floats();

    /// <summary>Goes back to numbers from <see cref="Keep"/>.</summary>
    internal void Restore(float[] kept) => Hold(kept);

    private void Hold(float[] numbers)
    {
        Value ??= Engine.Current.Hold(Leaf!.Type, numbers.Length);
        Value.Write(StoredWeight.Of(numbers));
    }

    /// <summary>The numbers in this shape, which must be the same every time.</summary>
    /// <exception cref="InvalidOperationException">No step is being recorded: a wrong call must not decide the shape.</exception>
    public Tensor Of(params int[] shape)
    {
        if (this is Weight { Format: WeightFormat.Ternary })
            throw new InvalidOperationException(
                "A ternary weight is only used with Multiply, because a model keeps no floats of it.");
        var numbers = Numbers(shape);
        return Small is null ? numbers : Tensor.Widen(numbers);
    }

    private protected Tensor Numbers(int[] shape)
    {
        var recording = Recording.Need("A layer");
        if (Leaf is null)
        {
            if (shape.Any(size => size < 1))
                throw new ArgumentException(
                    $"A layer asks for numbers of {Tensor.Describe(shape)}, but every size must be at least 1. Check its settings, such as 0 in Dense(0).");
            Leaf = new Tensor(Op.Weight, [.. shape]);
            recording.Shaped(this);
        }
        return Leaf.Sizes.SequenceEqual(shape)
            ? recording.Read(this)
            : throw new InvalidOperationException(
                $"These numbers are {Leaf}, but the layer now asks for {Tensor.Describe(shape)}. " +
                "The inputs of a layer must always have the same sizes, except for the number of rows.");
    }

    internal void Initialize(Random random)
    {
        var sizes = Leaf!.Sizes;
        // Glorot: as wide as keeps what goes through the layer about the same size, forwards and backwards.
        int around = sizes.Length < 2 ? Leaf.Length + 1 : (sizes[0] + sizes[1]) * Tensor.Count(sizes[2..]);
        float limit = MathF.Sqrt(6f / around);
        var data = new float[Leaf.Length];
        for (int i = 0; i < data.Length; i++)
            data[i] = Start switch
            {
                Start.Zeros => 0,
                Start.Ones => 1,
                _ => (random.NextSingle() * 2 - 1) * limit
            };
        Hold(data);
    }

    /// <summary>Takes numbers that were saved under this name.</summary>
    internal void Load(string name, int[] shape, float[] data)
    {
        if (data.Length != Tensor.Count(shape))
            throw new InvalidDataException(
                $"'{name}' was saved as {Tensor.Describe(shape)}, but with {data.Length} numbers. The file is damaged: copy or save it again.");
        CheckShape(name, shape);
        if (Small is not null || Leaf is null)
            (Small, Leaf) = (null, new Tensor(Op.Weight, shape));
        Hold(data);
    }

    /// <summary>Takes numbers in a small form, which <paramref name="leaf"/> describes.</summary>
    internal void Load(string name, Tensor leaf, StoredWeight numbers)
    {
        CheckShape(name, leaf.Sizes);
        (Leaf, Small, Value) = (leaf, numbers, null);
    }

    private void CheckShape(string name, int[] shape)
    {
        if (Leaf is not null && !Leaf.Sizes.SequenceEqual(shape))
            throw new InvalidDataException(
                $"'{name}' is {Leaf} now, but was saved as {Tensor.Describe(shape)}. Change the network back, or train it again.");
    }

    /// <summary>What stands for the numbers in a small form, in this shape.</summary>
    internal Tensor SmallLeaf(int[] shape, ElementType type)
        => new(Op.Weight, shape, args: type != ElementType.Ternary && this is Weight { ByRows: true } ? [1] : null) { Type = type };

    /// <summary>
    /// Drops the float numbers for good and keeps these instead: the network only predicts from here on.
    /// </summary>
    internal void Freeze(StoredWeight numbers)
        => (Leaf, Small, Value) = (SmallLeaf(Leaf!.Sizes, numbers.Format), numbers, null);

    internal void ForgetShape()
    {
        if (!HasNumbers)
            Leaf = null;
    }
}

/// <summary>What the numbers of a weight are when a network predicts.</summary>
public enum WeightFormat
{
    /// <summary>32-bit floats, as in training.</summary>
    Float,

    /// <summary>
    /// -1, 0 or 1, with one scale for the whole weight: 2 bits each. Training keeps them as floats and computes with
    /// their rounded values: the scale is the average size of the numbers, and each number is divided by it, cut
    /// to between -1 and 1 and rounded. The rows they are multiplied with are rounded to 8 bits. The gradients pass both
    /// roundings unchanged. Such a weight is used with <see cref="Weight.Multiply"/> only. It is declared when the weight
    /// is made, because training has to know of it.
    /// </summary>
    Ternary,

    /// <summary>
    /// 8 bits: whole numbers from -127 to 127, with a scale for each 32 of them. A network that was trained in floats is
    /// changed to it with <c>Shrink</c>, or as it is loaded.
    /// </summary>
    Int8,

    /// <summary>
    /// 4 bits, with a scale and a zero point for each 32 of them. Smaller and less exact than <see cref="Int8"/>. Had in
    /// the same way. Tables that lines are looked up in, such as of words, are kept in 8 bits, as they lose most in 4.
    /// </summary>
    Int4
}

/// <summary>Numbers that training improves.</summary>
public sealed class Weight(Start start = Start.Random, WeightFormat format = WeightFormat.Float) : Stored(start)
{
    internal WeightFormat Format { get; } = format is WeightFormat.Float or WeightFormat.Ternary
        ? format
        : throw new ArgumentException(
            $"A weight is not made as {format}. Make it in floats, train it, and then call Shrink on the network.", nameof(format));

    /// <summary>
    /// For a model that does not fit one device: the axis along which the devices that train together each hold their
    /// part, 0 for rows and 1 for columns. Null, as by default, and every device holds the whole. On one device it does
    /// nothing. Parts differ by at most one where the size cannot be shared evenly, and in 8 or 4 bits they begin at a
    /// multiple of 32.
    /// </summary>
    public int? Split
    {
        get => SplitAxis < 0 ? null : SplitAxis;
        init => SplitAxis = value is null ? -1
            : value >= 0 ? value.Value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "An axis is 0 or above.");
    }

    /// <summary>A table that rows are looked up in by number, such as one of word numbers.</summary>
    internal bool LookedUp { get; init; }

    /// <summary>Whether its lines are its rows in a small form, because rows are what is read of it.</summary>
    internal bool ByRows => LookedUp;

    /// <summary>Whether it stays in floats when the network is shrunk: small, and every number of it counts.</summary>
    internal bool StaysFloat { get; init; }

    /// <summary>What a matrix of this shape is kept as in this format, or null if it stays as it is.</summary>
    internal ElementType? SmallType(int[] shape, WeightFormat wanted)
        => Format != WeightFormat.Float || StaysFloat || shape.Length != 2 || wanted == WeightFormat.Float ? null
            // A table is also the output of a language model, where 4 bits lose much.
            : wanted == WeightFormat.Int4 && !ByRows ? ElementType.Int4
            : ElementType.Int8;

    /// <summary>Changes its float numbers to this format, and drops the floats.</summary>
    internal void Shrink(WeightFormat wanted)
    {
        if (Data is { } numbers && SmallType(Leaf!.Sizes, wanted) is { } type)
        {
            var leaf = SmallLeaf(Leaf.Sizes, type);
            Load("", leaf, SmallWeights.Pack(numbers, leaf));
        }
    }

    /// <summary>
    /// x times a matrix of these numbers, which has as many rows as the last axis of x, and size columns. With
    /// <see cref="WeightFormat.Ternary"/>, not inside While.
    /// </summary>
    public Tensor Multiply(Tensor x, int size)
    {
        int inner = x.Sizes[^1];
        if (Format == WeightFormat.Float)
            return Tensor.MatMul(x, Of(inner, size));

        Recording.NeedOutsideLoop("Multiply of a ternary weight");
        var rows = Tensor.Reshape(x, -1, inner);
        var result = Leaf is { Type: ElementType.Ternary } frozen
            ? frozen.Sizes.SequenceEqual([inner, size])
                ? Tensor.ByteMatMul(rows, Recording.Current!.Read(this))
                : throw new InvalidOperationException($"These numbers are {frozen}, but the layer now asks for [{inner}, {size}].")
            : Rounded(rows, Numbers([inner, size]));
        return Tensor.Reshape(result, [.. x.Sizes[..^1], size]);
    }

    /// <summary>
    /// The product as a model computes it (<see cref="Op.ByteMatMul"/> with <see cref="Ternary"/> numbers), in ordinary
    /// floats and to the same bits: every sum on the way is a whole number that a float holds exactly.
    /// </summary>
    private static Tensor Rounded(Tensor x, Tensor weight)
    {
        var scale = Tensor.Mean(Size(weight));
        var divisor = Tensor.Where(scale > 0f, scale, 1f);
        var ternary = Tensor.WithGradient(
            Tensor.RoundToWhole(Tensor.Clamp(weight / divisor, 1)), weight, g => g / divisor);

        var step = Tensor.Max(Size(x), 1) * (1f / 127);
        // As Ternary.Step: not below the smallest normal number.
        step = Tensor.StopGradient(Tensor.Where(step < 1.17549435e-38f, 1f, step));
        var factor = (Tensor)1f / step;
        var bytes = Tensor.WithGradient(Tensor.Clamp(Tensor.RoundToWhole(x * factor), 127), x, g => g * factor);

        return Tensor.MatMul(bytes, ternary) * step * Tensor.StopGradient(scale);

        static Tensor Size(Tensor t) => Tensor.Where(t > 0f, t, -t);
    }
}

/// <summary>Numbers that a layer keeps itself, such as a running average.</summary>
public sealed class State(Start start = Start.Zeros) : Stored(start)
{
    /// <summary>What it holds from here on. Does nothing while predicting.</summary>
    public void Set(Tensor value)
    {
        var recording = Recording.NeedOutsideLoop("State.Set");
        if (!recording.Training)
            return;
        if (Leaf is null)
            Of(value.Sizes);
        recording.Write(this, value);
    }
}
