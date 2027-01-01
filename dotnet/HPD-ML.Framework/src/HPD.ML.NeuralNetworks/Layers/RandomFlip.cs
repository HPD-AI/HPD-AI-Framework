namespace HPD.ML.NeuralNetworks;

/// <summary>
/// While training, mirrors about half of the photos, so that left and right do not matter. The network then learns
/// from more different photos than there are. Predictions see every photo as it is.
/// </summary>
/// <remarks>Leave it out where left and right mean something, such as in photos of text.</remarks>
public sealed partial class RandomFlip : Module
{
    protected override Tensor Compute(Tensor x)
    {
        if (x.Shape.Count != 4)
            throw new ArgumentException($"A photo is rows, channels, height and width, not {x}.");
        if (!Training)
            return x;

        int width = x.Shape[3];
        var mirror = new float[width * width]; // ones from the lower left to the upper right
        for (int i = 0; i < width; i++)
            mirror[i * width + width - 1 - i] = 1;
        return Tensor.Where(Tensor.Random([x.Shape[0], 1, 1, 1]) > 0.5f, Tensor.MatMul(x, Tensor.Constant(mirror, width, width)), x);
    }
}
