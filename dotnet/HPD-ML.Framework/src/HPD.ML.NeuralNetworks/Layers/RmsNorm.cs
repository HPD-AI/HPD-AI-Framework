namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Evens out the size of the last axis of every row, then a learned scale. As <see cref="LayerNorm"/>, but nothing is
/// taken away first, which is what most large language models do now.
/// </summary>
public sealed partial class RmsNorm : Module
{
    private readonly Weight scale = new(Start.Ones);

    public override Tensor Forward(Tensor x)
        => x * Tensor.ReciprocalSqrt(Tensor.Mean(x * x, -1) + 1e-6f) * scale.Of(x.Shape[^1]);
}
