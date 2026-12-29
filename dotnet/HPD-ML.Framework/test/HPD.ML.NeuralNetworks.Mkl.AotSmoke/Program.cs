// Nothing here names the MKL package: the source generator installs it. So this checks that the generator did, that the
// library is found in an application published ahead of time, and that its answers are right.
using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

// Printed for each operation that is compiled: the kernel it took.
Environment.SetEnvironmentVariable("HPD_ML_KERNELS", "1");
var console = Console.Out;
var kernels = new StringWriter();
Console.SetOut(kernels);

var failed = false;
foreach (var (m, k, n) in new[] { (64, 100, 37), (512, 512, 512) })
{
    // Whole numbers this small add up exactly in any order, so the answers must be equal to the bit.
    float[] a = Numbers(m * k), b = Numbers(k * n);
    var step = new Step(x => [MatMul(x[0], x[1])], training: false);
    var result = step.Run(new(a, m, k), new(b, k, n))[0].Data;
    Check($"MatMul {m}x{k}x{n}", result.AsSpan().SequenceEqual(Naive(a, b, m, k, n)));
}
Check("MKL was taken", kernels.ToString().Contains("with the mkl kernel"));
return failed ? 1 : 0;

void Check(string what, bool good)
{
    console.WriteLine($"{(good ? "ok  " : "FAIL")} {what}");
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
