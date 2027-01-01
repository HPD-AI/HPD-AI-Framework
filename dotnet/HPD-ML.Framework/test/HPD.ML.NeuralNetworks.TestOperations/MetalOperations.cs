namespace HPD.ML.NeuralNetworks.TestOperations;

/// <summary>Here and not in the engine's tests: the generator there would install the engine in every test.</summary>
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
    // Its limit and its sign are of the whole sum, so k does not add up: nothing says it does.
    [Operation("rk, rk -> r", NoGradient = true, Gpu = true)]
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
            result[r] = MathF.Max(-limit, MathF.Min(limit, sum)) + (sum > 0 ? 7 % 3 : -1) / 8f;
        }
    }
}
