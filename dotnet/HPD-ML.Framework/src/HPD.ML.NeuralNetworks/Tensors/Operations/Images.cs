namespace HPD.ML.NeuralNetworks;

// A convolution and its two gradients are plain products, so their gradients are the same three operations again.
//
// Among devices, each has some of the rows, or some of the channels: of those that come out, whose filters it then has,
// or of those that go in, and then a part of every sum. With groups, a device has whole groups, of the channels on both
// sides and of the filters, and nothing is added up.

/// <summary>A convolution or one of its gradients. Args are the stride, padding, dilation and groups.</summary>
internal abstract class Convolving(Op op) : RowByRow(op)
{
    protected const int Stride = 0, GroupsAt = 3;

    /// <summary>
    /// For more than one group: every one of the three values has the channels of some groups, the images and what comes
    /// out along axis 1 and the filters along axis 0.
    /// </summary>
    protected static Way ByGroups(Tensor t, Use result, Use first, Use second)
        => new(result, first, second) { Blocks = t.Args[GroupsAt] };

    /// <summary>With some of the groups' filters, a device has that many groups.</summary>
    /// <param name="all">How many filters there are.</param>
    /// <param name="held">How many the device has.</param>
    protected static int[] WithGroups(Tensor t, int all, int held)
    {
        int groups = t.Args[GroupsAt];
        if (groups == 1 || held == all)
            return t.Args;
        int[] args = [.. t.Args];
        args[GroupsAt] = held / (all / groups);
        return args;
    }
}

internal sealed class Convolution() : Convolving(Op.Conv)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => new Tensor(Op.ConvInput, a.Sizes, [g, b], t.Args));
        add(b, () => new Tensor(Op.ConvWeight, b.Sizes, [a, g], t.Args));
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        Entry images = inputs[0], filters = inputs[1];
        if (images.On(0))
            return base.Plan(t, inputs);
        if (t.Args[GroupsAt] > 1)
            return filters.On(0) || images.On(1) ? ByGroups(t, Use.Split(1), Use.Split(1), Use.Split(0)) : Way.Whole(t);
        // Some of the filters each, on whole images.
        if (filters.On(0))
            return new(Use.Split(1), Use.Whole, Use.Split(0));
        // Some of the channels that go in, and what they give is a part of the sum.
        return images.On(1) || filters.On(1) ? new(Use.Partial, Use.Split(1), Use.Split(1)) : Way.Whole(t);
    }

    public override int[] ArgsOn(Tensor t, Tensor[] inputs) => WithGroups(t, t.Inputs[1].Sizes[0], inputs[1].Sizes[0]);
}

internal sealed class ConvolutionInput() : Convolving(Op.ConvInput)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => new Tensor(Op.Conv, a.Sizes, [g, b], t.Args));
        add(b, () => new Tensor(Op.ConvWeight, b.Sizes, [g, a], t.Args));
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        Entry outputs = inputs[0], filters = inputs[1];
        if (outputs.On(0))
            return base.Plan(t, inputs);
        if (t.Args[GroupsAt] > 1)
            return filters.On(0) || outputs.On(1) ? ByGroups(t, Use.Split(1), Use.Split(1), Use.Split(0)) : Way.Whole(t);
        if (filters.On(1))
            return new(Use.Split(1), Use.Whole, Use.Split(1));
        return outputs.On(1) || filters.On(0) ? new(Use.Partial, Use.Split(1), Use.Split(0)) : Way.Whole(t);
    }

    public override int[] ArgsOn(Tensor t, Tensor[] inputs) => WithGroups(t, t.Inputs[1].Sizes[0], inputs[1].Sizes[0]);
}

internal sealed class ConvolutionWeight() : Convolving(Op.ConvWeight)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => new Tensor(Op.ConvInput, a.Sizes, [b, g], t.Args));
        add(b, () => new Tensor(Op.Conv, b.Sizes, [a, g], t.Args));
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        Entry images = inputs[0], outputs = inputs[1];
        // The gradient for the filters adds up over the images.
        if (images.On(0) || outputs.On(0))
            return new(Use.Partial, Use.Split(0), Use.Split(0));
        if (t.Args[GroupsAt] > 1)
            return images.On(1) || outputs.On(1) ? ByGroups(t, Use.Split(0), Use.Split(1), Use.Split(1)) : Way.Whole(t);
        if (outputs.On(1))
            return new(Use.Split(0), Use.Whole, Use.Split(1));
        return images.On(1) ? new(Use.Split(1), Use.Split(1), Use.Whole) : Way.Whole(t);
    }

    // The gradient of the images has the channels that come out, one for each filter.
    public override int[] ArgsOn(Tensor t, Tensor[] inputs) => WithGroups(t, t.Inputs[1].Sizes[1], inputs[1].Sizes[1]);
}

/// <summary>One on squares of an image, which needs the whole image but nothing of the others.</summary>
internal abstract class OnSquares(Op op) : Operation(op)
{
    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        foreach (var entry in inputs)
            if (entry is { Holds: Holds.Split, Axis: < 2 })
            {
                var each = new Use[inputs.Length];
                Array.Fill(each, Use.Split(entry.Axis));
                return new(Use.Split(entry.Axis), each);
            }
        return Way.Whole(t);
    }
}

internal sealed class MaximumPool() : OnSquares(Op.MaxPool)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        var a = t.Inputs[0];
        add(a, () => new Tensor(Op.MaxPoolBack, a.Sizes, [a, t, g], t.Args));
    }
}

internal sealed class MaximumPoolBack() : OnSquares(Op.MaxPoolBack)
{
    // Each number got its share of the square's gradient. Which one is the largest does not change.
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[^1];
        add(b, () =>
        {
            var share = new Tensor(Op.MaxPoolBack, t.Sizes, [a, t.Inputs[1], Tensor.Fill(1, b.Sizes)], t.Args) * g;
            int size = t.Args[0];
            return Tensor.Reshape(Tensor.Sum(Tensor.Reshape(share, b.Sizes[0], b.Sizes[1], b.Sizes[2], size, b.Sizes[3], size), 3, 5), b.Sizes);
        });
    }
}
