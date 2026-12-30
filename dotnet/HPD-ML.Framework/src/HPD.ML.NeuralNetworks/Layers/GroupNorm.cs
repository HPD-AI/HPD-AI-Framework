namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Evens out each group of channels of every row: average 0 and spread 1, then a learned scale and shift for every
/// channel. A row does not depend on the other rows, unlike with <see cref="BatchNorm"/>.
/// </summary>
/// <param name="groups">How many groups the channels, the second axis, are cut into.</param>
public sealed partial class GroupNorm(int groups) : Module
{
    private readonly Weight scale = new(Start.Ones) { Home = new() { Blocks = new(0, groups) } },
        shift = new(Start.Zeros) { Home = new() { Blocks = new(0, groups) } };

    /// <summary>The split by channels: each device has the numbers of some, of whole groups.</summary>
    internal (Stored Stored, int Axis)[] ByChannels => [(scale, 0), (shift, 0)];

    protected override Tensor Compute(Tensor x)
    {
        if (x.Shape.Count < 2 || groups < 1 || x.Shape[1] % groups != 0)
            throw new ArgumentException($"GroupNorm cannot cut the channels of {x}, its second axis, into {groups} groups.");

        int channels = x.Shape[1];
        var all = Tensor.Reshape(x, x.Shape[0], groups, -1);
        var centered = all - Tensor.Mean(all, -1);
        var even = centered * Tensor.ReciprocalSqrt(Tensor.Mean(centered * centered, -1) + 1e-5f);

        // One number for each channel, repeated over what comes after the channels.
        int[] each = [channels, .. Enumerable.Repeat(1, x.Shape.Count - 2)];
        return Tensor.Reshape(even, [.. x.Shape])
            * Tensor.Reshape(scale.Of(channels), each) + Tensor.Reshape(shift.Of(channels), each);
    }
}
