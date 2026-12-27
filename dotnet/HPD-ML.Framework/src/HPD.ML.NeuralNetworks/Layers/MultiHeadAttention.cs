namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Lets every position of a row look at the others, several ways at once, as transformers do. It takes rows, positions
/// and width, and gives the same shape.
/// </summary>
/// <param name="heads">How many ways it looks at once. The width must be a multiple of it.</param>
/// <param name="causal">Whether a position may only look at itself and those before it, as in writing text.</param>
public sealed partial class MultiHeadAttention(int heads, bool causal = false) : Module
{
    private readonly Weight queries = new(), keys = new(), values = new(), output = new();

    public override Tensor Forward(Tensor x)
    {
        if (x.Shape.Count != 3 || heads < 1 || x.Shape[2] % heads != 0)
            throw new ArgumentException(
                $"MultiHeadAttention takes rows, positions and a width that is a multiple of {heads}, not {x}.");

        int rows = x.Shape[0], length = x.Shape[1], width = x.Shape[2];
        Tensor Heads(Weight weight)
            => Tensor.Permute(Tensor.Reshape(Tensor.MatMul(x, weight.Of(width, width)), rows, length, heads, width / heads), 0, 2, 1, 3);

        var seen = Tensor.Attend(Heads(queries), Heads(keys), Heads(values), causal);
        return Tensor.MatMul(Tensor.Reshape(Tensor.Permute(seen, 0, 2, 1, 3), rows, length, width), output.Of(width, width));
    }
}
