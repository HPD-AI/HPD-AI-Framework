using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;
namespace CustomerNet;

public partial class CallNet : Module
{
    readonly Dense hidden = new(16), output = new(1);
    public override Tensor Forward(Tensor x) => Output(Relu(Hidden(x)));
}
public partial class PipeNet : Module
{
    readonly Dense hidden = new(16), output = new(1);
    public override Tensor Forward(Tensor x) => x | hidden | Relu | output;
}
public partial class PlainNet : Module
{
    readonly Dense hidden = new(16), output = new(1);
    public override Tensor Forward(Tensor x) => output.Forward(Relu(hidden.Forward(x)));
}
public partial class NamedNet : Module
{
    readonly Conv2D look = new(8);
    readonly Dense facts = new(8), squeeze = new(8), hidden = new(16), output = new(1);
    public Tensor Forward(Tensor photo, Tensor facts)
    {
        var seen = Look(photo) | Relu | (x => MaxPool(x, 4)) | Flatten | squeeze;
        return (Facts(facts) | Relu) + seen | hidden | Relu | output;
    }
}
/// <summary>Someone else's addition. It reads as if it were built in.</summary>
public static class MyMath { extension(Tensor x) { public Tensor Squared => x * x; } extension(Tensor) { public static Tensor Swish(Tensor v) => v * Sigmoid(v); } }
public partial class DeepNet : Module
{
    readonly Dense[] layers = [new(16), new(16), new(16)]; readonly Dense output = new(1);
    public override Tensor Forward(Tensor x) { foreach (var layer in layers) x |= layer; return x | Tensor.Swish | output; }
}
