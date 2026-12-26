namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Looks for small patterns in images: rows, channels, height, width. An odd size keeps height and width, unless
/// stride is above 1.
/// </summary>
/// <param name="filters">How many patterns: the channels that come out.</param>
/// <param name="size">The height and width of a pattern.</param>
/// <param name="stride">How far apart it looks.</param>
public sealed partial class Conv2D(int filters, int size = 3, int stride = 1) : Module
{
    private readonly Weight weights = new(), bias = new(Start.Zeros);

    public override Tensor Forward(Tensor x)
        => x.Shape.Count == 4
            ? Tensor.Conv(x, weights.Of(filters, x.Shape[1], size, size), stride, size / 2) + bias.Of(filters, 1, 1)
            : throw new ArgumentException(
                $"An image is rows, channels, height and width, not {x}. Declare the column's size as (channels, height, width), or use Reshape.");
}
