namespace HPD.ML.NeuralNetworks;

/// <summary>Sum or Max over some axes, which may stay with the size 1 or go away.</summary>
internal abstract class Reduction(Op op) : Operation(op)
{
    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        var x = t.Inputs[0];
        var entry = inputs[0];
        if (entry.Holds == Holds.Partial && Op == Op.Sum)
            return new(Use.Partial, Use.Partial);
        if (entry.Holds != Holds.Split)
            return Way.Whole(t);
        if (t.Args.Contains(entry.Axis))
            // Each device adds up its share. The largest of parts would be no part of the largest.
            return Op == Op.Sum ? new(Use.Partial, Use.Split(entry.Axis)) : Way.Whole(t);

        // The split axis stays: where is it in the result?
        int before = entry.Axis - t.Args.Count(a => a < entry.Axis);
        int[] left = [.. x.Sizes.Where((_, d) => !t.Args.Contains(d))];
        return Reshaping.Moved(left, before, t.Sizes) is { } axis ? new(Use.Split(axis), Use.Split(entry.Axis)) : Way.Whole(t);
    }
}

internal sealed class Total() : Reduction(Op.Sum)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => Tensor.Expand(g, t.Inputs[0].Sizes));
}

internal sealed class Largest() : Reduction(Op.Max)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        // Numbers that share the first place share the gradient.
        var a = t.Inputs[0];
        var top = 1f - (t > a);
        add(a, () => top / Tensor.Sum(top, t.Args) * g);
    }
}

internal sealed class Repeating() : Operation(Op.Broadcast)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var a = t.Inputs[0];
        int[] repeated = [.. Enumerable.Range(0, a.Sizes.Length).Where(i => a.Sizes[i] != t.Sizes[i])];
        add(a, () => Tensor.Sum(g, repeated));
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        var entry = inputs[0];
        if (entry.Holds == Holds.Partial)
            return new(Use.Partial, Use.Partial);
        // An axis that is repeated has one number and was not split in any way that fits the result.
        return entry.Holds == Holds.Split && t.Inputs[0].Sizes[entry.Axis] == t.Sizes[entry.Axis]
            ? new(Use.Split(entry.Axis), Use.Split(entry.Axis))
            : Way.Whole(t);
    }
}

internal sealed class Reshaping() : Operation(Op.Reshape)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => Tensor.Reshape(g, t.Inputs[0].Sizes));

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        var entry = inputs[0];
        var (result, input) = entry.Holds switch
        {
            Holds.Partial => (Use.Partial, Use.Partial),
            Holds.Split when Moved(t.Inputs[0].Sizes, entry.Axis, t.Sizes) is { } axis => (Use.Split(axis), Use.Split(entry.Axis)),
            _ => (Use.Whole, Use.Whole)
        };
        // Inputs after the first are only waited for (Tensor.After), and are left as they are.
        var each = new Use[inputs.Length];
        Array.Fill(each, Use.Kept);
        each[0] = input;
        return new(result, each);
    }

    /// <summary>
    /// The axis of the other shape along which the same numbers lie as along this one, or null if there is none. It is
    /// the one with as many numbers in front of it. Whether a cut of the one is a cut of the other, the planner sees.
    /// </summary>
    public static int? Moved(int[] from, int axis, int[] to)
    {
        long before = 1;
        for (int d = 0; d < axis; d++)
            before *= from[d];
        long inFront = 1;
        for (int d = 0; d < to.Length; d++)
        {
            if (inFront == before && to[d] > 1)
                return d;
            inFront *= to[d];
        }
        return null;
    }
}

internal sealed class Permutation() : Operation(Op.Permute)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        int[] back = [.. Enumerable.Range(0, t.Args.Length).OrderBy(i => t.Args[i])];
        add(t.Inputs[0], () => Tensor.Permute(g, back));
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        var entry = inputs[0];
        return entry.Holds switch
        {
            Holds.Partial => new(Use.Partial, Use.Partial),
            Holds.Split => new(Use.Split(Array.IndexOf(t.Args, entry.Axis)), Use.Split(entry.Axis)),
            _ => Way.Whole(t)
        };
    }
}

/// <summary>One whose first argument is an axis along which a number needs numbers from other places.</summary>
internal abstract class AlongAxis(Op op) : Operation(op)
{
    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        var entry = inputs[0];
        // Parts of a sum may be cut and moved apart, and running sums of them are parts too.
        if (entry.Holds == Holds.Partial)
            return new(Use.Partial, Use.Partial);
        // Along the split axis, a device does not have the numbers it would need.
        return entry.Holds == Holds.Split && entry.Axis != t.Args[0]
            ? new(Use.Split(entry.Axis), Use.Split(entry.Axis))
            : Way.Whole(t);
    }
}

internal sealed class Slicing() : AlongAxis(Op.Slice)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var a = t.Inputs[0];
        int after = a.Sizes[t.Args[0]] - t.Args[1] - t.Sizes[t.Args[0]];
        add(a, () => Tensor.Pad(g, t.Args[0], t.Args[1], after));
    }
}

internal sealed class Padding() : AlongAxis(Op.Pad)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => Tensor.Slice(g, t.Args[0], t.Args[1], t.Inputs[0].Sizes[t.Args[0]]));
}

internal sealed class RunningSum() : AlongAxis(Op.CumSum)
{
    // A number is part of all sums from its own on: the same sum from the other end.
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var a = t.Inputs[0];
        add(a, () => new Tensor(Op.CumSum, a.Sizes, [g], [t.Args[0], 1 - t.Args[1]]));
    }
}
