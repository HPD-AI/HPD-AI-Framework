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
    private readonly Start _start;
    private float[]? _next; // where the next numbers go
    private float[]? _kept; // the array that something else holds too

    private protected Stored(Start start) => _start = start;

    /// <summary>The fit with checkpoints that trains the network these are part of.</summary>
    internal TrainingData? Run { get; set; }

    /// <summary>Whether an optimizer remembers these.</summary>
    internal bool IsMemory { get; init; }

    /// <summary>Stands for the numbers in a recorded step, or null while the shape is not known.</summary>
    internal Tensor? Leaf { get; private set; }

    /// <summary>The numbers now. Training writes over this array later, so use <see cref="Keep"/> to hold on to it.</summary>
    internal float[]? Data { get; private set; }

    /// <summary>The numbers, in an array that is never changed from here on.</summary>
    internal float[]? Keep()
    {
        _next = null;
        return _kept = Data;
    }

    /// <summary>Goes back to numbers from <see cref="Keep"/>.</summary>
    internal void Restore(float[] kept) => _kept = Data = kept;

    /// <summary>An array for new numbers. They only count after <see cref="TakeNext"/>.</summary>
    internal float[] Next() => _next ??= new float[Leaf!.Length];

    /// <summary>The numbers in Next are the numbers from here on. The old array is used for the ones after them.</summary>
    internal void TakeNext() => (Data, _next) = (_next, Data == _kept ? null : Data);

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
            data[i] = _start switch
            {
                Start.Zeros => 0,
                Start.Ones => 1,
                _ => (random.NextSingle() * 2 - 1) * limit
            };
        Data = data;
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
        Data = data;
    }

    internal void ForgetShape()
    {
        if (Data is null)
            Leaf = null;
    }
}

/// <summary>Numbers that training improves.</summary>
public sealed class Weight(Start start = Start.Random) : Stored(start);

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
