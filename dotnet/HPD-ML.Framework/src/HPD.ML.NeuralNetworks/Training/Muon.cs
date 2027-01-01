namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Muon (MomentUm Orthogonalized by Newton-schulz, Keller Jordan): a matrix of weights moves along its gradient with every
/// direction in it given about the same size.
/// </summary>
/// <remarks>
/// <para>
/// It works on matrices and on the filters of convolutions that the layer says start with random numbers, filters seen as one row per
/// filter. Every other weight gets <see cref="Adam"/>, or the optimizer given as others: biases, normalizations and the tables of <see cref="Embedding"/>.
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
/// <param name="others">
/// The optimizer of all other weights, with its own rate and decay: any that was not made with
/// <see cref="Optimizer.For"/>. <c>new Adam()</c> if left out.
/// </param>
public sealed partial class Muon(Rate? rate = null, float momentum = 0.95f, float decay = 0, Optimizer? others = null)
    : Optimizer(rate ?? 0.02f, others ?? new Adam())
{
    private readonly float momentum = momentum is >= 0 and < 1
        ? momentum
        : throw new ArgumentOutOfRangeException(nameof(momentum), momentum, "Muon keeps a part from 0 to below 1. 0.95 is usual.");

    private readonly float decay = decay >= 0 && float.IsFinite(decay)
        ? decay
        : throw new ArgumentOutOfRangeException(nameof(decay), decay, "The weight decay cannot be negative or NaN. 0.1 is usual.");

    // A matrix that Muon works on is made of all its rows together, so it cannot be changed row by row.
    protected override bool TakesRows(Weight weight) => !Multiplies(weight);

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        if (!memory.Multiplies)
            return Next(Inside[0], weight, gradient, memory);

        var buffer = memory["momentum"] = memory["momentum"] * momentum + gradient * (1 - momentum);
        var direction = gradient * (1 - momentum) + buffer * momentum;

        // A matrix of Dense is inputs by outputs. Filters are outputs, inputs, height, width.
        var sizes = weight.Shape;
        int rows = sizes[0], columns = weight.Length / rows;
        float outputs = sizes.Count == 2 ? columns : rows, inputs = sizes.Count == 2 ? rows : columns;
        var turned = Orthogonalize(Tensor.Reshape(direction, rows, columns)) * MathF.Sqrt(MathF.Max(1, outputs / inputs));

        var now = memory.Rate;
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
