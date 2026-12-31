namespace HPD.ML.NeuralNetworks;

internal sealed class Lookup() : Operation(Op.Take)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var a = t.Inputs[0];
        add(a, () => new Tensor(Op.AddAt, a.Sizes, [g, t.Inputs[1]]));
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        Entry table = inputs[0], ids = inputs[1];
        // Each device has some of the numbers of every line of the table.
        if (table.On(1) && ids.Holds == Holds.Whole)
            return new(Use.Split(t.Sizes.Length - 1), Use.Split(1), Use.Whole);
        // The rows that are picked, and the whole table they are picked from. Row numbers are checked, so padding of
        // them has to be a row that there is.
        return ids.Holds == Holds.Split
            ? new(Use.Split(ids.Axis), Use.Whole, Use.Split(ids.Axis)) { Cleared = 1 }
            : Way.Whole(t);
    }
}

internal sealed class Scattering() : Operation(Op.AddAt)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => Tensor.Take(g, t.Inputs[1]));

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        // Lines added into a table: each device adds its own, and the tables are parts of the sum.
        int width = t.Inputs[0].Sizes.Length - 1;
        Entry lines = inputs[0], ids = inputs[1];
        if (width > 0 && lines.On(width) && ids.Holds == Holds.Whole)
            return new(Use.Split(1), Use.Split(width), Use.Whole);
        // Cut along their first axis, the row numbers and their lines go together.
        return (width > 0 && lines.On(0)) || ids.On(0)
            ? new(Use.Partial, Use.Split(0), Use.Split(0))
            : Way.Whole(t);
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

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        // Along any axis but the one that is written, each device writes its part of the values into its part.
        int written = t.Args[0];
        var split = inputs[1] is { Holds: Holds.Split } values && values.Axis != written ? values
            : inputs[0] is { Holds: Holds.Split } target && target.Axis != written ? target
            : default;
        if (split.Holds != Holds.Split)
            return Way.Whole(t);
        var each = Use.Split(split.Axis);
        return new(each, each, each, Use.Whole);
    }
}

/// <summary>Places in a list: which place is found does not change a little when a number does.</summary>
internal sealed class Searching(Op op) : Operation(op)
{
    public override bool HasGradient => false;

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs) => Way.Whole(t);
}

internal sealed class Looping() : Operation(Op.While)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        foreach (var (to, part) in Loop.Gradient(t, g, needed))
            add(to, () => part);
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs) => Way.Whole(t);
}
