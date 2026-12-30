namespace HPD.ML.NeuralNetworks;

internal sealed class Lookup() : Operation(Op.Take)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var a = t.Inputs[0];
        add(a, () => new Tensor(Op.AddAt, a.Sizes, [g, t.Inputs[1]]));
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        // Each device has some of the numbers of every line of the table.
        if (planner.At(t.Inputs[0]) is { Kind: SpreadKind.Split, Axis: 1 } part && planner.At(t.Inputs[1]).Kind == SpreadKind.Whole
            && t.Sizes.Length == 2)
            return (Planner.Again(t, planner.Shared(t.Sizes, 1), [planner.Held(t.Inputs[0]), planner.Whole(t.Inputs[1])]), part);
        // The rows that are picked, and the whole table they are picked from.
        if (planner.At(t.Inputs[1]) is not { Kind: SpreadKind.Split } picked)
            return planner.AllWhole(t);
        return (Planner.Again(t, planner.Shared(t.Sizes, picked.Axis), [planner.Whole(t.Inputs[0]), planner.Held(t.Inputs[1])]), picked);
    }
}

internal sealed class Scattering() : Operation(Op.AddAt)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => Tensor.Take(g, t.Inputs[1]));

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        // Lines added into a table: each device adds its own, and the tables are parts of the sum.
        Tensor lines = t.Inputs[0], ids = t.Inputs[1];
        if (planner.At(lines) == Layout.Split(1) && planner.At(ids).Kind == SpreadKind.Whole && t.Sizes.Length == 2)
            return (Planner.Again(t, planner.Shared(t.Sizes, 1), [planner.Held(lines), planner.Whole(ids)]), Layout.Split(1));
        if ((planner.At(lines) != Layout.Split(0) && planner.At(ids) != Layout.Split(0)) || lines.Sizes[0] != ids.Sizes[0])
            return planner.AllWhole(t);
        return (Planner.Again(t, t.Sizes, [planner.SplitOn(lines, 0), planner.SplitOn(ids, 0)]), Layout.Partial);
    }
}

internal sealed class Writing() : Operation(Op.Put)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var a = t.Inputs[0];
        // With the axis in front, the written places are some rows: their gradient belongs to the values, and the
        // rest to the target. Which rows depends on the position, so it is Take and AddAt that find them.
        Tensor values = t.Inputs[1], at = t.Inputs[2];
        int axis = t.Args[0], length = values.Sizes[axis];
        int[] front = [axis, .. Enumerable.Range(0, t.Sizes.Length).Where(d => d != axis)];
        int[] home = [.. Enumerable.Range(0, front.Length).OrderBy(d => front[d])];
        int rows = t.Sizes[axis], width = t.Length / rows;
        Tensor Turned() => Tensor.Reshape(Tensor.Permute(g, front), rows, width);
        Tensor Places() => Tensor.Reshape(Tensor.Range(length) + Tensor.Reshape(at, 1), length);
        Tensor Returned(Tensor x, Tensor like) => Tensor.Permute(Tensor.Reshape(x, [.. front.Select(d => like.Sizes[d])]), home);
        add(values, () => Returned(Tensor.Take(Turned(), Places()), values));
        add(a, () => Returned(
            Turned() * (1f - new Tensor(Op.AddAt, [rows, width], [Tensor.Fill(1, length, width), Places()])), a));
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner) => planner.AllWhole(t);
}

/// <summary>Places in a list: which place is found does not change a little when a number does.</summary>
internal sealed class Searching(Op op) : Operation(op)
{
    public override bool HasGradient => false;

    public override (Tensor, Layout) Plan(Tensor t, Planner planner) => planner.AllWhole(t);
}

internal sealed class Looping() : Operation(Op.While)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        foreach (var (to, part) in Loop.Gradient(t, g, needed))
            add(to, () => part);
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner) => planner.AllWhole(t);
}
