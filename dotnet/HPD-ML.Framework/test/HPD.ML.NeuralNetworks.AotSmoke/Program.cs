// Ahead-of-time compilation chooses processor instructions when the program is built, not when it runs. A loop that
// only asks for wide vectors then gets the oldest processor's, and can be a hundred times slower while still correct.
// So this checks both the answers and the speed.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

var failed = false;

// Whole numbers this small add up exactly, so the answers must be equal to the bit.
foreach (var (m, k, n) in new[] { (1, 1, 1), (2, 50, 20), (3, 7, 41), (5, 9, 33), (64, 100, 37), (130, 300, 65) })
{
    var (a, b) = (Numbers(m * k), Numbers(k * n));
    var step = new Step(x => [MatMul(x[0], x[1])], training: false);
    Check($"MatMul {m}x{k}x{n}", step.Run(new(a, m, k), new(b, k, n))[0].Data.AsSpan().SequenceEqual(Naive(a, b, m, k, n)));
}

// How many times faster than the plainest loop, which the same compiler builds. The fast loops are tens of times
// faster; without the right instructions they are slower than the plain one.
foreach (var (name, m, k, n, least) in new[] { ("large", 512, 512, 512, 8.0), ("few rows", 3, 4096, 4096, 1.5) })
{
    var (a, b) = (Numbers(m * k), Numbers(k * n));
    var step = new Step(x => [MatMul(x[0], x[1])], training: false);
    var (left, right) = (new Values(a, m, k), new Values(b, k, n));
    var ours = Fastest(() => step.Run(left, right));
    var plain = Fastest(() => Naive(a, b, m, k, n));
    Check($"MatMul {name}: {plain / ours:F1} times the plain loop, at least {least} is needed", plain / ours >= least);
}

return failed ? 1 : 0;

void Check(string what, bool good)
{
    Console.WriteLine($"{(good ? "ok  " : "FAIL")} {what}");
    failed |= !good;
}

static float[] Numbers(int count) => [.. Enumerable.Range(0, count).Select(i => (float)(i % 7 - 3))];

[MethodImpl(MethodImplOptions.NoInlining)]
static float[] Naive(float[] a, float[] b, int m, int k, int n)
{
    var result = new float[m * n];
    for (int r = 0; r < m; r++)
    for (int i = 0; i < k; i++)
    for (int c = 0; c < n; c++)
        result[r * n + c] += a[r * k + i] * b[i * n + c];
    return result;
}

static double Fastest(Action run)
{
    var best = double.MaxValue;
    run();
    for (int i = 0; i < 5; i++)
    {
        var watch = Stopwatch.StartNew();
        run();
        best = Math.Min(best, watch.Elapsed.TotalSeconds);
    }
    return best;
}
