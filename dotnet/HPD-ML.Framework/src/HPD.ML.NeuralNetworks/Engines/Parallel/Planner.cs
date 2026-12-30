namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Turns a step into the program that each of several devices runs, all at once. Every value is on a device in one of
/// three ways (<see cref="Layout"/>), and every operation says which of them it can keep. Where it cannot, the numbers
/// are brought together first, so a plan gives the numbers that one device gives, up to the order of sums: what is split
/// decides how fast it is, never what comes out.
/// </summary>
internal sealed class Planner
{
    private readonly int _devices;
    private readonly Dictionary<Tensor, (Tensor Value, Layout Layout)> _planned = [];
    private readonly Dictionary<Tensor, Tensor> _whole = [];

    private Planner(int devices) => _devices = devices;

    /// <param name="graph">The step as one device runs it.</param>
    /// <param name="devices">How many devices run it together.</param>
    /// <param name="rows">
    /// How many rows a batch has. Every input with that many as its first size is split among the devices, if they can
    /// share them evenly. Else each device computes the whole step.
    /// </param>
    /// <param name="splits">
    /// For each weight, the axis along which each device holds its part, or -1. With any of them, the rows are not split:
    /// the devices then share the work within each row, and each computes the whole batch.
    /// </param>
    /// <returns>
    /// What each device runs: it gets, of each split input, its own share of the first axis, and all of the others and
    /// of the weights that are not split, and its part of each that is. It gives whole outputs, the same on every device,
    /// and new weights in the parts that the old ones were in.
    /// </returns>
    public static (Graph Graph, bool[] Split) Plan(Graph graph, int devices, int rows, int[]? splits = null)
    {
        bool model = devices > 1 && splits is not null && splits.Any(axis => axis >= 0);
        var planner = new Planner(devices);
        var split = new bool[graph.Inputs.Length];
        var inputs = new Tensor[graph.Inputs.Length];
        for (int i = 0; i < inputs.Length; i++)
        {
            var input = graph.Inputs[i];
            split[i] = devices > 1 && !model && input.Sizes.Length > 0 && input.Sizes[0] == rows && rows % devices == 0;
            inputs[i] = split[i] ? new Tensor(Op.Input, planner.Shared(input.Sizes, 0)) { Type = input.Type } : input;
            planner._planned[input] = (inputs[i], split[i] ? Layout.Split(0) : Layout.Whole);
        }
        var weights = new Tensor[graph.Weights.Length];
        for (int i = 0; i < weights.Length; i++)
        {
            var weight = graph.Weights[i];
            int axis = model ? splits![i] : -1;
            if (axis >= weight.Sizes.Length)
                throw new ArgumentException($"{weight} has no axis {axis} to split it along.");
            if (axis >= 0 && weight.Sizes[axis] % devices != 0)
                throw new ArgumentException(
                    $"A weight of {Tensor.Describe(weight.Sizes)} is split along axis {axis}, which {devices} devices cannot share " +
                    "evenly. Choose a size that they can, or do not split it.");
            weights[i] = axis < 0 ? weight : weight.Resized(planner.Shared(weight.Sizes, axis), weight.Inputs, weight.Args);
            planner._planned[weight] = (weights[i], axis < 0 ? Layout.Whole : Layout.Split(axis));
        }
        foreach (var step in graph.Steps)
            if (!planner._planned.ContainsKey(step))
                // What it takes to run a step belongs to the call that the step belongs to.
                using (ScopeExit.As(step))
                    planner._planned[step] = step.Operation.Plan(step, planner);

        Tensor[] outputs = [.. graph.Outputs.Select(planner.Whole)];
        var updates = new Update[graph.Updates.Length];
        for (int i = 0; i < updates.Length; i++)
        {
            var update = graph.Updates[i];
            var layout = planner.At(graph.Weights[update.Weight]);
            if (update.Rows is not null && layout == Layout.Split(0))
                throw new NotSupportedException(
                    "A table that is split by its rows cannot have single rows written. Split it by columns, or not at all.");
            // The new numbers are in the parts that the old ones are in.
            var value = layout.Kind == SpreadKind.Split ? planner.SplitOn(update.Value, layout.Axis) : planner.Whole(update.Value);
            updates[i] = update with { Value = value, Rows = update.Rows is { } r ? planner.Whole(r) : null };
        }
        return (new Graph(inputs, outputs, weights, updates), split);
    }

    /// <summary>The value with all its numbers on every device.</summary>
    public Tensor Whole(Tensor original)
    {
        var (value, layout) = _planned[original];
        if (layout.Kind == SpreadKind.Whole)
            return value;
        // Moving the numbers belongs to the call that made them, not to whichever reads them first.
        using var scope = ScopeExit.As(original);
        if (!_whole.TryGetValue(original, out var whole))
            _whole[original] = whole = layout.Kind == SpreadKind.Partial
                ? new Tensor(Op.AddUp, value.Sizes, [value]) { Type = value.Type }
                : new Tensor(Op.Gather, original.Sizes, [value], [layout.Axis]) { Type = value.Type };
        return whole;
    }

    /// <summary>The value split along this axis, whose size the devices must be able to share evenly.</summary>
    public Tensor SplitOn(Tensor original, int axis)
    {
        var (value, layout) = _planned[original];
        if (layout == Layout.Split(axis))
            return value;
        int[] sizes = Shared(original.Sizes, axis);
        using var scope = ScopeExit.As(original);
        // A number that is everywhere the same needs no cutting.
        return original.Op == Op.Fill
            ? Tensor.Fill(original.Value, sizes)
            : new Tensor(Op.Share, sizes, [Whole(original)], [axis]) { Type = value.Type };
    }

    /// <summary>The sizes of one device's share along an axis.</summary>
    public int[] Shared(int[] sizes, int axis)
    {
        if (sizes[axis] % _devices != 0)
            throw new InvalidOperationException($"{Tensor.Describe(sizes)} cannot be shared evenly among {_devices} devices.");
        int[] shared = [.. sizes];
        shared[axis] /= _devices;
        return shared;
    }

    /// <summary>Whether the devices can share this many evenly.</summary>
    public bool CanShare(int size) => size % _devices == 0;

    /// <summary>How the numbers of a value are spread over the devices.</summary>
    public Layout At(Tensor original) => _planned[original].Layout;

    /// <summary>What a device holds of a value, as it is spread.</summary>
    public Tensor Held(Tensor original) => _planned[original].Value;

    /// <summary>The same operation on other inputs.</summary>
    public static Tensor Again(Tensor step, int[] sizes, Tensor[] inputs, int[]? args = null)
        => step.Resized(sizes, inputs, args ?? step.Args);

    /// <summary>With every input whole, and so is what comes out.</summary>
    public (Tensor, Layout) AllWhole(Tensor step)
        => (Again(step, step.Sizes, [.. step.Inputs.Select(Whole)]), Layout.Whole);

    /// <summary>
    /// The axis of the other shape along which the same numbers are split as along this one, or null if there is none. It
    /// is the one with as many numbers in front of it, if the devices can share it evenly.
    /// </summary>
    public int? Moved(int[] from, int axis, int[] to)
    {
        long before = 1;
        for (int d = 0; d < axis; d++)
            before *= from[d];
        long inFront = 1;
        for (int d = 0; d < to.Length; d++)
        {
            if (inFront == before && to[d] % _devices == 0)
                return d;
            inFront *= to[d];
        }
        return null;
    }
}

/// <summary>How the numbers of a value are spread over the devices.</summary>
internal readonly record struct Layout(SpreadKind Kind, int Axis)
{
    public static Layout Whole => default;

    /// <summary>Each device has its share of one axis, in the order of the devices.</summary>
    public static Layout Split(int axis) => new(SpreadKind.Split, axis);

    /// <summary>Each device has a part of every number, and their sum is the number.</summary>
    public static Layout Partial => new(SpreadKind.Partial, 0);
}

internal enum SpreadKind { Whole, Split, Partial }
