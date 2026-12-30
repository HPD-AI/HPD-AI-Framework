using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>
/// A dense layer with a low rank adapter (LoRA): two small matrices whose product is added to the large one. It says so,
/// and a split of the large one splits them with it.
/// </summary>
public partial class LowRankDense(int size, int rank) : Module
{
    private readonly Dense under = new(size);
    private readonly Weight down = new(), up = new();

    public Dense Under => under;

    public Weight Down => down;

    public Weight Up => up;

    protected override void Splits(SplitRules splits)
    {
        splits.Follows(down, 0, under.Weights, 0);
        splits.Follows(up, 1, under.Weights, 1);
    }

    protected override Tensor Compute(Tensor x)
        => under.Forward(x) + MatMul(MatMul(x, down.Of(x.Shape[^1], rank)), up.Of(rank, size));
}

/// <summary>Several small layers side by side in one matrix, whose sum comes out. It has a way of splitting of its own.</summary>
public partial class Experts(int count, int size) : Module
{
    /// <summary>Each device has some of the experts.</summary>
    public static readonly Shard ByExpert = new("experts");

    private readonly Weight weights = new() { Blocks = new(1, count) };

    public Weight Weights => weights;

    protected override void Splits(SplitRules splits) => splits.Along(ByExpert, weights, 1);

    protected override Tensor Compute(Tensor x)
    {
        var all = Reshape(MatMul(x, weights.Of(x.Shape[^1], count * size)), x.Shape[0], count, size);
        return Sum(all, 1);
    }
}

/// <summary>A network whose attention remembers what it has read, so that a step that predicts keeps caches.</summary>
public partial class Reader(int width, int heads) : Module
{
    private readonly Dense up = new(width), last = new(1);
    private readonly MultiHeadAttention attention = new(heads, causal: true, remember: 8);

    public MultiHeadAttention Attention => attention;

    protected override Tensor Compute(Tensor x)
    {
        int rows = x.Shape[0], length = x.Shape[1];
        var words = Reshape(up.Forward(Reshape(x, rows * length, 1)), rows, length, width);
        return last.Forward(Reshape(attention.Forward(words), rows, length * width));
    }
}
