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
/// <remarks>
/// Queries, keys, values and what comes out each have weights of their own, so that each can be shared among devices by
/// heads.
/// </remarks>
/// <param name="heads">How many ways it looks at once. The width must be a multiple of it.</param>
/// <param name="causal">Whether a position may only look at itself and those before it, as in writing text.</param>
/// <param name="remember">How many positions it can remember while predicting, or 0 to remember none.</param>
/// <param name="bias">Whether each of its four products also adds learned numbers, as GPT-2's do.</param>
/// <param name="ternary">Whether its weights are -1, 0 or 1 in a model (<see cref="WeightFormat.Ternary"/>), as
/// <see cref="Dense"/>'s can be. Put a <see cref="LayerNorm"/> in front then.</param>
public sealed partial class MultiHeadAttention(
    int heads, bool causal = false, int remember = 0, bool bias = false, bool ternary = false) : Module
{
    private readonly Weight query = Made(ternary, 1, heads), key = Made(ternary, 1, heads), value = Made(ternary, 1, heads),
        output = Made(ternary, 0, heads);
    private readonly Weight? queryBias = Added(bias, heads), keyBias = Added(bias, heads), valueBias = Added(bias, heads),
        outputBias = bias ? new(Start.Zeros) : null;
    private readonly Cache seenKeys = new(), seenValues = new(), read = new() { PerRow = false };

    // The axis that is made of the heads, one after another: a split of it falls between two of them.
    private static Weight Made(bool ternary, int axis, int heads)
        => new(format: ternary ? WeightFormat.Ternary : WeightFormat.Float) { Blocks = new(axis, heads) };

    private static Weight? Added(bool bias, int heads) => bias ? new(Start.Zeros) { Blocks = new(0, heads) } : null;

    /// <summary>The weights of the queries: width by width, the heads one after another.</summary>
    public Weight Query => query;

    /// <summary>The weights of the keys.</summary>
    public Weight Key => key;

    /// <summary>The weights of the values.</summary>
    public Weight Value => value;

    /// <summary>The weights of what comes out.</summary>
    public Weight Output => output;

    /// <summary>What is added to the queries, or null if the layer was made without biases.</summary>
    public Weight? QueryBias => queryBias;

    /// <summary>What is added to the keys, or null.</summary>
    public Weight? KeyBias => keyBias;

    /// <summary>What is added to the values, or null.</summary>
    public Weight? ValueBias => valueBias;

    /// <summary>What is added to what comes out, or null.</summary>
    public Weight? OutputBias => outputBias;

    /// <summary>
    /// By <see cref="Shard.Heads"/>: each device has some of the heads, and what comes out is added up from their parts.
    /// </summary>
    protected override void Splits(SplitRules splits)
    {
        splits.Along(Shard.Heads, query, 1);
        splits.Along(Shard.Heads, key, 1);
        splits.Along(Shard.Heads, value, 1);
        splits.Along(Shard.Heads, output, 0);
        // These have one number for each that their products give.
        splits.Follows(queryBias, 0, query, 1);
        splits.Follows(keyBias, 0, key, 1);
        splits.Follows(valueBias, 0, value, 1);
    }

    protected override Tensor Compute(Tensor x)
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
            var product = weight.Multiply(y, width);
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

        Tensor queries = Heads(query, queryBias), keys = Heads(key, keyBias), values = Heads(value, valueBias);
        var seen = remember > 0 && !recording.Training
            ? Remembering(queries, keys, values)
            : Tensor.Attend(queries, keys, values, causal);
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

        return Tensor.Attend(query, allKeys, allValues, causal: true, before);
    }
}
