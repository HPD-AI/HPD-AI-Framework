namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Evens out each channel (axis 1): by the rows trained together in training, and by running averages of them when
/// predicting. A batch with only one number per channel says nothing about its spread, so it does not count for these.
/// </summary>
public sealed partial class BatchNorm : Module
{
    private readonly Weight scale = new(Start.Ones), shift = new(Start.Zeros);
    private readonly State mean = new(), spread = new(Start.Ones);

    /// <summary>What each channel is multiplied with.</summary>
    public Weight Scale => scale;

    /// <summary>What is added to each channel.</summary>
    public Weight Shift => shift;

    /// <summary>The running average of each channel.</summary>
    public State Mean => mean;

    /// <summary>The running spread of each channel.</summary>
    public State Spread => spread;

    /// <summary>By <see cref="Shard.Channels"/>: each device has the numbers of some.</summary>
    protected override void Splits(SplitRules splits)
    {
        splits.Along(Shard.Channels, scale, 0);
        splits.Along(Shard.Channels, shift, 0);
        splits.Along(Shard.Channels, mean, 1);
        splits.Along(Shard.Channels, spread, 1);
    }

    protected override Tensor Compute(Tensor x)
    {
        if (x.Shape.Count < 2)
            throw new ArgumentException($"BatchNorm takes rows and channels, not {x}. Use Reshape(x, -1, 1) for one number per row.");

        int[] after = [.. Enumerable.Range(2, x.Shape.Count - 2)];
        int[] channels = [1, x.Shape[1], .. after.Select(_ => 1)];
        Tensor m = mean.Of(channels), v = spread.Of(channels);
        if (Training)
        {
            var (oldMean, oldSpread) = (m, v);
            m = Tensor.Mean(x, [0, .. after]);
            v = Tensor.Mean((x - m) * (x - m), [0, .. after]);
            if (x.Length > x.Shape[1])
            {
                mean.Set(oldMean * 0.9f + m * 0.1f);
                spread.Set(oldSpread * 0.9f + v * 0.1f);
            }
        }
        return (x - m) / Tensor.Sqrt(v + 1e-5f) * scale.Of(channels) + shift.Of(channels);
    }
}
