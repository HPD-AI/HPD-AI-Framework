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
                planner._planned[step] = planner.Step(step);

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
            var value = layout.Kind == Kind.Split ? planner.SplitOn(update.Value, layout.Axis) : planner.Whole(update.Value);
            updates[i] = update with { Value = value, Rows = update.Rows is { } r ? planner.Whole(r) : null };
        }
        return (new Graph(inputs, outputs, weights, updates), split);
    }

    /// <summary>The value with all its numbers on every device.</summary>
    private Tensor Whole(Tensor original)
    {
        var (value, layout) = _planned[original];
        if (layout.Kind == Kind.Whole)
            return value;
        if (!_whole.TryGetValue(original, out var whole))
            _whole[original] = whole = layout.Kind == Kind.Partial
                ? new Tensor(Op.AddUp, value.Sizes, [value]) { Type = value.Type }
                : new Tensor(Op.Gather, original.Sizes, [value], [layout.Axis]) { Type = value.Type };
        return whole;
    }

    /// <summary>The value split along this axis, whose size the devices must be able to share evenly.</summary>
    private Tensor SplitOn(Tensor original, int axis)
    {
        var (value, layout) = _planned[original];
        if (layout == Layout.Split(axis))
            return value;
        int[] sizes = Shared(original.Sizes, axis);
        // A number that is everywhere the same needs no cutting.
        return original.Op == Op.Fill
            ? Tensor.Fill(original.Value, sizes)
            : new Tensor(Op.Share, sizes, [Whole(original)], [axis]) { Type = value.Type };
    }

    private int[] Shared(int[] sizes, int axis)
    {
        if (sizes[axis] % _devices != 0)
            throw new InvalidOperationException($"{Tensor.Describe(sizes)} cannot be shared evenly among {_devices} devices.");
        int[] shared = [.. sizes];
        shared[axis] /= _devices;
        return shared;
    }

    private Layout At(Tensor original) => _planned[original].Layout;

    /// <summary>The same operation on other inputs.</summary>
    private static Tensor Again(Tensor step, int[] sizes, Tensor[] inputs, int[]? args = null)
        => step.Resized(sizes, inputs, args ?? step.Args);

    /// <summary>With every input whole, and so is what comes out.</summary>
    private (Tensor, Layout) AllWhole(Tensor step)
        => (Again(step, step.Sizes, [.. step.Inputs.Select(Whole)]), Layout.Whole);

    private (Tensor, Layout) Step(Tensor t)
    {
        switch (t.Op)
        {
            case Op.Add or Op.Subtract or Op.Multiply or Op.Divide or Op.Scale or Op.Exp or Op.Log or Op.Sqrt or Op.Sigmoid
                or Op.Tanh or Op.Relu or Op.IsPositive or Op.Cos or Op.Sin or Op.Round or Op.Power or Op.IsEqual or Op.Select
                or Op.Widen:
                return EachNumber(t);
            case Op.Sum or Op.Max:
                return Over(t);
            case Op.Reshape:
                return Reshaped(t);
            case Op.Broadcast:
                return At(t.Inputs[0]) is { Kind: Kind.Split } cut
                    ? (Again(t, Shared(t.Sizes, cut.Axis), [_planned[t.Inputs[0]].Value]), cut)
                    : AllWhole(t);
            case Op.Permute:
            {
                var (value, layout) = _planned[t.Inputs[0]];
                if (layout.Kind == Kind.Split)
                    layout = Layout.Split(Array.IndexOf(t.Args, layout.Axis));
                return (Again(t, [.. t.Args.Select(a => value.Sizes[a])], [value]), layout);
            }
            case Op.Slice or Op.Pad or Op.CumSum:
            {
                var (value, layout) = _planned[t.Inputs[0]];
                // Along the split axis, a device does not have the numbers it would need.
                if (layout.Kind == Kind.Split && layout.Axis == t.Args[0])
                    return AllWhole(t);
                // Parts of a sum may be cut and moved apart, but running sums of them are parts too.
                int[] sizes = layout.Kind == Kind.Split ? Shared(t.Sizes, layout.Axis) : t.Sizes;
                return (Again(t, sizes, [value]), layout);
            }
            case Op.MatMul:
                return Product(t);
            case Op.MatMulTransposed:
                return At(t.Inputs[0]) is { Kind: Kind.Split } queries && queries.Axis < t.Sizes.Length - 1
                    ? (Again(t, Shared(t.Sizes, queries.Axis), [_planned[t.Inputs[0]].Value, Whole(t.Inputs[1])]), queries)
                    : AllWhole(t);
            case Op.Conv or Op.ConvInput or Op.ByteMatMul:
                return Rows(t);
            case Op.ConvWeight:
            {
                // The gradient for the filters adds up over the images.
                if (At(t.Inputs[0]) != Layout.Split(0) && At(t.Inputs[1]) != Layout.Split(0))
                    return AllWhole(t);
                return (Again(t, t.Sizes, [SplitOn(t.Inputs[0], 0), SplitOn(t.Inputs[1], 0)]), Layout.Partial);
            }
            case Op.MaxPool or Op.MaxPoolBack:
            {
                if (t.Inputs.Select(At).FirstOrDefault(l => l is { Kind: Kind.Split, Axis: < 2 }) is not { Kind: Kind.Split } images)
                    return AllWhole(t);
                return (Again(t, Shared(t.Sizes, images.Axis), [.. t.Inputs.Select(x => SplitOn(x, images.Axis))]), images);
            }
            case Op.Take:
            {
                // Each device has some of the numbers of every line of the table.
                if (At(t.Inputs[0]) is { Kind: Kind.Split, Axis: 1 } part && At(t.Inputs[1]).Kind == Kind.Whole
                    && t.Sizes.Length == 2)
                    return (Again(t, Shared(t.Sizes, 1), [_planned[t.Inputs[0]].Value, Whole(t.Inputs[1])]), part);
                // The rows that are picked, and the whole table they are picked from.
                if (At(t.Inputs[1]) is not { Kind: Kind.Split } picked)
                    return AllWhole(t);
                return (Again(t, Shared(t.Sizes, picked.Axis), [Whole(t.Inputs[0]), _planned[t.Inputs[1]].Value]), picked);
            }
            case Op.AddAt:
            {
                // Lines added into a table: each device adds its own, and the tables are parts of the sum.
                Tensor lines = t.Inputs[0], ids = t.Inputs[1];
                if (At(lines) == Layout.Split(1) && At(ids).Kind == Kind.Whole && t.Sizes.Length == 2)
                    return (Again(t, Shared(t.Sizes, 1), [_planned[lines].Value, Whole(ids)]), Layout.Split(1));
                if ((At(lines) != Layout.Split(0) && At(ids) != Layout.Split(0)) || lines.Sizes[0] != ids.Sizes[0])
                    return AllWhole(t);
                return (Again(t, t.Sizes, [SplitOn(lines, 0), SplitOn(ids, 0)]), Layout.Partial);
            }
            case Op.Attend:
            {
                // Each row attends to itself. With what was there before, as when a text is written, all is whole.
                if (t.Inputs.Length != 3 || At(t.Inputs[0]) is not { Kind: Kind.Split } rows || rows.Axis >= t.Sizes.Length - 2)
                    return AllWhole(t);
                return (Again(t, Shared(t.Sizes, rows.Axis), [.. t.Inputs.Select(x => SplitOn(x, rows.Axis))]), rows);
            }
            case Op.Fill or Op.Constant or Op.While or Op.Put or Op.FirstAt or Op.Order:
                return AllWhole(t);
            default:
                throw new NotSupportedException($"{t.Op} does not say yet how several devices compute it.");
        }
    }

    // Each number of the result comes from the numbers at the same place.
    private (Tensor, Layout) EachNumber(Tensor t)
    {
        // Parts of a sum stay parts when parts are added, and when a single one is scaled, such as a loss.
        bool parts = t.Op switch
        {
            Op.Add or Op.Subtract => t.Inputs.All(x => At(x).Kind == Kind.Partial),
            Op.Scale => t.Length == 1 && At(t.Inputs[0]).Kind == Kind.Partial,
            _ => false
        };
        if (parts)
            return (Again(t, t.Sizes, [.. t.Inputs.Select(x => _planned[x].Value)]), Layout.Partial);

        if (t.Inputs.Select(At).FirstOrDefault(l => l.Kind == Kind.Split) is { Kind: Kind.Split } split)
            return (Again(t, Shared(t.Sizes, split.Axis), [.. t.Inputs.Select(x => SplitOn(x, split.Axis))]), split);
        return AllWhole(t);
    }

    // Sum or Max over some axes, which may stay with the size 1 or go away.
    private (Tensor, Layout) Over(Tensor t)
    {
        var x = t.Inputs[0];
        var (value, layout) = _planned[x];
        int[] reduced = [.. value.Sizes.Where((_, d) => !t.Args.Contains(d))];
        if (layout.Kind == Kind.Partial && t.Op == Op.Sum)
            return (Again(t, t.Sizes, [value]), Layout.Partial);
        if (layout.Kind != Kind.Split)
            return AllWhole(t);
        if (t.Args.Contains(layout.Axis))
            // Each device adds up its share. The largest of parts would be no part of the largest.
            return t.Op == Op.Sum ? (Again(t, t.Sizes, [value]), Layout.Partial) : AllWhole(t);

        // The split axis stays: where is it in the result?
        int before = layout.Axis - t.Args.Count(a => a < layout.Axis);
        int[] whole = [.. x.Sizes.Where((_, d) => !t.Args.Contains(d))];
        return Moved(whole, before, t.Sizes) is { } axis
            ? (Again(t, Shared(t.Sizes, axis), [value]), Layout.Split(axis))
            : AllWhole(t);
    }

    private (Tensor, Layout) Reshaped(Tensor t)
    {
        var x = t.Inputs[0];
        var (value, layout) = _planned[x];
        if (layout.Kind == Kind.Partial)
            return (Again(t, t.Sizes, [value]), layout);
        if (layout.Kind == Kind.Split && Moved(x.Sizes, layout.Axis, t.Sizes) is { } axis)
            return (Again(t, Shared(t.Sizes, axis), [value]), Layout.Split(axis));
        return AllWhole(t);
    }

    /// <summary>
    /// The axis of the other shape along which the same numbers are split as along this one, or null if there is none. It
    /// is the one with as many numbers in front of it, if the devices can share it evenly.
    /// </summary>
    private int? Moved(int[] from, int axis, int[] to)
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

    private (Tensor, Layout) Product(Tensor t)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        int n = t.Sizes.Length;
        Layout left = At(a), right = At(b);

        // Split along the axis that is summed away: each device has a part of every sum.
        bool leftSummed = left.Kind == Kind.Split && left.Axis == a.Sizes.Length - 1;
        bool rightSummed = right.Kind == Kind.Split && right.Axis == b.Sizes.Length - 2;
        // Where the other is already split the other way, the split one is put together, and each keeps its part.
        if (leftSummed && right == Layout.Split(n - 1))
            return (Again(t, Shared(t.Sizes, n - 1), [Whole(a), _planned[b].Value]), right);
        if (rightSummed && left == Layout.Split(n - 2))
            return (Again(t, Shared(t.Sizes, n - 2), [_planned[a].Value, Whole(b)]), left);
        if (leftSummed || rightSummed)
            return (Again(t, t.Sizes, [SplitOn(a, a.Sizes.Length - 1), SplitOn(b, b.Sizes.Length - 2)]), Layout.Partial);

        // Split along the rows of the left or the columns of the right: each device has some of them.
        if (left == Layout.Split(n - 2))
            return (Again(t, Shared(t.Sizes, n - 2), [_planned[a].Value, Whole(b)]), left);
        if (right == Layout.Split(n - 1))
            return (Again(t, Shared(t.Sizes, n - 1), [Whole(a), _planned[b].Value]), right);

        // Split along an axis in front of the matrices, which both must then be.
        var lead = left.Kind == Kind.Split && left.Axis < n - 2 ? left : right.Kind == Kind.Split && right.Axis < n - 2 ? right : default;
        if (lead.Kind == Kind.Split && a.Sizes[lead.Axis] == t.Sizes[lead.Axis] && b.Sizes[lead.Axis] == t.Sizes[lead.Axis])
            return (Again(t, Shared(t.Sizes, lead.Axis), [SplitOn(a, lead.Axis), SplitOn(b, lead.Axis)]), lead);
        return AllWhole(t);
    }

    // An operation whose first input has rows that are each computed alone, with the others whole.
    private (Tensor, Layout) Rows(Tensor t)
    {
        if (At(t.Inputs[0]) != Layout.Split(0))
            return AllWhole(t);
        Tensor[] inputs = [_planned[t.Inputs[0]].Value, .. t.Inputs.Skip(1).Select(Whole)];
        return (Again(t, Shared(t.Sizes, 0), inputs), Layout.Split(0));
    }

    /// <summary>How the numbers of a value are spread over the devices.</summary>
    private readonly record struct Layout(Kind Kind, int Axis)
    {
        public static Layout Whole => default;

        /// <summary>Each device has its share of one axis, in the order of the devices.</summary>
        public static Layout Split(int axis) => new(Kind.Split, axis);

        /// <summary>Each device has a part of every number, and their sum is the number.</summary>
        public static Layout Partial => new(Kind.Partial, 0);
    }

    private enum Kind { Whole, Split, Partial }
}
