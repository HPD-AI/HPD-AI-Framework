namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>The linear algebra is loops, some inside others, so every engine is run through it once.</summary>
public class LinearEngineTests
{
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void LinearAlgebra_GivesWhatTheProcessorGives(string engine)
    {
        Tensor a = new(Op.Input, [2, 5, 5]), b = new(Op.Input, [2, 5, 2]);
        var positive = MatMul(a, Transpose(a)) + Constant([.. Enumerable.Range(0, 25).Select(i => i % 6 == 0 ? 5f : 0f)], 5, 5);
        var solved = Solve(positive, b);
        var (sign, logAbs) = LogDeterminant(positive);
        Tensor[] results =
        [
            Cholesky(positive), solved, Inverse(positive), sign, logAbs, QR(a).R, SymmetricEigen(positive).Values, SVD(a).Values,
            Gradients.Of(Sum(solved), a)
        ];

        var random = new Random(6);
        float[][] numbers =
        [
            [.. Enumerable.Range(0, a.Length).Select(_ => random.NextSingle() * 2 - 1)],
            [.. Enumerable.Range(0, b.Length).Select(_ => random.NextSingle() * 2 - 1)]
        ];
        var graph = new Graph([a, b], results);
        var expected = new CpuEngine().Prepared(graph).Run(numbers);
        var actual = Engines.Named(engine).Make().Prepared(graph).Run(numbers);
        for (int o = 0; o < expected.Length; o++)
        {
            float largest = MathF.Max(1, expected[o].Max(MathF.Abs));
            for (int i = 0; i < expected[o].Length; i++)
                Assert.True(
                    MathF.Abs(expected[o][i] - actual[o][i]) <= 1e-3f * largest,
                    $"result {o}, number {i} is {actual[o][i]:R}, but should be {expected[o][i]:R}.");
        }
    }
}
