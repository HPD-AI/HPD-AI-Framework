using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

// PlainNet, CallNet and PipeNet are one network, written in three ways.

public partial class PlainNet : Module
{
    readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => output.Forward(Relu(hidden.Forward(x)));
}

public partial class CallNet : Module
{
    readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => Output(Relu(Hidden(x)));
}

public partial class PipeNet : Module
{
    readonly Dense hidden = new(16), output = new(1);

    protected override Tensor Compute(Tensor x) => x | hidden | Relu | output;
}

/// <summary>Layers in an array, and a function that comes from the project itself.</summary>
public partial class DeepNet : Module
{
    readonly Dense[] layers = [new(16), new(16), new(16)];
    readonly Dense output = new(1);

    protected override Tensor Compute(Tensor x)
    {
        foreach (var layer in layers) x |= layer;
        return x | Tensor.Swish | output;
    }
}

/// <summary>Reads as if the library had it.</summary>
public static class MoreMath
{
    extension(Tensor)
    {
        public static Tensor Swish(Tensor x) => x * Sigmoid(x);
    }
}
