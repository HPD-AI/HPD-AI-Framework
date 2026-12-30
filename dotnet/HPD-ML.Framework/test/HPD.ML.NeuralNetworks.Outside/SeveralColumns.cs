using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>Reads the columns 'Photo' and 'Facts'. The parameters of Forward name them.</summary>
public partial class NamedNet : Module
{
    readonly Conv2D look = new(8);
    readonly Dense facts = new(8), squeeze = new(8), hidden = new(16), output = new(1);

    private Tensor Compute(Tensor photo, Tensor facts)
    {
        var seen = photo | look | Relu | (x => MaxPool(x, 4)) | Flatten | squeeze;
        return (Facts(facts) | Relu) + seen | hidden | Relu | output;
    }
}

/// <summary>The same network, which asks for its columns by name.</summary>
public partial class BothNet : Module
{
    readonly Conv2D look = new(8);
    readonly Dense facts = new(8), squeeze = new(8), hidden = new(16), output = new(1);

    protected override Tensor Compute(Columns x)
    {
        var seen = x["Photo"] | look | Relu | (photo => MaxPool(photo, 4)) | Flatten | squeeze;
        return (Facts(x["Facts"]) | Relu) + seen | hidden | Relu | output;
    }
}
