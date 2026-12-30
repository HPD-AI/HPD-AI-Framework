using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>A layer in which every word looks at the other words.</summary>
public partial class Attention(int size) : Module
{
    readonly Dense question = new(size), key = new(size), value = new(size);

    /// <param name="real">1 for a word, and 0 for a place that only fills up a short text.</param>
    private Tensor Compute(Tensor x, Tensor real)
    {
        var match = MatMul(Question(x), Transpose(Key(x))) * (1 / MathF.Sqrt(size));
        var hide = (1f - Reshape(real, x.Shape[0], 1, -1)) * -1e9f;
        return MatMul(Softmax(match + hide), Value(x));
    }
}

/// <summary>Reads a text as a list of word numbers, in which 0 fills up short texts.</summary>
public partial class ReviewNet(int words, int size) : Module
{
    readonly Embedding meaning = new(words, size), place = new(64, size);
    readonly Attention attention = new(size);
    readonly LayerNorm even = new();
    readonly Dense hidden = new(size), output = new(1);

    protected override Tensor Compute(Tensor x)
    {
        var real = x > 0f;
        var text = Meaning(x) + Place(Range(x.Shape[1]));
        text = text + Attention(text, real) | even | hidden | Relu;
        return Sum(text * Reshape(real, x.Shape[0], -1, 1), 1) | Flatten | output;
    }
}
