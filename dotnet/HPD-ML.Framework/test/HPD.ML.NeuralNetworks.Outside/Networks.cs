using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;
namespace CustomerNet;

public partial class PhotoNet(int classes) : Module
{
    readonly Conv2D edges = new(8), shapes = new(16);
    readonly BatchNorm even = new();
    readonly Dropout forget = new(0.2f);
    readonly Dense output = new(classes);

    public override Tensor Forward(Tensor x)
    {
        x = MaxPool(Relu(even.Forward(edges.Forward(x))), 2);
        x = MaxPool(Relu(shapes.Forward(x)), 2);
        return output.Forward(forget.Forward(Flatten(x)));
    }
}

/// <summary>A layer the library does not have: every word looks at the other words.</summary>
public partial class Attention(int size) : Module
{
    readonly Dense question = new(size), key = new(size), value = new(size);
    public Tensor Forward(Tensor x, Tensor real)
    {
        var match = MatMul(question.Forward(x), Transpose(key.Forward(x))) * (1 / MathF.Sqrt(size));
        var hide = (1f - Reshape(real, x.Shape[0], 1, -1)) * -1e9f;
        return MatMul(Softmax(match + hide), value.Forward(x));
    }
}

public partial class ReviewNet(int words, int size) : Module
{
    readonly Embedding meaning = new(words, size), place = new(64, size);
    readonly Attention attention = new(size);
    readonly LayerNorm even = new();
    readonly Dense hidden = new(size), output = new(1);

    public override Tensor Forward(Tensor x)
    {
        var real = x > 0f; // 0 only fills up short texts
        var h = meaning.Forward(x) + place.Forward(Range(x.Shape[1]));
        h = Relu(hidden.Forward(even.Forward(h + attention.Forward(h, real))));
        return output.Forward(Flatten(Sum(h * Reshape(real, x.Shape[0], -1, 1), 1)));
    }
}

/// <summary>Reads a photo and ordinary columns together.</summary>
public partial class BothNet : Module
{
    readonly Conv2D look = new(8);
    readonly Dense facts = new(8), squeeze = new(8), hidden = new(16), output = new(1);
    public override Tensor Forward(Columns x)
    {
        var photo = Flatten(MaxPool(Relu(look.Forward(x["Photo"])), 4));
        return output.Forward(Relu(hidden.Forward(Relu(facts.Forward(x["Facts"])) + squeeze.Forward(photo))));
    }
}
