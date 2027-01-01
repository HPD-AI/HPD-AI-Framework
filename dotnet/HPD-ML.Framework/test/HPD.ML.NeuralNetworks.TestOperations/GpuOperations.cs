namespace HPD.ML.NeuralNetworks.TestOperations;

/// <summary>Here and not in the engine's tests: the generator there would install the engine in every test.</summary>
public static partial class GpuOperations
{
    [Operation("rk, rk -> r", Adds = "k", NoGradient = true, Threads = "r", Group = 1)]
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

    // One thread for each row, so the threads are as many as the rows.
    private const string RowDotCuda = """
        extern "C" __global__ void kernel(const float* a, const float* b, float* result, int r, int k)
        {
            int row = blockIdx.x * blockDim.x + threadIdx.x;
            if (row >= r)
                return;
            float sum = 0;
            for (int i = row * k; i < (row + 1) * k; i++)
                sum += a[i] * b[i];
            result[row] = sum;
        }
        """;

    /// <summary>No GPU code is written for it: the C# is translated.</summary>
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
