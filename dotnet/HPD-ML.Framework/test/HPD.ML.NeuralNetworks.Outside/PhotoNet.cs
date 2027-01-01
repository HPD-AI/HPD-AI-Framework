using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>Tells kinds of photos apart. BatchNorm and Dropout act differently in training.</summary>
public partial class PhotoNet(int classes) : Module
{
    readonly Conv2D edges = new(8), shapes = new(16);
    readonly BatchNorm even = new();
    readonly Dropout forget = new(0.2f);
    readonly Dense output = new(classes);

    protected override Tensor Compute(Tensor x)
    {
        x = MaxPool(x | edges | even | Relu, 2);
        x = MaxPool(x | shapes | Relu, 2);
        return x | Flatten | forget | output;
    }
}
