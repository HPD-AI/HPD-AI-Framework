namespace HPD.ML.NeuralNetworks;

/// <summary>
/// What an operation is, beside what each engine does to compute it: how a gradient goes through it, and how several
/// devices compute it. The built-in ones and those of a user are of this one type.
/// </summary>
internal abstract class Operation(Op op)
{
    private static readonly Operation[] BuiltIn = Make();

    /// <summary>Which built-in one it is, or <see cref="Op.User"/>. Engines translate by it.</summary>
    public Op Op { get; } = op;

    /// <summary>How an error names it.</summary>
    public virtual string Name => Op.ToString();

    /// <summary>Whether a gradient goes through it to anything it is computed from.</summary>
    public virtual bool HasGradient => true;

    /// <summary>Whether each number of the result only needs those at its own place, so it may take an input's memory.</summary>
    public virtual bool InPlace => false;

    /// <summary>Hands the gradient g of a node on to its inputs.</summary>
    public virtual void Gradient(Tensor node, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => throw new NotSupportedException($"{Name} has no gradient.");

    /// <summary>
    /// How the devices along one direction of a mesh compute a node, from what they hold of its inputs. A rule asks for
    /// nothing to move that does not have to.
    /// </summary>
    public virtual Way Plan(Tensor node, ReadOnlySpan<Entry> inputs)
        => throw new NotSupportedException($"{Name} does not say yet how several devices compute it.");

    /// <summary>
    /// The arguments of a node as one device of several runs it, on the inputs that it has: the node's own, unless one of
    /// them counts something along an axis that may be split.
    /// </summary>
    public virtual int[] ArgsOn(Tensor node, Tensor[] inputs) => node.Args;

    public static Operation Of(Op op)
        => BuiltIn[(int)op] ?? throw new ArgumentException($"{op} is not a built-in operation: each user's one is its own object.");

    private static Operation[] Make()
    {
        var all = new Operation[Enum.GetValues<Op>().Length];
        Operation[] made =
        [
            new Outside(Op.Input), new Outside(Op.Weight), new Given(Op.Fill), new Given(Op.Constant),
            new Addition(Op.Add), new Addition(Op.Subtract), new Multiplication(), new Division(), new ScalarProduct(),
            new Exponential(), new Logarithm(), new SquareRoot(), new SigmoidCurve(), new HyperbolicTangent(), new Rectifier(),
            new Cosine(), new Sine(), new Raising(), new Selection(), new Widening(),
            new Comparison(Op.IsPositive), new Comparison(Op.IsEqual), new Comparison(Op.Round),
            new Total(), new Largest(), new Repeating(), new Reshaping(), new Permutation(), new Slicing(), new Padding(),
            new RunningSum(), new ClassLosses(), new ClassLossGradients(),
            new MatrixProduct(), new TransposedProduct(), new ByteProduct(), new Attention(),
            new Convolution(), new ConvolutionInput(), new ConvolutionWeight(), new MaximumPool(), new MaximumPoolBack(),
            new Lookup(), new Scattering(), new Writing(), new Searching(Op.FirstAt), new Searching(Op.Order), new Looping(),
            new BetweenDevice(Op.Move), new BetweenDevice(Op.Clear)
        ];
        foreach (var operation in made)
            all[(int)operation.Op] = operation;
        return all;
    }
}

/// <summary>A number that comes from outside: an input of a step, or a weight. A planner settles these first.</summary>
internal sealed class Outside(Op op) : Operation(op);

/// <summary>Numbers that the step itself holds, the same on every device.</summary>
internal sealed class Given(Op op) : Operation(op)
{
    public override Way Plan(Tensor node, ReadOnlySpan<Entry> inputs) => Way.Whole(node);
}

/// <summary>What <see cref="Planner"/> puts into a program. It is never planned or differentiated itself.</summary>
internal sealed class BetweenDevice(Op op) : Operation(op);
