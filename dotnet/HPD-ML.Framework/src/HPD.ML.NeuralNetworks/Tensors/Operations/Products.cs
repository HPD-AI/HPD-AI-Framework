namespace HPD.ML.NeuralNetworks;

internal sealed class MatrixProduct() : Operation(Op.MatMul)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        add(a, () => Tensor.MatMul(g, Tensor.Transpose(b)));
        add(b, () => Tensor.MatMul(Tensor.Transpose(a), g));
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        Tensor a = t.Inputs[0], b = t.Inputs[1];
        int n = t.Sizes.Length;
        Entry left = inputs[0], right = inputs[1];

        // Split along the axis that is summed away: each device has a part of every sum.
        bool leftSummed = left.On(a.Sizes.Length - 1), rightSummed = right.On(b.Sizes.Length - 2);
        // Where the other is already split the other way, the split one is put together, and each keeps its part.
        if (leftSummed && right.On(n - 1))
            return new(Use.Split(n - 1), Use.Whole, Use.Split(n - 1));
        if (rightSummed && left.On(n - 2))
            return new(Use.Split(n - 2), Use.Split(n - 2), Use.Whole);
        if (leftSummed || rightSummed)
            return new(Use.Partial, Use.Split(a.Sizes.Length - 1), Use.Split(b.Sizes.Length - 2));

        // Split along the rows of the left or the columns of the right: each device has some of them.
        if (left.On(n - 2))
            return new(Use.Split(n - 2), Use.Split(n - 2), Use.Whole);
        if (right.On(n - 1))
            return new(Use.Split(n - 1), Use.Whole, Use.Split(n - 1));

        // Split along an axis in front of the matrices, which both must then be.
        var lead = left.Holds == Holds.Split && left.Axis < n - 2 ? left
            : right.Holds == Holds.Split && right.Axis < n - 2 ? right : default;
        return lead.Holds == Holds.Split && a.Sizes[lead.Axis] == t.Sizes[lead.Axis] && b.Sizes[lead.Axis] == t.Sizes[lead.Axis]
            ? new(Use.Split(lead.Axis), Use.Split(lead.Axis), Use.Split(lead.Axis))
            : Way.Whole(t);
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

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
        => inputs[0] is { Holds: Holds.Split } queries && queries.Axis < t.Sizes.Length - 1
            ? new(Use.Split(queries.Axis), Use.Split(queries.Axis), Use.Whole)
            : Way.Whole(t);
}

/// <summary>An operation whose first input has rows that are each computed alone, with the others whole.</summary>
internal abstract class RowByRow(Op op) : Operation(op)
{
    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        if (!inputs[0].On(0))
            return Way.Whole(t);
        var each = new Use[inputs.Length];
        each[0] = Use.Split(0);
        return new(Use.Split(0), each);
    }
}

/// <summary>
/// The columns of the matrix may be split too, and so may its rows: each device then has a part of every sum, and the
/// engine adds the parts up before it rounds anything, so that the result is whole and has the bits of one device.
/// </summary>
internal sealed class ByteProduct() : RowByRow(Op.ByteMatMul)
{
    public override bool HasGradient => false;

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        if (inputs[0].On(0))
            return base.Plan(t, inputs);
        if (inputs[1].On(1))
            return new(Use.Split(1), Use.Whole, Use.Split(1));
        // A row of the first is rounded by its largest number, so it stays whole, and the engine takes of its bytes
        // those that go with the device's rows of the matrix.
        return inputs[1].On(0) ? new(Use.Whole, Use.Whole, Use.Split(0)) { Cleared = 1 } : Way.Whole(t);
    }
}

internal sealed class Attention() : Operation(Op.Attend)
{
    public override void Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        // By the rule for a product and for Softmax, from the shares, which are computed again. A long text is taken a
        // block of queries at a time, and a block's three parts are all made before the next block begins: the gradient
        // for the queries is the blocks' side by side, and for keys and values it is their sum.
        var (query, key, value) = (t.Inputs[0], t.Inputs[1], t.Inputs[2]);
        float scale = 1 / MathF.Sqrt(query.Sizes[^1]);
        var blocks = Tensor.QueryBlocks(query, key);
        var (forQuery, forKey, forValue) = (needed(query), needed(key), needed(value));
        (List<Tensor> Query, Tensor? Key, Tensor? Value)? parts = null;
        (List<Tensor> Query, Tensor? Key, Tensor? Value) Parts()
        {
            if (parts is { } made)
                return made;
            var (queries, keys, values) = (new List<Tensor>(), (Tensor?)null, (Tensor?)null);
            // The first block waits for the gradient, so that it too is not taken from the forward pass.
            Tensor[] before = blocks.Count == 1 ? [] : [g];
            foreach (var block in blocks)
            {
                Tensor Part(Tensor x) => blocks.Count == 1 ? x : Tensor.Slice(x, -2, block.Start, block.Count);
                var shares = Tensor.Shares(
                    query, key, t.Args[0] == 1, t.Inputs.Length > 3 ? t.Inputs[3] : null, block, before);
                var done = new List<Tensor>();
                if (forQuery || forKey)
                {
                    var wanted = Tensor.MatMul(Part(g), Tensor.Transpose(value));
                    var scores = shares * (wanted - Tensor.Sum(shares * wanted, -1)) * scale;
                    if (forQuery)
                    {
                        queries.Add(Tensor.MatMul(scores, key));
                        done.Add(queries[^1]);
                    }
                    if (forKey)
                    {
                        var one = Tensor.MatMul(Tensor.Transpose(scores), Part(query));
                        keys = keys is null ? one : keys + one;
                        done.Add(keys);
                    }
                }
                if (forValue)
                {
                    var one = Tensor.MatMul(Tensor.Transpose(shares), Part(g));
                    values = values is null ? one : values + one;
                    done.Add(values);
                }
                if (blocks.Count > 1)
                    before = [.. done];
            }
            return (parts = (queries, keys, values)).Value;
        }
        add(query, () => Tensor.Concat(-2, [.. Parts().Query]));
        add(key, () => Parts().Key!);
        add(value, () => Parts().Value!);
    }

    public override Way Plan(Tensor t, ReadOnlySpan<Entry> inputs)
    {
        // Each row, and each head, attends to itself. How much was there before, as when a text is written, is one
        // number that every device has.
        if (inputs[0] is not { Holds: Holds.Split } rows || rows.Axis >= t.Sizes.Length - 2)
            return Way.Whole(t);
        var split = Use.Split(rows.Axis);
        return inputs.Length == 3 ? new(split, split, split, split) : new(split, split, split, split, Use.Whole);
    }
}
