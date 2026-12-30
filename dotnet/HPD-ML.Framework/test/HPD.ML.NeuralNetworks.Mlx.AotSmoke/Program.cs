// Nothing here names the MLX package: the source generator installs it. So this checks that the generator did, that the
// library is loaded and called in an application published ahead of time, and that the answers of a training step are
// right. On a Mac with Apple silicon it needs nothing set; elsewhere HPD_ML_MLX names the library, which then runs on
// the CPU.
using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

// Printed for each operation of a step: the kernel it took.
Environment.SetEnvironmentVariable("HPD_ML_KERNELS", "1");

var failed = false;
var (m, k, n) = (64, 100, 37);
// Whole numbers this small add up exactly in any order, so the answers must be equal to the bit.
float[] a = Numbers(m * k), b = Numbers(k * n);
var result = new Step(x => [MatMul(x[0], x[1])], training: false).Run(new(a, m, k), new(b, k, n))[0].Data;
Check($"MatMul {m}x{k}x{n}", result.AsSpan().SequenceEqual(Naive(a, b, m, k, n)));

// Held values: a weight and what Adam remembers of it stay on the device from step to step.
var weight = new Weight(Start.Ones);
var adam = new Adam(0.1f);
var train = new Step(x =>
{
    var off = x[0] * weight.Of(1, 1) - 3f;
    var loss = Sum(off * off);
    adam.Update(Gradients.Of(loss));
    return [loss];
});
float first = (float)train.Run(new Values([1], 1, 1))[0], last = first;
for (int i = 0; i < 30; i++)
    last = (float)train.Run(new Values([1], 1, 1))[0];
Check($"A loss that goes down: {first} to {last}", first == 4 && last < 0.5f);
return failed ? 1 : 0;

void Check(string what, bool good)
{
    Console.WriteLine($"{(good ? "ok  " : "FAIL")} {what}");
    failed |= !good;
}

static float[] Numbers(int count) => [.. Enumerable.Range(0, count).Select(i => (float)(i % 7 - 3))];

static float[] Naive(float[] a, float[] b, int m, int k, int n)
{
    var result = new float[m * n];
    for (int r = 0; r < m; r++)
    for (int i = 0; i < k; i++)
    for (int c = 0; c < n; c++)
        result[r * n + c] += a[r * k + i] * b[i * n + c];
    return result;
}
