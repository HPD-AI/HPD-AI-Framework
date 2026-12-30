namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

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

/// <summary>An operation of one's own in a program that XLA compiled, which calls its C# or its CUDA code.</summary>
public class UserOperationXlaTests
{
    private static void RowDot(in OperationCall call)
    {
        ReadOnlySpan<float> a = call.Input(0), b = call.Input(1);
        int width = call.Size('k');
        for (int r = 0; r < call.Size('r'); r++)
        {
            float sum = 0;
            for (int i = r * width; i < (r + 1) * width; i++)
                sum += a[i] * b[i];
            call.Output[r] = sum;
        }
    }

    private static readonly TensorOperation Dot = new("row_dot", "rk, rk -> r", RowDot, (x, _, g) =>
    {
        var spread = Reshape(g, -1, 1);
        return [spread * x[1], spread * x[0]];
    }, adds: "k");

    private static Values Random(int seed, params int[] shape)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, shape.Aggregate(1, (n, s) => n * s)).Select(_ => random.NextSingle() - 0.5f)], shape);
    }

    /// <summary>The losses of some updates, and the last gradient, with the operation inside the step.</summary>
    private static float[] Train(IEngine engine, Devices? devices)
    {
        using var used = Engine.Use(engine);
        var weight = new Values[1];
        var step = new Step(x =>
        {
            var products = Dot.Apply(x[0], x[1]);
            var difference = products - x[2];
            var loss = Mean(difference * difference);
            var targets = new HashSet<Tensor> { x[0], x[1] };
            var found = Gradients.Core(loss, targets);
            return [loss, products, found[x[0]], found[x[1]]];
        }, devices: devices);
        var given = step.Run(Random(1, 8, 4), Random(2, 8, 4), Random(3, 8));
        return [.. given.SelectMany(v => v.Data)];
    }

    [PjrtFact]
    public void ItGivesWhatTheBuiltInEngineGives_OnOneDeviceAndOnSeveral()
    {
        if (!PjrtTests.OnCpu())
            return;
        var expected = Train(new CpuEngine(), null);
        var engine = new PjrtEngine();

        foreach (var devices in new[] { Devices.One, Devices.All })
            Assert.All(Train(engine, devices).Zip(expected), p => Assert.Equal(p.Second, p.First, 1e-5f));
    }

    [PjrtFact]
    public void WhatItRefuses_ComesBackAsAnErrorWithItsWords()
    {
        if (!PjrtTests.OnCpu())
            return;
        var picky = new TensorOperation("picky", "r -> r", (in OperationCall _) => throw new ArgumentException("Not today."),
            TensorOperation.NoGradient);
        using var used = Engine.Use(new PjrtEngine());
        var step = new Step(x => [picky.Apply(x[0])], devices: Devices.One);

        var refused = Assert.ThrowsAny<Exception>(() => step.Run(Random(1, 4)));
        Assert.Contains("Not today.", refused.Message);
    }

    /// <summary>With NVIDIA's runtime compiler, which needs no graphics card: the code of the tests is right CUDA.</summary>
    [Fact]
    public void TheCudaCode_Compiles()
    {
        if (Environment.GetEnvironmentVariable(Cuda.CompilerPath) is not { Length: > 0 })
            return;
        var code = GpuOperations.RowDotOperation.Operation.Cuda!;
        Assert.NotEmpty(Cuda.Compile("RowDot", code.Source, 75));
        var refused = Assert.Throws<ArgumentException>(() => Cuda.Compile("broken", "extern \"C\" __global__ void kernel() { y = 1; }", 75));
        Assert.Contains("identifier \"y\" is undefined", refused.Message);
    }

    /// <summary>With NVIDIA's runtime compiler: what the generator wrote from the C# is right CUDA.</summary>
    [Fact]
    public void TheTranslatedCode_Compiles()
    {
        if (Environment.GetEnvironmentVariable(Cuda.CompilerPath) is not { Length: > 0 })
            return;
        var code = GpuOperations.ClippedOperation.Operation.Cuda!;
        Assert.Equal("r", code.Threads);
        Assert.NotEmpty(Cuda.Compile("Clipped", code.Source, 75));
    }

    /// <summary>On an NVIDIA GPU only: Check compares the CUDA code with the C#, and so does a step with more rows.</summary>
    [PjrtFact]
    public void OnAGpu_TheCudaCodeGivesWhatTheCSharpGives()
    {
        if (PjrtTests.OnCpu())
            return;
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        GpuOperations.RowDotOperation.Check();
        GpuOperations.ClippedOperation.Check();

        Values a = Random(1, 4000, 32), b = Random(2, 4000, 32);
        foreach (var devices in new[] { Devices.One, Devices.All })
        {
            var result = new Step(x => [GpuOperations.RowDot(x[0], x[1])], devices: devices).Run(a, b)[0].Data;
            for (int r = 0; r < 4000; r++)
                Assert.Equal(Enumerable.Range(r * 32, 32).Sum(i => a.Data[i] * b.Data[i]), result[r], 1e-4f);
        }
    }

    [PjrtFact]
    public void OnAGpu_AnOperationWithoutCudaCode_IsRefused()
    {
        if (PjrtTests.OnCpu())
            return;
        using var used = Engine.Use(new PjrtEngine());
        var refused = Assert.ThrowsAny<NotSupportedException>(() => new Step(x => [Dot.Apply(x[0], x[1])]).Run(Random(1, 4, 4), Random(2, 4, 4)));
        Assert.Contains("has no CUDA code", refused.Message);
    }
}
