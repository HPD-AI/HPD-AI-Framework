namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// With <see cref="Precision.Float16"/> an engine may compute matrix products in 16 bits. The results are then less
/// exact, so they are compared with those of the processor engine with more room.
/// </summary>
public class PrecisionTests
{
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void ProductsIn16Bits_AreNearThoseIn32(string engine)
    {
        var tested = Engines.Named(engine).Make();
        Tensor a = new(Op.Input, [3, 40, 65]), b = new(Op.Input, [3, 65, 17]);
        Tensor product;
        Tensor[] gradients;
        using (var recording = new Recording(training: true) { Half = true })
        {
            product = MatMul(a, b);
            var loss = Sum(product * product);
            gradients = [Gradients.Of(loss, a), Gradients.Of(loss, b)];
            recording.Complete();
        }

        var random = new Random(4);
        // Rows far larger and far smaller than what 16 bits reach, and one of zeros.
        float[] sizes = [1, 1e-9f, 1e9f, 0, 1e-3f, 300];
        float[][] numbers =
        [
            [.. Enumerable.Range(0, a.Length).Select(i => (random.NextSingle() * 2 - 1) * sizes[i / 65 % sizes.Length])],
            [.. Enumerable.Range(0, b.Length).Select(_ => random.NextSingle() * 2 - 1)]
        ];

        var graph = new Graph([a, b], [product, .. gradients]);
        var expected = new CpuEngine().Prepared(graph).Run(numbers);
        var actual = tested.Prepared(graph).Run(numbers);
        // Each row of each output against its own size, so that a row of small numbers is not hidden by a large one.
        int[] rows = [17, 65, 17];
        for (int o = 0; o < expected.Length; o++)
        for (int start = 0; start < expected[o].Length; start += rows[o])
        {
            float largest = expected[o][start..(start + rows[o])].Max(MathF.Abs);
            for (int i = start; i < start + rows[o]; i++)
                Assert.True(
                    MathF.Abs(expected[o][i] - actual[o][i]) <= 2e-3f * largest,
                    $"output {o}, number {i} is {actual[o][i]:R}, but should be {expected[o][i]:R}.");
        }
    }
}
