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

    /// <summary>Whether an optimizer remembers these.</summary>
    internal bool IsMemory { get; init; }

    /// <summary>Stands for the numbers in a recorded step, or null while the shape is not known.</summary>
    internal Tensor? Leaf { get; private set; }

    /// <summary>The numbers, as the engine holds them. Null until there are some.</summary>
    internal IHeldValue? Value { get; private set; }

    /// <summary>
    /// The numbers now, to look at. Training may write over this array later, so use <see cref="Keep"/> to hold on to it.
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
        Leaf ??= new Tensor(Op.Weight, shape);
        if (data.Length != Tensor.Count(shape))
            throw new InvalidDataException(
                $"'{name}' was saved as {Tensor.Describe(shape)}, but with {data.Length} numbers. The file is damaged: copy or save it again.");
        if (!Leaf.Sizes.SequenceEqual(shape))
            throw new InvalidDataException(
                $"'{name}' is {Leaf} now, but was saved as {Tensor.Describe(shape)}. Change the network back, or train it again.");
        Hold(data);
    }

    internal void ForgetShape()
    {
        if (Value is null)
            Leaf = null;
    }
}

/// <summary>Numbers that training improves.</summary>
public sealed class Weight(Start start = Start.Random) : Stored(start)
{
    /// <summary>A table that rows are looked up in by number, such as one of word numbers.</summary>
    internal bool LookedUp { get; init; }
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
