namespace HPD.ML.NeuralNetworks;

using System.Text.Json;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>One block of <see cref="Gpt2"/>.</summary>
public sealed partial class Gpt2Block(int width, int heads, int remember) : Module
{
    private readonly LayerNorm first = new(), second = new();
    private readonly MultiHeadAttention attention = new(heads, causal: true, remember: remember, bias: true);
    private readonly Dense wide = new(width * 4), back = new(width);

    /// <summary>What evens out the input of the attention.</summary>
    public LayerNorm First => first;

    /// <summary>The attention, which <see cref="Shard.Heads"/> splits.</summary>
    public MultiHeadAttention Attention => attention;

    /// <summary>What evens out the input of the two layers after the attention.</summary>
    public LayerNorm Second => second;

    /// <summary>The first of those, which <see cref="Shard.Outputs"/> splits.</summary>
    public Dense Wide => wide;

    /// <summary>The second, which <see cref="Shard.Inputs"/> splits, to go with a split <see cref="Wide"/>.</summary>
    public Dense Back => back;

    protected override Tensor Compute(Tensor x)
    {
        x += attention.Forward(first.Forward(x));
        return x + back.Forward(Gelu(wide.Forward(second.Forward(x))));
    }
}

/// <summary>
/// GPT-2: it takes rows of word numbers and gives, at each position, a score for every word to come next. It remembers
/// what it has read, so a <see cref="Step"/> that predicts takes a text bit by bit.
/// </summary>
/// <param name="words">How many different word numbers there are.</param>
/// <param name="positions">The longest text.</param>
/// <param name="width">How many numbers each position carries.</param>
/// <param name="layers">How many blocks.</param>
/// <param name="heads">How many ways each block looks at once.</param>
public sealed partial class Gpt2(int words, int positions, int width, int layers, int heads) : Module
{
    // Also used for the output, as GPT-2 does.
    private readonly Weight table = new() { LookedUp = true };
    private readonly Positions places = new(positions);
    private readonly Gpt2Block[] blocks = [.. Enumerable.Range(0, layers).Select(_ => new Gpt2Block(width, heads, positions))];
    private readonly LayerNorm last = new();

    /// <summary>The numbers of each word, which the output is multiplied with too.</summary>
    public Weight Table => table;

    /// <summary>The numbers of each position.</summary>
    public Positions Positions => places;

    /// <summary>The blocks, first to last.</summary>
    public IReadOnlyList<Gpt2Block> Blocks => blocks;

    /// <summary>What evens out what the last block gives.</summary>
    public LayerNorm Last => last;

    protected override Tensor Compute(Tensor x)
    {
        var numbers = table.Of(words, width);
        var y = places.Forward(Take(numbers, x));
        foreach (var block in blocks)
            y = block.Forward(y);
        return MatMulTransposed(last.Forward(y), numbers);
    }

    /// <summary>
    /// The network of a folder as published on Hugging Face, with its <c>config.json</c> and <c>model.safetensors</c>.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <param name="format">
    /// <see cref="WeightFormat.Int8"/> or <see cref="WeightFormat.Int4"/> to make its matrices small as they are read, one
    /// at a time, as <see cref="Module.Shrink"/> does.
    /// </param>
    public static Gpt2 FromFolder(string folder, WeightFormat format = WeightFormat.Float)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "config.json")));
        var settings = config.RootElement;
        int Number(string name) => settings.GetProperty(name).GetInt32();
        bool Has(string name, out JsonElement value)
            => settings.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

        // What would change the numbers and is not built here is refused.
        if (Has("model_type", out var type) && type.GetString() != "gpt2"
            || Has("activation_function", out var activation) && activation.GetString() is not ("gelu_new" or "gelu_pytorch_tanh")
            || Has("layer_norm_epsilon", out var epsilon) && epsilon.GetDouble() != 1e-5
            || Has("n_inner", out var inner) && inner.GetInt32() != 4 * Number("n_embd")
            || Has("scale_attn_weights", out var scaled) && !scaled.GetBoolean()
            || Has("scale_attn_by_inverse_layer_idx", out var byLayer) && byLayer.GetBoolean()
            || Has("tie_word_embeddings", out var tied) && !tied.GetBoolean()
            || Has("add_cross_attention", out var cross) && cross.GetBoolean())
            throw new InvalidDataException($"'{folder}' holds a variation of GPT-2 that is not built here.");

        var network = new Gpt2(Number("vocab_size"), Number("n_positions"), Number("n_embd"), Number("n_layer"), Number("n_head"));
        var file = SafeTensorsFile.Open(Path.Combine(folder, "model.safetensors"));
        // Some files name everything under "transformer.", and some do not.
        string prefix = file.Names.Contains("transformer.wte.weight") ? "transformer." : "";
        // An output of its own in the file is another network: this one uses the word table.
        if (file.Names.Contains("lm_head.weight") && !file.Read("lm_head.weight").AsSpan().SequenceEqual(file.Read(prefix + "wte.weight")))
            throw new InvalidDataException(
                $"'{folder}' holds an lm_head.weight that is not its word table. GPT-2 gives its output through the table, " +
                "and a network with an output of its own is not built here.");
        network.Load(
            file,
            name => Where(name, prefix),
            name => name == "lm_head.weight" || name.EndsWith(".attn.bias", StringComparison.Ordinal)
                || name.EndsWith(".attn.masked_bias", StringComparison.Ordinal),
            format);
        return network;
    }

    private static FromFile Where(string name, string prefix)
    {
        if (name == "table")
            return new(prefix + "wte.weight");
        if (name == "places.table")
            return new(prefix + "wpe.weight");
        if (name.StartsWith("last.", StringComparison.Ordinal))
            return new(prefix + "ln_f." + (name.EndsWith("scale", StringComparison.Ordinal) ? "weight" : "bias"));

        // blocks[3].attention.queryBias
        int close = name.IndexOf(']');
        string block = $"{prefix}h.{name["blocks[".Length..close]}.";
        // Queries, keys and values lie side by side in one tensor of the file.
        FromFile Third(string tensor, int which) => new(block + "attn.c_attn." + tensor, which, 3);
        return name[(close + 2)..] switch
        {
            "first.scale" => new(block + "ln_1.weight"),
            "first.shift" => new(block + "ln_1.bias"),
            "second.scale" => new(block + "ln_2.weight"),
            "second.shift" => new(block + "ln_2.bias"),
            "attention.query" => Third("weight", 0),
            "attention.queryBias" => Third("bias", 0),
            "attention.key" => Third("weight", 1),
            "attention.keyBias" => Third("bias", 1),
            "attention.value" => Third("weight", 2),
            "attention.valueBias" => Third("bias", 2),
            "attention.output" => new(block + "attn.c_proj.weight"),
            "attention.outputBias" => new(block + "attn.c_proj.bias"),
            "wide.weights" => new(block + "mlp.c_fc.weight"),
            "wide.bias" => new(block + "mlp.c_fc.bias"),
            "back.weights" => new(block + "mlp.c_proj.weight"),
            "back.bias" => new(block + "mlp.c_proj.bias"),
            _ => throw new InvalidOperationException($"GPT-2 has no weight '{name}'.")
        };
    }
}
