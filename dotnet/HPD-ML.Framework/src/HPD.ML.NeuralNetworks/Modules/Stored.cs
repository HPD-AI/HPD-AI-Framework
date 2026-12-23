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

    private protected Stored(Start start) => _start = start;

    /// <summary>Stands for the numbers in a recorded step, or null while the shape is not known.</summary>
    internal Tensor? Leaf { get; private set; }

    /// <summary>The numbers. An array in here is never changed, only replaced by another.</summary>
    internal float[]? Data { get; set; }

    /// <summary>The numbers in this shape, which must be the same every time.</summary>
    public Tensor Of(params int[] shape)
    {
        if (Leaf is null)
        {
            Leaf = new Tensor(Op.Weight, [.. shape]);
            Recording.Current?.Shaped(this);
        }
        return Leaf.Sizes.SequenceEqual(shape)
            ? Recording.Current?.Read(this) ?? Leaf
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
        if (!Leaf.Sizes.SequenceEqual(shape) || data.Length != Leaf.Length)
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
