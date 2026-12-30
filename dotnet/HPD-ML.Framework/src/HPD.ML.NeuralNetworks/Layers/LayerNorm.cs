namespace HPD.ML.NeuralNetworks;

/// <summary>Evens out the last axis of every row: average 0 and spread 1, then a learned scale and shift.</summary>
public sealed partial class LayerNorm : Module
{
    private readonly Weight scale = new(Start.Ones), shift = new(Start.Zeros);

    protected override Tensor Compute(Tensor x)
    {
        var centered = x - Tensor.Mean(x, -1);
        var spread = Tensor.Sqrt(Tensor.Mean(centered * centered, -1) + 1e-5f);
        return centered / spread * scale.Of(x.Shape[^1]) + shift.Of(x.Shape[^1]);
    }
}
