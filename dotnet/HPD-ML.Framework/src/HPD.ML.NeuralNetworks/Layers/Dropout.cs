namespace HPD.ML.NeuralNetworks;

/// <summary>In training only: replaces this part of the numbers, chosen at random, by 0, and enlarges the rest.</summary>
/// <param name="rate">The part to drop, from 0 to below 1.</param>
public sealed partial class Dropout(float rate) : Module
{
    private readonly float rate = rate is >= 0 and < 1
        ? rate
        : throw new ArgumentOutOfRangeException(nameof(rate), rate, "Dropout takes a part from 0 to below 1, such as 0.2.");

    protected override Tensor Compute(Tensor x)
        => Training ? x * (Tensor.Random(x.Shape) > rate) * (1 / (1 - rate)) : x;
}
