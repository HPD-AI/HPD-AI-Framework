namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Muon (MomentUm Orthogonalized by Newton-schulz, Keller Jordan): a matrix of weights moves along its gradient with every
/// direction in it given about the same size.
/// </summary>
/// <remarks>
/// <para>
/// It works on matrices and on the filters of convolutions that the layer says start with random numbers, filters seen as one row per
/// filter. Every other weight gets <see cref="Adam"/>: biases, normalizations and the tables of <see cref="Embedding"/>.
/// The output layer is a matrix like the others here, so it gets Muon too.
/// </para>
/// <para>
/// For each such weight, with gradient g: buf = momentum × buf + (1 − momentum) × g, and then
/// u = momentum × buf + (1 − momentum) × g (Nesterov). u is divided by its size, and five times
/// X = 3.4445 X − 4.775 (X Xᵀ) X + 2.0315 (X Xᵀ)² X brings its singular values near 1. A matrix with more outputs than
/// inputs is then made larger by the square root of outputs / inputs. The weight becomes
/// weight × (1 − rate × decay) − rate × X.
/// </para>
/// <para>A step costs more than one of Adam: ten and more products of matrices for every weight that it works on.</para>
/// </remarks>
/// <param name="rate">
/// The size of the steps of the matrices: about how far one moves, whatever the size of its gradient. So it is not the
/// same number as the rate of Adam. 0.02 if left out.
/// </param>
/// <param name="momentum">How much of the earlier gradients each step keeps, from 0 to below 1.</param>
/// <param name="decay">How much each step also pulls the matrices towards 0: every step takes away rate × decay of them.</param>
/// <param name="others">The Adam for all other weights, with its own rate and decay. <c>new Adam()</c> if left out.</param>
public sealed class Muon(Rate? rate = null, float momentum = 0.95f, float decay = 0, Adam? others = null) : Optimizer
{
    private readonly Rate rate = rate ?? 0.02f;

    private readonly float momentum = momentum is >= 0 and < 1
        ? momentum
        : throw new ArgumentOutOfRangeException(nameof(momentum), momentum, "Muon keeps a part from 0 to below 1. 0.95 is usual.");

    private readonly float decay = decay >= 0 && float.IsFinite(decay)
        ? decay
        : throw new ArgumentOutOfRangeException(nameof(decay), decay, "The weight decay cannot be negative or NaN. 0.1 is usual.");

    private readonly Adam others = others is not { OnlyUsedRows: true }
        ? others ?? new Adam()
        : throw new ArgumentException("Set OnlyUsedRows on Muon itself, not on the Adam for the other weights.", nameof(others));

    private long _steps; // of the run, from the ordinary loop

    private Rate Now => _steps == 0 ? rate : rate.Over(_steps);

    private protected override string Named
        => FormattableString.Invariant($"Muon with rate {Now} and momentum {momentum:R}") +
           (decay == 0 ? "" : FormattableString.Invariant($" and decay {decay:R}")) +
           $", and for the other weights {others.Description}";

    internal override void Plan(long steps)
    {
        _steps = steps;
        _ = Now; // so that a schedule that does not fit the run is refused before it starts
        others.Plan(steps);
    }

    // A matrix that Muon works on is made of all its rows together, so it cannot be changed row by row.
    private protected override bool TakesRows(Weight weight) => !Multiplies(weight);

    internal override Tensor RateAt(Tensor count) => Now.IsOneNumber ? Now.Peak : Now.At(count);

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        if (!memory.Multiplies)
            return others.NewWeight(weight, gradient, memory);

        var buffer = memory["momentum"] = memory["momentum"] * momentum + gradient * (1 - momentum);
        var direction = gradient * (1 - momentum) + buffer * momentum;

        // A matrix of Dense is inputs by outputs. Filters are outputs, inputs, height, width.
        var sizes = weight.Shape;
        int rows = sizes[0], columns = weight.Length / rows;
        float outputs = sizes.Count == 2 ? columns : rows, inputs = sizes.Count == 2 ? rows : columns;
        var turned = Orthogonalize(Tensor.Reshape(direction, rows, columns)) * MathF.Sqrt(MathF.Max(1, outputs / inputs));

        var now = RateAt(memory.Count);
        var kept = decay == 0 ? weight : weight * (1f - now * decay);
        return kept - Tensor.Reshape(turned, [.. sizes]) * now;
    }

    /// <summary>Near the matrix with the same directions and all singular values 1.</summary>
    private static Tensor Orthogonalize(Tensor matrix)
    {
        // The smaller of the two sides makes the cheaper products.
        bool tall = matrix.Shape[0] > matrix.Shape[1];
        var x = tall ? Tensor.Transpose(matrix) : matrix;
        x /= Tensor.Sqrt(Tensor.Sum(x * x)) + 1e-7f; // so that no singular value is above 1
        for (int i = 0; i < 5; i++)
        {
            var square = Tensor.MatMul(x, Tensor.Transpose(x));
            x = x * 3.4445f + Tensor.MatMul(square * -4.775f + Tensor.MatMul(square, square) * 2.0315f, x);
        }
        return tall ? Tensor.Transpose(x) : x;
    }
}
