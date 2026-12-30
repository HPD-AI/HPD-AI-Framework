namespace HPD.ML.NeuralNetworks;

/// <summary>Sum or Max over some axes, which may stay with the size 1 or go away.</summary>
internal abstract class Reduction(Op op) : Operation(op)
{
    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        var x = t.Inputs[0];
        var (value, layout) = (planner.Held(x), planner.At(x));
        if (layout.Kind == SpreadKind.Partial && Op == Op.Sum)
            return (Planner.Again(t, t.Sizes, [value]), Layout.Partial);
        if (layout.Kind != SpreadKind.Split)
            return planner.AllWhole(t);
        if (t.Args.Contains(layout.Axis))
            // Each device adds up its share. The largest of parts would be no part of the largest.
            return Op == Op.Sum ? (Planner.Again(t, t.Sizes, [value]), Layout.Partial) : planner.AllWhole(t);

        // The split axis stays: where is it in the result?
        int before = layout.Axis - t.Args.Count(a => a < layout.Axis);
        int[] whole = [.. x.Sizes.Where((_, d) => !t.Args.Contains(d))];
        return planner.Moved(whole, before, t.Sizes) is { } axis
            ? (Planner.Again(t, planner.Shared(t.Sizes, axis), [value]), Layout.Split(axis))
            : planner.AllWhole(t);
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

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
        => planner.At(t.Inputs[0]) is { Kind: SpreadKind.Split } cut
            ? (Planner.Again(t, planner.Shared(t.Sizes, cut.Axis), [planner.Held(t.Inputs[0])]), cut)
            : planner.AllWhole(t);
}

internal sealed class Reshaping() : Operation(Op.Reshape)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => Tensor.Reshape(g, t.Inputs[0].Sizes));

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        var x = t.Inputs[0];
        var (value, layout) = (planner.Held(x), planner.At(x));
        // Inputs after the first are only waited for (Tensor.After), and are left as they are.
        Tensor[] waited = [.. t.Inputs.Skip(1).Select(planner.Held)];
        if (layout.Kind == SpreadKind.Partial)
            return (Planner.Again(t, t.Sizes, [value, .. waited]), layout);
        if (layout.Kind == SpreadKind.Split && planner.Moved(x.Sizes, layout.Axis, t.Sizes) is { } axis)
            return (Planner.Again(t, planner.Shared(t.Sizes, axis), [value, .. waited]), Layout.Split(axis));
        return (Planner.Again(t, t.Sizes, [planner.Whole(x), .. waited]), Layout.Whole);
    }
}

internal sealed class Permutation() : Operation(Op.Permute)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        int[] back = [.. Enumerable.Range(0, t.Args.Length).OrderBy(i => t.Args[i])];
        add(t.Inputs[0], () => Tensor.Permute(g, back));
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        var (value, layout) = (planner.Held(t.Inputs[0]), planner.At(t.Inputs[0]));
        if (layout.Kind == SpreadKind.Split)
            layout = Layout.Split(Array.IndexOf(t.Args, layout.Axis));
        return (Planner.Again(t, [.. t.Args.Select(a => value.Sizes[a])], [value]), layout);
    }
}

/// <summary>One whose first argument is an axis along which a number needs numbers from other places.</summary>
internal abstract class AlongAxis(Op op) : Operation(op)
{
    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        var (value, layout) = (planner.Held(t.Inputs[0]), planner.At(t.Inputs[0]));
        // Along the split axis, a device does not have the numbers it would need.
        if (layout.Kind == SpreadKind.Split && layout.Axis == t.Args[0])
            return planner.AllWhole(t);
        // Parts of a sum may be cut and moved apart, but running sums of them are parts too.
        int[] sizes = layout.Kind == SpreadKind.Split ? planner.Shared(t.Sizes, layout.Axis) : t.Sizes;
        return (Planner.Again(t, sizes, [value]), layout);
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
