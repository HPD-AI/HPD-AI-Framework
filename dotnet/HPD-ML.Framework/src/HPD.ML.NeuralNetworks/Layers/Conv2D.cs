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
    private readonly Weight weights = new() { Home = new() { Blocks = new(0, groups) } },
        bias = new(Start.Zeros) { Home = new() { Blocks = new(0, groups) } };

    /// <summary>
    /// The split by the channels that come out: each device has the filters of some. With groups it has whole groups, and
    /// of the channels that go in those of its groups.
    /// </summary>
    internal (Stored Stored, int Axis)[] ByOutputChannels => [(weights, 0), (bias, 0)];

    /// <summary>
    /// The split by the channels that go in: each device has a part of every sum. With groups there is no such split
    /// beside <see cref="ByOutputChannels"/>, which shares those channels too.
    /// </summary>
    internal (Stored Stored, int Axis)[] ByInputChannels
        => groups == 1
            ? [(weights, 1)]
            : throw new NotSupportedException("A convolution with groups is split by the channels that come out.");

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
