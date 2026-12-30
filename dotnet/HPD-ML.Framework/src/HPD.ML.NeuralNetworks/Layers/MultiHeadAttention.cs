namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Lets every position of a row look at the others, several ways at once, as transformers do. It takes rows, positions
/// and width, and gives the same shape.
/// </summary>
/// <remarks>
/// With <paramref name="remember"/>, predicting can be fed a text bit by bit: give it the start, then each new word
/// alone, and it gives what it would give for the whole text, without reading the earlier words again. What it keeps
/// belongs to the <see cref="Step"/> that runs it, and <see cref="Step.ClearCaches"/> starts a new text. Training takes
/// whole texts and remembers nothing.
/// </remarks>
/// <param name="heads">How many ways it looks at once. The width must be a multiple of it.</param>
/// <param name="causal">Whether a position may only look at itself and those before it, as in writing text.</param>
/// <param name="remember">How many positions it can remember while predicting, or 0 to remember none.</param>
/// <param name="bias">Whether each of its two products also adds learned numbers, as GPT-2's do.</param>
/// <param name="ternary">Whether its weights are -1, 0 or 1 in a model (<see cref="WeightFormat.Ternary"/>), as
/// <see cref="Dense"/>'s can be. Put a <see cref="LayerNorm"/> in front then.</param>
public sealed partial class MultiHeadAttention(
    int heads, bool causal = false, int remember = 0, bool bias = false, bool ternary = false) : Module
{
    // Queries, keys and values come out of one product, side by side.
    private readonly Weight inputs = new(format: ternary ? WeightFormat.Ternary : WeightFormat.Float),
        output = new(format: ternary ? WeightFormat.Ternary : WeightFormat.Float);
    private readonly Weight? inputBias = bias ? new(Start.Zeros) : null, outputBias = bias ? new(Start.Zeros) : null;
    private readonly Cache seenKeys = new(), seenValues = new(), read = new();

    protected override Tensor Compute(Tensor x)
    {
        if (x.Shape.Count != 3 || heads < 1 || x.Shape[2] % heads != 0)
            throw new ArgumentException(
                $"MultiHeadAttention takes rows, positions and a width that is a multiple of {heads}, not {x}.");
        if (remember < 0 || remember > 0 && !causal)
            throw new InvalidOperationException(
                "Only a causal MultiHeadAttention can remember: an earlier position would have to look at what comes later.");

        int rows = x.Shape[0], length = x.Shape[1], width = x.Shape[2];
        Tensor Product(Tensor y, Weight weight, Weight? added, int wide)
        {
            var product = weight.Multiply(y, wide);
            return added is null ? product : product + added.Of(wide);
        }
        var all = Product(x, inputs, inputBias, 3 * width);
        Tensor Heads(int which)
            => Tensor.Permute(Tensor.Reshape(Tensor.Slice(all, 2, which * width, width), rows, length, heads, width / heads), 0, 2, 1, 3);

        var recording = Recording.Current!;
        if (!recording.Training)
        {
            if (remember > 0)
                recording.Room = Math.Min(recording.Room, remember);
            else
                recording.Forgets = true;
        }

        var seen = remember > 0 && !recording.Training
            ? Remembering(Heads(0), Heads(1), Heads(2))
            : Tensor.Attend(Heads(0), Heads(1), Heads(2), causal);
        return Product(Tensor.Reshape(Tensor.Permute(seen, 0, 2, 1, 3), rows, length, width), output, outputBias, width);
    }

    // Attention over all that is remembered, and the new positions written into it.
    private Tensor Remembering(Tensor query, Tensor key, Tensor value)
    {
        int rows = query.Shape[0], length = query.Shape[2], size = query.Shape[3];
        if (length > remember)
            throw new ArgumentException($"{length} positions do not fit: it remembers {remember}.");

        var before = read.Of(1);
        seenKeys.Of(rows, heads, remember, size);
        seenValues.Of(rows, heads, remember, size);
        var allKeys = seenKeys.Write(key, 2, before);
        var allValues = seenValues.Write(value, 2, before);
        read.Set(before + length);

        return Tensor.Attend(query, allKeys, allValues, causal: true, before);
    }
}
