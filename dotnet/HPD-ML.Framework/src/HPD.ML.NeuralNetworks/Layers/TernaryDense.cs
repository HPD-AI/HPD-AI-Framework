namespace HPD.ML.NeuralNetworks;

/// <summary>
/// <see cref="Dense"/> whose weights are -1, 0 or 1 in a model (<see cref="WeightFormat.Ternary"/>): the model takes
/// much less memory and predicts faster. Its input is rounded to 8 bits, a row at a time, also in training. Put a
/// LayerNorm in front, and keep the last layer of a network in float.
/// </summary>
public sealed partial class TernaryDense(int size) : Module
{
    private readonly Weight weights = new(format: WeightFormat.Ternary), bias = new(Start.Zeros);

    public override Tensor Forward(Tensor x)
        => x.Shape.Count >= 2
            ? weights.Multiply(x, size) + bias.Of(size)
            : throw new ArgumentException($"TernaryDense takes rows and columns, not {x}. Use Reshape(x, -1, 1) for one number per row.");
}
