namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Evens out each channel (axis 1): by the rows trained together in training, and by running averages of them when
/// predicting.
/// </summary>
public sealed partial class BatchNorm : Module
{
    private readonly Weight scale = new(Start.Ones), shift = new(Start.Zeros);
    private readonly State mean = new(), spread = new(Start.Ones);

    public override Tensor Forward(Tensor x)
    {
        int[] after = [.. Enumerable.Range(2, x.Shape.Count - 2)];
        int[] channels = [1, x.Shape[1], .. after.Select(_ => 1)];
        Tensor m = mean.Of(channels), v = spread.Of(channels);
        if (Training)
        {
            var (oldMean, oldSpread) = (m, v);
            m = Tensor.Mean(x, [0, .. after]);
            v = Tensor.Mean((x - m) * (x - m), [0, .. after]);
            mean.Set(oldMean * 0.9f + m * 0.1f);
            spread.Set(oldSpread * 0.9f + v * 0.1f);
        }
        return (x - m) / Tensor.Sqrt(v + 1e-5f) * scale.Of(channels) + shift.Of(channels);
    }
}
