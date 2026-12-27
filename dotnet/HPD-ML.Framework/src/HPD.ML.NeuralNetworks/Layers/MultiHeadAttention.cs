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
/// <param name="bias">Whether each of its four products also adds learned numbers, as GPT-2's do.</param>
public sealed partial class MultiHeadAttention(int heads, bool causal = false, int remember = 0, bool bias = false) : Module
{
    private readonly Weight queries = new(), keys = new(), values = new(), output = new();
    private readonly Weight? queryBias = bias ? new(Start.Zeros) : null, keyBias = bias ? new(Start.Zeros) : null,
        valueBias = bias ? new(Start.Zeros) : null, outputBias = bias ? new(Start.Zeros) : null;
    private readonly Cache seenKeys = new(), seenValues = new(), read = new();

    public override Tensor Forward(Tensor x)
    {
        if (x.Shape.Count != 3 || heads < 1 || x.Shape[2] % heads != 0)
            throw new ArgumentException(
                $"MultiHeadAttention takes rows, positions and a width that is a multiple of {heads}, not {x}.");
        if (remember < 0 || remember > 0 && !causal)
            throw new InvalidOperationException(
                "Only a causal MultiHeadAttention can remember: an earlier position would have to look at what comes later.");

        int rows = x.Shape[0], length = x.Shape[1], width = x.Shape[2];
        Tensor Product(Tensor y, Weight weight, Weight? added)
        {
            var product = Tensor.MatMul(y, weight.Of(width, width));
            return added is null ? product : product + added.Of(width);
        }
        Tensor Heads(Weight weight, Weight? added)
            => Tensor.Permute(Tensor.Reshape(Product(x, weight, added), rows, length, heads, width / heads), 0, 2, 1, 3);

        var recording = Recording.Current!;
        if (!recording.Training)
        {
            if (remember > 0)
                recording.Room = Math.Min(recording.Room, remember);
            else
                recording.Forgets = true;
        }

        var seen = remember > 0 && !recording.Training
            ? Remembering(Heads(queries, queryBias), Heads(keys, keyBias), Heads(values, valueBias))
            : Tensor.Attend(Heads(queries, queryBias), Heads(keys, keyBias), Heads(values, valueBias), causal);
        return Product(Tensor.Reshape(Tensor.Permute(seen, 0, 2, 1, 3), rows, length, width), output, outputBias);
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

        // Each new position looks at all before it and itself, and at nothing that is not yet written.
        var places = Tensor.Reshape(Tensor.Range(remember), 1, remember);
        var last = Tensor.Reshape(Tensor.Range(length), length, 1) + before;
        var scores = Tensor.MatMul(query, Tensor.Transpose(allKeys)) * (1 / MathF.Sqrt(size));
        scores = Tensor.Where(places > last, -1e30f, scores);
        return Tensor.MatMul(Tensor.Softmax(scores), allValues);
    }
}
