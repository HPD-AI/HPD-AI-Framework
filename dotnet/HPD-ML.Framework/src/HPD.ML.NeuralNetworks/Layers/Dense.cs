namespace HPD.ML.NeuralNetworks;

/// <summary>Gives size numbers per row, each a weighted sum of all inputs along the last axis.</summary>
public sealed partial class Dense(int size) : Module
{
    private readonly Weight weights = new(), bias = new(Start.Zeros);

    public override Tensor Forward(Tensor x) => Tensor.MatMul(x, weights.Of(x.Shape[^1], size)) + bias.Of(size);
}
