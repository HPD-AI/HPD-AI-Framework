namespace HPD.ML.NeuralNetworks;

// A convolution and its two gradients are plain products, so their gradients are the same three operations again.

internal sealed class Convolution() : RowByRow(Op.Conv)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => new Tensor(Op.ConvInput, a.Sizes, [g, b], t.Args));
        add(b, () => new Tensor(Op.ConvWeight, b.Sizes, [a, g], t.Args));
    }
}

internal sealed class ConvolutionInput() : RowByRow(Op.ConvInput)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => new Tensor(Op.Conv, a.Sizes, [g, b], t.Args));
        add(b, () => new Tensor(Op.ConvWeight, b.Sizes, [g, a], t.Args));
    }
}

internal sealed class ConvolutionWeight() : Operation(Op.ConvWeight)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => new Tensor(Op.ConvInput, a.Sizes, [b, g], t.Args));
        add(b, () => new Tensor(Op.Conv, b.Sizes, [a, g], t.Args));
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        // The gradient for the filters adds up over the images.
        if (planner.At(t.Inputs[0]) != Layout.Split(0) && planner.At(t.Inputs[1]) != Layout.Split(0))
            return planner.AllWhole(t);
        return (Planner.Again(t, t.Sizes, [planner.SplitOn(t.Inputs[0], 0), planner.SplitOn(t.Inputs[1], 0)]), Layout.Partial);
    }
}

/// <summary>One on squares of an image, which needs the whole image but nothing of the others.</summary>
internal abstract class OnSquares(Op op) : Operation(op)
{
    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        if (t.Inputs.Select(planner.At).FirstOrDefault(l => l is { Kind: SpreadKind.Split, Axis: < 2 }) is not { Kind: SpreadKind.Split } images)
            return planner.AllWhole(t);
        return (Planner.Again(t, planner.Shared(t.Sizes, images.Axis), [.. t.Inputs.Select(x => planner.SplitOn(x, images.Axis))]), images);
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
