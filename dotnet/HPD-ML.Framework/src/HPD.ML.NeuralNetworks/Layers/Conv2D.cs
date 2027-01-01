namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Looks for small patterns in images: rows, channels, height, width. An odd size keeps height and width, unless
/// stride is above 1.
/// </summary>
/// <param name="filters">How many patterns: the channels that come out.</param>
/// <param name="size">The height and width of a pattern.</param>
/// <param name="stride">How far apart it looks.</param>
/// <param name="dilation">How far apart the pixels of a pattern are. Above 1, a pattern covers more of an image.</param>
/// <param name="groups">
/// Divides the channels and the patterns into so many parts, and each part of the patterns only looks at its part of the
/// channels. With as many groups as channels and filters, every channel has a pattern of its own (depthwise).
/// </param>
public sealed partial class Conv2D(int filters, int size = 3, int stride = 1, int dilation = 1, int groups = 1) : Module
{
    // A split of the filters that come out falls between two groups.
    private readonly Weight weights = new() { Blocks = new(0, groups) },
        bias = new(Start.Zeros) { Blocks = new(0, groups) };

    /// <summary>The patterns: filters, channels of one group, height and width.</summary>
    public Weight Weights => weights;

    /// <summary>What it adds, one number for each filter.</summary>
    public Weight Bias => bias;

    /// <summary>
    /// By <see cref="Shard.Outputs"/>: each device has the filters of some of the channels that come out, with groups
    /// whole groups of them. By <see cref="Shard.Inputs"/>: each has a part of the channels that go in, and of every
    /// sum; with groups there is no such split, as the split by outputs shares those channels too.
    /// </summary>
    protected override void Splits(SplitRules splits)
    {
        splits.Along(Shard.Outputs, weights, 0);
        splits.Follows(bias, 0, weights, 0);
        if (groups == 1)
            splits.Along(Shard.Inputs, weights, 1);
        else
            splits.Refuse(Shard.Inputs, "A convolution with groups is split by the channels that come out: use Shard.Outputs.");
    }

    protected override Tensor Compute(Tensor x)
    {
        if (x.Shape.Count != 4)
            throw new ArgumentException(
                $"An image is rows, channels, height and width, not {x}. Declare the column's size as (channels, height, width), or use Reshape.");
        if (dilation < 1 || groups < 1 || x.Shape[1] % groups != 0 || filters % groups != 0)
            throw new ArgumentException(
                $"The dilation and groups must be at least 1, and the groups must divide the {x.Shape[1]} channels and the " +
                $"{filters} filters. The dilation is {dilation} and the groups are {groups}.");
        return Tensor.Conv(x, weights.Of(filters, x.Shape[1] / groups, size, size), stride, dilation * (size / 2), dilation, groups)
            + bias.Of(filters, 1, 1);
    }
}
