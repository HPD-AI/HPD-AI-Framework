namespace HPD.ML.NeuralNetworks;

/// <summary>Turns a recorded computation into something that runs. Users never see which one does it.</summary>
internal interface IEngine
{
    /// <summary>On how many devices it can run one program together.</summary>
    int Devices { get; }

    /// <summary>How many bytes a device has for numbers, or null where the engine cannot say.</summary>
    long? MemoryLimit(int device) => null;

    /// <summary>
    /// For an engine that takes weights kept in the computer's memory to the device only near where they are used: the
    /// fewest bytes of them that it has on a device at once, if a step needs no more for one operation (see
    /// <see cref="Stretch"/>). Null for an engine that has them there for the whole run, or has one memory only.
    /// </summary>
    long? HostWindow => null;

    /// <param name="plan">
    /// What to compute, and on which devices. A <see cref="Graph"/> alone is a plan of one program on one device.
    /// </param>
    ICompiled Compile(Plan plan);

    /// <summary>
    /// A new value that lasts from one run to the next, in the engine's memory or on its device. It belongs to no
    /// program, so that the programs of several steps, such as those for batches of two sizes, work on the same weights.
    /// </summary>
    /// <param name="length">How many numbers it holds.</param>
    IHeldValue Hold(ElementType type, int length);
}

internal interface ICompiled
{
    Graph Graph { get; }

    /// <summary>
    /// Once: takes the weights that will not change, in the form they are stored, so that they can be packed, reordered
    /// or sent to a device. All other weights of the graph are given to every run as held values.
    /// </summary>
    IPrepared Prepare(Weights frozen);
}

/// <summary>Ready to run, many times. Several threads may run it at once, each with its own <see cref="Held"/>.</summary>
internal interface IPrepared : IDisposable
{
    Graph Graph { get; }

    /// <summary>A place for one caller's held values: one for each of <see cref="Graph.Weights"/>.</summary>
    Held Hold();

    /// <summary>
    /// Takes an array for each graph input, and the held values, and fills an array for each output. The arrays of the
    /// outputs must be other ones than those of the inputs; if it fails, they may be half filled. When all of it has
    /// succeeded, and only then, the held values change as <see cref="Graph.Updates"/> says, except those whose guard is
    /// not finite. A held value of an update
    /// that may be done in place is lost if the run fails: all of its numbers are then 0. That of an update with
    /// <see cref="Update.Donate"/> may be lost too, if the engine took its memory: reading it then throws.
    /// </summary>
    /// <remarks>It makes no arrays that grow with the size of the numbers: training would leave them behind at every step.</remarks>
    void Run(IReadOnlyList<float[]> inputs, Held held, float[][] outputs);

    /// <summary>Which kernel was taken for each operation.</summary>
    IReadOnlyList<(Tensor Node, string Kernel)> Kernels { get; }
}

/// <summary>A value that an engine holds. It is used by one thread at a time, or read by several.</summary>
internal interface IHeldValue
{
    ElementType Type { get; }

    /// <summary>How many numbers it holds.</summary>
    int Length { get; }

    /// <summary>Puts these numbers in. The engine may go on using their memory, but never writes over it.</summary>
    void Write(StoredWeight numbers);

    /// <summary>All its numbers are 0 from here on. It makes no new arrays when done again and again.</summary>
    void Clear();

    /// <summary>What it holds now.</summary>
    /// <param name="keep">
    /// Whether the numbers must stay as they are. If not, a later run may write over the memory of what this gives.
    /// </param>
    StoredWeight Read(bool keep);
}

/// <summary>The held values that one caller gives to a prepared program, in the order of <see cref="Graph.Weights"/>.</summary>
internal sealed class Held(int count)
{
    private readonly IHeldValue?[] _values = new IHeldValue?[count];

    public int Count => _values.Length;

    /// <summary>Stays empty for a frozen weight.</summary>
    public IHeldValue? this[int weight]
    {
        get => _values[weight];
        set => _values[weight] = value;
    }
}

internal static class Engine
{
    private static readonly IEngine BuiltIn = new CpuEngine();
    private static IEngine _current = BuiltIn;
    private static readonly AsyncLocal<IEngine?> Here = new();

    /// <summary>The built-in engine, or that of the engine package that is installed.</summary>
    public static IEngine Current => Here.Value ?? Volatile.Read(ref _current);

    /// <summary>Another engine for what this thread of work does until the result is disposed, so that a test can try one.</summary>
    public static IDisposable Use(IEngine engine)
    {
        var before = Here.Value;
        Here.Value = engine;
        return new Back(before);
    }

    private sealed class Back(IEngine? before) : IDisposable
    {
        public void Dispose() => Here.Value = before;
    }

    /// <summary>Takes the place of the built-in engine. One program has one: of another type it is refused.</summary>
    public static void Install(IEngine engine)
    {
        var before = Interlocked.CompareExchange(ref _current, engine, BuiltIn);
        if (before != BuiltIn && before.GetType() != engine.GetType())
            throw new InvalidOperationException(
                $"Two engine packages are installed, with {before.GetType().Name} and {engine.GetType().Name}. Keep one of them.");
    }
}
