namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Mlx;

public static partial class MetalOperations
{
    [Operation("rk, rk -> r", Adds = "k", NoGradient = true, Threads = "r")]
    public static partial Tensor RowDot(Tensor a, Tensor b);

    private static void RowDotCpu(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> result, int k)
    {
        for (int r = 0; r < result.Length; r++)
        {
            float sum = 0;
            for (int i = r * k; i < (r + 1) * k; i++)
                sum += a[i] * b[i];
            result[r] = sum;
        }
    }

    private const string RowDotMetal = """
        uint row = thread_position_in_grid.x;
        float sum = 0;
        for (int i = row * k; i < int(row + 1) * k; i++)
            sum += input0[i] * input1[i];
        output[row] = sum;
        """;

    /// <summary>No Metal is written for it: the C# is translated.</summary>
    [Operation("rk, rk -> r", Adds = "k", NoGradient = true, Gpu = true)]
    public static partial Tensor Clipped(Tensor a, Tensor b);

    private static void ClippedCpu(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> result, int k)
    {
        const float limit = 0.25f;
        for (int r = 0; r < result.Length; r++)
        {
            float sum = 0;
            for (int i = r * k; i < (r + 1) * k; i++)
            {
                if (a[i] < 0)
                    continue;
                sum += MathF.Tanh(a[i]) * b[i];
            }
            result[r] = MathF.Max(-limit, MathF.Min(limit, sum)) + (r % 3) / 8f;
        }
    }
}

/// <summary>An operation of one's own on MLX, which runs its Metal code on a Mac's graphics processor.</summary>
public class UserOperationMetalTests
{
    private static Values Random(int seed, params int[] shape)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, shape.Aggregate(1, (n, s) => n * s)).Select(_ => random.NextSingle() - 0.5f)], shape);
    }

    /// <summary>With a graphics processor Check compares the Metal code with the C#. Without one the step is refused.</summary>
    [MlxFact]
    public void TheMetalCodeGivesWhatTheCSharpGives_OrTheStepIsRefused()
    {
        var engine = new MlxEngine();
        using var used = Engine.Use(engine);
        var step = new Step(x => [MetalOperations.RowDot(x[0], x[1])]);
        Values a = Random(1, 4000, 32), b = Random(2, 4000, 32);

        if (!engine.Library.Gpu)
        {
            var refused = Assert.ThrowsAny<NotSupportedException>(() => step.Run(a, b));
            Assert.Contains("MLX has no graphics processor", refused.Message);
            return;
        }
        MetalOperations.RowDotOperation.Check();
        var result = step.Run(a, b)[0].Data;
        for (int r = 0; r < 4000; r++)
            Assert.Equal(Enumerable.Range(r * 32, 32).Sum(i => a.Data[i] * b.Data[i]), result[r], 1e-4f);
    }

    [MlxFact]
    public void TheTranslatedCodeGivesWhatTheCSharpGives()
    {
        var engine = new MlxEngine();
        if (!engine.Library.Gpu)
            return;
        using var used = Engine.Use(engine);
        MetalOperations.ClippedOperation.Check();

        Values a = Random(1, 500, 32), b = Random(2, 500, 32);
        var made = new Step(x => [MetalOperations.Clipped(x[0], x[1])]).Run(a, b)[0].Data;
        float[] expected;
        using (Engine.Use(new CpuEngine()))
            expected = new Step(x => [MetalOperations.Clipped(x[0], x[1])]).Run(a, b)[0].Data;
        for (int r = 0; r < 500; r++)
            Assert.Equal(expected[r], made[r], 1e-4f);
    }
}
