namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The class loss and its gradient are operations of their own, because written with others they would need the classes as
/// 1s and 0s, as large as the scores, from the forward to the backward pass.
/// </summary>
internal abstract class ByClassNumber(Op op) : Operation(op)
{
    /// <summary>
    /// The devices share the places, along whichever axis in front of the classes the scores or the class numbers are split.
    /// The line of scores of a place is whole: scores that are split by their classes are put together first.
    /// </summary>
    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        int places = t.Inputs[1].Sizes.Length;
        int axis = inputs[0] is { Holds: Holds.Split } scores && scores.Axis < places ? scores.Axis
            : inputs[1] is { Holds: Holds.Split } classes ? classes.Axis
            : -1;
        if (axis < 0)
            return Way.Whole(t);
        var each = new Use[inputs.Length];
        Array.Fill(each, Use.Split(axis));
        // Class numbers are checked, so padding of them has to be a class that there is.
        return new(Use.Split(axis), each) { Cleared = 1 };
    }
}

internal sealed class ClassLosses() : ByClassNumber(Op.ClassLoss)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
        => add(t.Inputs[0], () => new Tensor(Op.ClassLossBack, t.Inputs[0].Sizes, [t.Inputs[0], t.Inputs[1], g]));
}

internal sealed class ClassLossGradients() : ByClassNumber(Op.ClassLossBack)
{
    // For gradients of gradients, such as a penalty on the size of the gradient: the rule for Softmax, on each line.
    public override void Gradient(Tensor t, Tensor h, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor x = t.Inputs[0], classes = t.Inputs[1], g = t.Inputs[2];
        // For the weight: each line against its gradient at weight 1, which again needs no 1s and 0s.
        add(g, () =>
        {
            var unweighted = new Tensor(Op.ClassLossBack, x.Sizes, [x, classes, Tensor.Fill(1, classes.Sizes)]);
            return Tensor.Reshape(Tensor.Sum(unweighted * h, -1), classes.Sizes);
        });
        add(x, () =>
        {
            var shares = Tensor.Softmax(x);
            var weight = Tensor.Reshape((classes > -0.5f) * g, [.. classes.Sizes, 1]);
            return weight * shares * (h - Tensor.Sum(shares * h, -1));
        });
    }
}
