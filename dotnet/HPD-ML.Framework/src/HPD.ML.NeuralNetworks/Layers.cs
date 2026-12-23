namespace HPD.ML.NeuralNetworks;
using static Tensor;

public sealed partial class Dense(int size) : Module
{
    private readonly Weight weights = new(), bias = new(Start.Zeros);
    public override Tensor Forward(Tensor x) => MatMul(x, weights.Of(x.Shape[^1], size)) + bias.Of(size);
}
/// <summary>Looks for small patterns in an image. Keeps its size, unless stride is above 1.</summary>
public sealed partial class Conv2D(int filters, int size = 3, int stride = 1) : Module
{
    private readonly Weight weights = new(), bias = new(Start.Zeros);
    public override Tensor Forward(Tensor x) => Conv(x, weights.Of(filters, x.Shape[1], size, size), stride, size / 2) + bias.Of(filters, 1, 1);
}
/// <summary>Turns each word number into a list of learned numbers.</summary>
public sealed partial class Embedding(int words, int size) : Module
{
    private readonly Weight table = new();
    public override Tensor Forward(Tensor x) => Take(table.Of(words, size), x);
}
public sealed partial class Dropout(float rate) : Module
{
    public override Tensor Forward(Tensor x) => Training ? x * (Tensor.Random(x.Shape) > rate) * (1 / (1 - rate)) : x;
}
public sealed partial class LayerNorm : Module
{
    private readonly Weight scale = new(Start.Ones), shift = new(Start.Zeros);
    public override Tensor Forward(Tensor x)
    {
        var c = x - Mean(x, -1);
        return c / Sqrt(Mean(c * c, -1) + 1e-5f) * scale.Of(x.Shape[^1]) + shift.Of(x.Shape[^1]);
    }
}
/// <summary>Evens out each channel: by the batch in training, by the running averages when predicting.</summary>
public sealed partial class BatchNorm : Module
{
    private readonly Weight scale = new(Start.Ones), shift = new(Start.Zeros);
    private readonly State mean = new(), spread = new(Start.Ones);
    public override Tensor Forward(Tensor x)
    {
        int[] each = [1, x.Shape[1], .. Enumerable.Repeat(1, x.Shape.Count - 2)], others = [0, .. Enumerable.Range(2, x.Shape.Count - 2)];
        Tensor m = mean.Of(each), v = spread.Of(each);
        if (Training)
        {
            var (oldM, oldV) = (m, v);
            m = Mean(x, others); v = Mean((x - m) * (x - m), others);
            mean.Set(oldM * 0.9f + m * 0.1f); spread.Set(oldV * 0.9f + v * 0.1f);
        }
        return (x - m) / Sqrt(v + 1e-5f) * scale.Of(each) + shift.Of(each);
    }
}
