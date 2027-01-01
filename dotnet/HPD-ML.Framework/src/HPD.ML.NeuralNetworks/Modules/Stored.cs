namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Numbers that belong to a layer and are saved with it. Their shape is whatever the layer first asks for.
/// </summary>
public abstract class Stored
{
    private Start _start;

    private protected Stored(Start start) => Declared = _start = start;

    /// <summary>
    /// What the numbers are before any training. Choose another than the layer's own while it has no numbers yet, which
    /// is before it is first trained, used or loaded.
    /// </summary>
    /// <remarks>
    /// Which weights decay and which <see cref="Muon"/> works on does not change with it: that follows what the layer
    /// said where it made the weight.
    /// </remarks>
    /// <exception cref="InvalidOperationException">It has numbers already.</exception>
    public Start Start
    {
        get => _start;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (HasNumbers)
                throw new InvalidOperationException(
                    $"These numbers of {Leaf} are there already, so another Start would change nothing. Choose it before the " +
                    "network is trained, used or loaded.");
            _start = value;
        }
    }

    /// <summary>What the layer said where it made these.</summary>
    internal Start Declared { get; }

    /// <summary>The fit with checkpoints that trains the network these are part of.</summary>
    internal TrainingData? Run { get; set; }

    /// <summary>
    /// What the module says about one of its axes: that it is made of equal blocks, such as heads or groups, which a
    /// split among several devices keeps whole. It says nothing about where the numbers are.
    /// </summary>
    public Blocks Blocks { get; init; }

    /// <summary>The weight that this follows wherever a placement puts it, such as what an optimizer remembers of one.</summary>
    internal Stored? Follows { get; set; }

    /// <summary>Whether it is a sum of which each device that shares the rows may keep a part until it is read.</summary>
    internal bool Summed { get; set; }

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

    /// <summary>Throws if numbers of this shape, saved under this name, cannot be taken.</summary>
    internal void CheckShape(string name, int[] shape)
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
/// <param name="start">What they are before training: <see cref="Start.Glorot"/> if left out.</param>
/// <param name="format">What the numbers are when the network predicts.</param>
public sealed class Weight(Start? start = null, WeightFormat format = WeightFormat.Float) : Stored(start ?? Start.Glorot)
{
    internal WeightFormat Format { get; } = format is WeightFormat.Float or WeightFormat.Ternary
        ? format
        : throw new ArgumentException(
            $"A weight is not made as {format}. Make it in floats, train it, and then call Shrink on the network.", nameof(format));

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
    /// floats and to the same bits, with every <see cref="Precision"/>: every sum on the way is a whole number that a
    /// float holds exactly.
    /// </summary>
    private static Tensor Rounded(Tensor x, Tensor weight)
    {
        var scale = Tensor.StopGradient(Ternary.Scale(weight));
        var divisor = Tensor.Where(scale > 0f, scale, 1f);
        var ternary = Tensor.WithGradient(
            Tensor.RoundToWhole(Tensor.Clamp(weight / divisor, 1)), weight, g => g / divisor);

        var largest = Tensor.Max(Size(x), 1);
        var step = largest * (1f / 127);
        // As Ternary.Step: not below the smallest normal number.
        step = Tensor.StopGradient(Tensor.Where(step < 1.17549435e-38f, 1f, step));
        var factor = (Tensor)1f / step;
        var bytes = Tensor.WithGradient(Tensor.Clamp(Tensor.RoundToWhole(x * factor), 127), x, g => g * factor);

        // Adding -0 changes no number. It is there for engines that compile, which make one operation of a product and
        // of an addition that follows it, such as of a bias, and round once where a model rounds twice: XLA does. Here
        // that addition is one of -0, after which no product is left. It is made from the row, so that no compiler knows
        // it to be -0, and it is NaN for a row that is not finite, as the row of a model is.
        return Tensor.ExactMatMul(bytes, ternary) * step * scale + Tensor.StopGradient(largest * -0f);

        static Tensor Size(Tensor t) => Tensor.Where(t > 0f, t, -t);
    }
}

/// <summary>Numbers that a layer keeps itself, such as a running average.</summary>
/// <param name="start">What it holds at first: <see cref="Start.Zeros"/> if left out.</param>
public sealed class State(Start? start = null) : Stored(start ?? Start.Zeros)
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
