namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Your C# for an operation, and what it means: every GPU version has to give its numbers. It reads its inputs and writes
/// every number of the output. It may be run by several threads at once, so it keeps nothing between calls.
/// </summary>
public delegate void ProcessorCode(in OperationCall call);

/// <summary>
/// How the gradient goes through an operation: of each input, the gradient of the loss for it, or null where there is none.
/// It is written with the operations of <see cref="Tensor"/>.
/// </summary>
/// <param name="output">What the operation gave.</param>
/// <param name="gradient">The gradient of the loss for that.</param>
public delegate Tensor?[] GradientRule(IReadOnlyList<Tensor> inputs, Tensor output, Tensor gradient);

/// <summary>The numbers of one call of <see cref="ProcessorCode"/>, one row after another.</summary>
public readonly ref struct OperationCall
{
    private readonly ReadOnlySpan<float> _a, _b, _c, _d;
    private readonly string _names;
    private readonly ReadOnlySpan<int> _sizes;

    internal OperationCall(
        ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> c, ReadOnlySpan<float> d, Span<float> output,
        string names, ReadOnlySpan<int> sizes)
    {
        _a = a;
        _b = b;
        _c = c;
        _d = d;
        Output = output;
        _names = names;
        _sizes = sizes;
    }

    public ReadOnlySpan<float> Input(int index) => index switch
    {
        0 => _a, 1 => _b, 2 => _c, 3 => _d,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public Span<float> Output { get; }

    /// <summary>
    /// How large the axis with this name is in this call. The rows may be given to it in parts, so take it from here and
    /// not from the step.
    /// </summary>
    public int Size(char axis) => _names.IndexOf(axis) is >= 0 and var at
        ? _sizes[at]
        : throw new ArgumentException($"The shape of the operation has no axis '{axis}'.");
}

/// <summary>
/// The code of an operation for a GPU. It has to give what the processor code gives.
/// </summary>
/// <param name="Source">
/// In CUDA, a source with a function <c>extern "C" __global__ void kernel(...)</c>. Its parameters are a
/// <c>const float*</c> for each input, a <c>float*</c> for the output, and then an <c>int</c> for each axis, in the order in
/// which the shape first names them.
/// </param>
/// <para>
/// In Metal, the body of the kernel alone, as MLX takes it: the inputs are <c>input0</c>, <c>input1</c> and so on, the
/// output is <c>output</c>, each axis of the shape is a constant <c>int</c> of its own name, and where a thread is comes from
/// Metal's attributes, such as <c>thread_position_in_grid</c>. The number of threads is not rounded up.
/// </para>
/// </param>
/// <param name="Threads">
/// The axes whose sizes, multiplied, are how many threads are wanted, such as "rn". The number launched is that rounded
/// up to whole groups, so the code checks its bounds.
/// </param>
public sealed record GpuCode(string Source, string Threads)
{
    /// <summary>How many threads are in a group.</summary>
    public int Group { get; init; } = 256;

    /// <summary>In Metal, functions that stand before the kernel, which its body uses.</summary>
    public string Header { get; init; } = "";
}

/// <summary>
/// An operation of your own. Declare it once, then use it in a model like a built-in one:
/// <code>
/// var rowDot = new TensorOperation("row_dot", "rk, rk -> r", Cpu, Gradient, adds: "k");
/// var y = rowDot.Apply(a, b);
/// </code>
/// </summary>
public sealed class TensorOperation
{
    /// <summary>Said where there is no gradient: a small change of an input changes nothing, or nothing trains through it.</summary>
    public static readonly GradientRule NoGradient = (inputs, _, _) => new Tensor?[inputs.Count];

    internal UserOperation Operation { get; }

    /// <param name="name">How errors name it.</param>
    /// <param name="shape">
    /// A letter for each axis of each input and of the output, such as "rk, rk -> r". Axes with one letter have one size.
    /// Every letter of the output is one of an input.
    /// </param>
    /// <param name="cpu">Your code.</param>
    /// <param name="gradient">How the gradient goes through, or <see cref="NoGradient"/>.</param>
    /// <param name="adds">
    /// The axes along which parts of the work add up: with such an axis cut in two, the two results add up to the whole one.
    /// An axis of the output needs no naming: cut there, the results lie side by side. Every other axis is given whole.
    /// <see cref="Check"/> tries both.
    /// </param>
    /// <param name="cuda">The code for an NVIDIA GPU, or null if there is none: a step that runs there is then refused.</param>
    public TensorOperation(
        string name, string shape, ProcessorCode cpu, GradientRule gradient, string adds = "", GpuCode? cuda = null,
        GpuCode? metal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(cpu);
        ArgumentNullException.ThrowIfNull(gradient);
        var read = OperationShape.Read(shape, adds);
        foreach (var code in new[] { cuda, metal })
        {
            if (code is null)
                continue;
            ArgumentException.ThrowIfNullOrWhiteSpace(code.Source);
            if (string.IsNullOrEmpty(code.Threads) || code.Threads.Any(c => !read.Names.Contains(c)))
                throw new ArgumentException($"The threads of {name}'s GPU code are \"{code.Threads}\". Name axes of its shape, \"{shape}\".");
            if (code.Group is < 1 or > 1024)
                throw new ArgumentException($"A group of threads has from 1 to 1024, not {code.Group}.");
        }
        Operation = new(name, read, cpu, gradient, cuda, metal);
    }

    public string Name => Operation.Name;

    /// <summary>The result of the operation on these, which a step then computes.</summary>
    public Tensor Apply(params Tensor[] inputs)
    {
        int[] sizes = Operation.Shape.Output(Name, inputs);
        return new(Operation, sizes, [.. inputs]);
    }

    /// <summary>
    /// Tries the declaration on made-up numbers, and throws with everything that is wrong: the code writes every number of
    /// the output and the same ones each time, the gradient gives the measured slope, the axes that may be cut give the
    /// numbers of the whole, and the installed engine, such as a GPU with its code, gives what the processor code gives.
    /// Run it in a test.
    /// </summary>
    /// <param name="numbers">A number for an input, such as positive ones for a logarithm. By default from -1 to 1.</param>
    /// <param name="seed">Another one tries other numbers.</param>
    public void Check(Func<Random, float>? numbers = null, int seed = 0)
        => OperationCheck.Run(this, numbers ?? (random => random.NextSingle() * 2 - 1), seed);
}

/// <summary>The axes of the inputs and of the output, each with a letter.</summary>
internal sealed record OperationShape(string[] Inputs, string Result, string Adds)
{
    /// <summary>Every letter once, in the order of their first use.</summary>
    public string Names { get; } = new([.. string.Concat(Inputs).Distinct()]);

    public static OperationShape Read(string shape, string adds)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(adds);
        var sides = shape.Split("->");
        string[] inputs = sides.Length == 2 ? [.. sides[0].Split(',').Select(x => x.Trim())] : [];
        string result = sides.Length == 2 ? sides[1].Trim() : "";

        ArgumentException Wrong(string why) => new($"The shape \"{shape}\" {why} Write it like \"rk, kn -> rn\".");

        if (inputs.Length is < 1 or > 4 || result.Length == 0 || inputs.Any(x => x.Length == 0))
            throw Wrong("needs one to four inputs and an output, each with at least one axis.");
        if (inputs.Append(result).Any(x => !x.All(char.IsAsciiLetter) || x.Distinct().Count() != x.Length))
            throw Wrong("needs a different letter for each axis of an input or the output.");
        if (result.FirstOrDefault(c => !inputs.Any(x => x.Contains(c))) is var unknown and not '\0')
            throw Wrong($"has '{unknown}' in the output, but no input gives its size.");
        if (adds.FirstOrDefault(c => result.Contains(c) || !inputs.Any(x => x.Contains(c))) is var other and not '\0')
            throw new ArgumentException($"'{other}' cannot be an axis that adds up: that is one of an input that the output does not have.");
        return new(inputs, result, adds);
    }

    /// <summary>The sizes of the output, having seen that the inputs fit.</summary>
    public int[] Output(string name, IReadOnlyList<Tensor> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count != Inputs.Length)
            throw new ArgumentException($"{name} takes {Inputs.Length} inputs, not {inputs.Count}.");
        Span<int> sizes = stackalloc int[Names.Length];
        for (int i = 0; i < inputs.Count; i++)
        {
            var x = inputs[i];
            if (x.Sizes.Length != Inputs[i].Length)
                throw new ArgumentException($"Input {i} of {name} has the axes \"{Inputs[i]}\", so it cannot be {x}.");
            if (x.Type != ElementType.Float32)
                throw new ArgumentException($"{name} takes floats, and input {i} is stored as {x.Type}.");
            for (int d = 0; d < x.Sizes.Length; d++)
            {
                int at = Names.IndexOf(Inputs[i][d]);
                if (sizes[at] != 0 && sizes[at] != x.Sizes[d])
                    throw new ArgumentException(
                        $"In {name}, '{Inputs[i][d]}' is {sizes[at]} in one input and {x.Sizes[d]} in input {i}, {x}.");
                sizes[at] = x.Sizes[d];
            }
        }
        var result = new int[Result.Length];
        for (int d = 0; d < result.Length; d++)
            result[d] = sizes[Names.IndexOf(Result[d])];
        return result;
    }
}

/// <summary>A user's operation as the rest of the library sees one: the same kind of object as each built-in one.</summary>
internal sealed class UserOperation(string name, OperationShape shape, ProcessorCode cpu, GradientRule gradient, GpuCode? cuda, GpuCode? metal)
    : Operation(Op.User)
{
    public GpuCode? Cuda => cuda;

    public GpuCode? Metal => metal;

    public override string Name => name;

    public OperationShape Shape => shape;

    public ProcessorCode Cpu => cpu;

    public override bool HasGradient => gradient != TensorOperation.NoGradient;

    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var parts = gradient(t.Inputs, t, g);
        if (parts is null || parts.Length != t.Inputs.Length)
            throw new ArgumentException($"The gradient of {name} gives {parts?.Length ?? 0} values, one for each of {t.Inputs.Length} inputs is needed.");
        for (int i = 0; i < parts.Length; i++)
        {
            var (x, part) = (t.Inputs[i], parts[i]);
            if (part is not null)
                add(x, () => part.Sizes.SequenceEqual(x.Sizes)
                    ? part
                    : throw new ArgumentException($"The gradient of {name} for input {i}, {x}, is {part}. It must have the same shape."));
            else if (needed(x))
                throw new NotSupportedException($"The gradient of {name} gives none for input {i}, which the loss changes with through it.");
        }
    }

    /// <summary>
    /// By the declaration: an axis of the output keeps the parts that an input has of it, and one that adds up gives parts
    /// of a sum. In every other case all is whole.
    /// </summary>
    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        for (int i = 0; i < t.Inputs.Length; i++)
        {
            if (planner.At(t.Inputs[i]) is not { Kind: SpreadKind.Split } split)
                continue;
            char axis = shape.Inputs[i][split.Axis];
            int inResult = shape.Result.IndexOf(axis);
            if ((inResult < 0 && !shape.Adds.Contains(axis)) || !planner.CanShare(t.Inputs[i].Sizes[split.Axis]))
                continue;

            // Every input that has this axis is cut along it, and the others are whole.
            Tensor[] inputs = [.. t.Inputs.Select((x, j)
                => shape.Inputs[j].IndexOf(axis) is >= 0 and var d ? planner.SplitOn(x, d) : planner.Whole(x))];
            return inResult >= 0
                ? (Planner.Again(t, planner.Shared(t.Sizes, inResult), inputs), Layout.Split(inResult))
                : (Planner.Again(t, t.Sizes, inputs), Layout.Partial);
        }
        return planner.AllWhole(t);
    }
}
