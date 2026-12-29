namespace HPD.ML.NeuralNetworks;

/// <summary>Gives size numbers per row, each a weighted sum of all inputs along the last axis.</summary>
/// <param name="size">How many numbers it gives per row.</param>
/// <param name="ternary">Whether its weights are -1, 0 or 1 in a model (<see cref="WeightFormat.Ternary"/>): the model
/// then takes much less memory and predicts faster. Its input is rounded to 8 bits, a row at a time, also in training. Put
/// a <see cref="LayerNorm"/> in front, and keep the last layer of a network in float.</param>
public sealed partial class Dense(int size, bool ternary = false) : Module
{
    private readonly Weight weights = new(format: ternary ? WeightFormat.Ternary : WeightFormat.Float), bias = new(Start.Zeros);

    public override Tensor Forward(Tensor x)
        => x.Shape.Count >= 2
            ? weights.Multiply(x, size) + bias.Of(size)
            : throw new ArgumentException($"Dense takes rows and columns, not {x}. Use Reshape(x, -1, 1) for one number per row.");
}
