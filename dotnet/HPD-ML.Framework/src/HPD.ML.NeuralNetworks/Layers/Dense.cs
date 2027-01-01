namespace HPD.ML.NeuralNetworks;

/// <summary>Gives size numbers per row, each a weighted sum of all inputs along the last axis.</summary>
/// <param name="size">How many numbers it gives per row.</param>
/// <param name="ternary">Whether its weights are -1, 0 or 1 in a model (<see cref="WeightFormat.Ternary"/>): the model
/// then takes much less memory and predicts faster. Its input is rounded to 8 bits, a row at a time, also in training. Put
/// a <see cref="LayerNorm"/> in front, and keep the last layer of a network in float.</param>
public sealed partial class Dense(int size, bool ternary = false) : Module
{
    private readonly Weight weights = new(format: ternary ? WeightFormat.Ternary : WeightFormat.Float), bias = new(Start.Zeros);

    /// <summary>The matrix it multiplies with: what goes in by what comes out.</summary>
    public Weight Weights => weights;

    /// <summary>What it adds, one number for each that comes out.</summary>
    public Weight Bias => bias;

    /// <summary>
    /// By <see cref="Shard.Outputs"/> or <see cref="Shard.Inputs"/>. To save memory in two layers in a row, split the
    /// first by outputs and the second by inputs.
    /// </summary>
    protected override void Splits(SplitRules splits)
    {
        splits.Along(Shard.Outputs, weights, 1);
        // There is one bias for each output, so it is split wherever the outputs are.
        splits.Follows(bias, 0, weights, 1);
        splits.Along(Shard.Inputs, weights, 0);
    }

    protected override Tensor Compute(Tensor x)
        => x.Shape.Count >= 2
            ? weights.Multiply(x, size) + bias.Of(size)
            : throw new ArgumentException($"Dense takes rows and columns, not {x}. Use Reshape(x, -1, 1) for one number per row.");
}
