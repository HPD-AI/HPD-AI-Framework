namespace HPD.ML.NeuralNetworks;

internal sealed class MatrixProduct() : Operation(Op.MatMul)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => Tensor.MatMul(g, Tensor.Transpose(b)));
        add(b, () => Tensor.MatMul(Tensor.Transpose(a), g));
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        int n = t.Sizes.Length;
        Layout left = planner.At(a), right = planner.At(b);

        // Split along the axis that is summed away: each device has a part of every sum.
        bool leftSummed = left.Kind == SpreadKind.Split && left.Axis == a.Sizes.Length - 1;
        bool rightSummed = right.Kind == SpreadKind.Split && right.Axis == b.Sizes.Length - 2;
        // Where the other is already split the other way, the split one is put together, and each keeps its part.
        if (leftSummed && right == Layout.Split(n - 1))
            return (Planner.Again(t, planner.Shared(t.Sizes, n - 1), [planner.Whole(a), planner.Held(b)]), right);
        if (rightSummed && left == Layout.Split(n - 2))
            return (Planner.Again(t, planner.Shared(t.Sizes, n - 2), [planner.Held(a), planner.Whole(b)]), left);
        if (leftSummed || rightSummed)
            return (Planner.Again(t, t.Sizes, [planner.SplitOn(a, a.Sizes.Length - 1), planner.SplitOn(b, b.Sizes.Length - 2)]), Layout.Partial);

        // Split along the rows of the left or the columns of the right: each device has some of them.
        if (left == Layout.Split(n - 2))
            return (Planner.Again(t, planner.Shared(t.Sizes, n - 2), [planner.Held(a), planner.Whole(b)]), left);
        if (right == Layout.Split(n - 1))
            return (Planner.Again(t, planner.Shared(t.Sizes, n - 1), [planner.Whole(a), planner.Held(b)]), right);

        // Split along an axis in front of the matrices, which both must then be.
        var lead = left.Kind == SpreadKind.Split && left.Axis < n - 2 ? left
            : right.Kind == SpreadKind.Split && right.Axis < n - 2 ? right : default;
        if (lead.Kind == SpreadKind.Split && a.Sizes[lead.Axis] == t.Sizes[lead.Axis] && b.Sizes[lead.Axis] == t.Sizes[lead.Axis])
            return (Planner.Again(t, planner.Shared(t.Sizes, lead.Axis), [planner.SplitOn(a, lead.Axis), planner.SplitOn(b, lead.Axis)]), lead);
        return planner.AllWhole(t);
    }
}

internal sealed class TransposedProduct() : Operation(Op.MatMulTransposed)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => Tensor.MatMul(g, b));
        add(b, () => Tensor.MatMul(
            Tensor.Transpose(Tensor.Reshape(g, -1, b.Sizes[0])), Tensor.Reshape(a, -1, b.Sizes[1])));
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
        => planner.At(t.Inputs[0]) is { Kind: SpreadKind.Split } queries && queries.Axis < t.Sizes.Length - 1
            ? (Planner.Again(t, planner.Shared(t.Sizes, queries.Axis), [planner.Held(t.Inputs[0]), planner.Whole(t.Inputs[1])]), queries)
            : planner.AllWhole(t);
}

/// <summary>An operation whose first input has rows that are each computed alone, with the others whole.</summary>
internal abstract class RowByRow(Op op) : Operation(op)
{
    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        if (planner.At(t.Inputs[0]) != Layout.Split(0))
            return planner.AllWhole(t);
        Tensor[] inputs = [planner.Held(t.Inputs[0]), .. t.Inputs.Skip(1).Select(planner.Whole)];
        return (Planner.Again(t, planner.Shared(t.Sizes, 0), inputs), Layout.Split(0));
    }
}

internal sealed class ByteProduct() : RowByRow(Op.ByteMatMul)
{
    public override bool HasGradient => false;
}

internal sealed class Attention() : Operation(Op.Attend)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        // By the rule for a product and for Softmax, from the shares, which are computed again.
        var (query, key, value) = (t.Inputs[0], t.Inputs[1], t.Inputs[2]);
        float scale = 1 / MathF.Sqrt(query.Sizes[^1]);
        Tensor? shares = null, scores = null;
        Tensor Shares() => shares ??= Tensor.Shares(query, key, t.Args[0] == 1, t.Inputs.Length > 3 ? t.Inputs[3] : null);
        Tensor Scores()
        {
            if (scores is not null)
                return scores;
            var wanted = Tensor.MatMul(g, Tensor.Transpose(value));
            return scores = Shares() * (wanted - Tensor.Sum(Shares() * wanted, -1)) * scale;
        }
        add(query, () => Tensor.MatMul(Scores(), key));
        add(key, () => Tensor.MatMul(Tensor.Transpose(Scores()), query));
        add(value, () => Tensor.MatMul(Tensor.Transpose(Shares()), g));
    }

    public override (Tensor, Layout) Plan(Tensor t, Planner planner)
    {
        // Each row attends to itself. With what was there before, as when a text is written, all is whole.
        if (t.Inputs.Length != 3 || planner.At(t.Inputs[0]) is not { Kind: SpreadKind.Split } rows || rows.Axis >= t.Sizes.Length - 2)
            return planner.AllWhole(t);
        return (Planner.Again(t, planner.Shared(t.Sizes, rows.Axis), [.. t.Inputs.Select(x => planner.SplitOn(x, rows.Axis))]), rows);
    }
}
