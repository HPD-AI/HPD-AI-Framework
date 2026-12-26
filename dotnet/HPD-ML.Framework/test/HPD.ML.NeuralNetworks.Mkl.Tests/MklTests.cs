namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Mkl;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What only the MKL package has to do. Its kernel and engine are also in the suites beside this.</summary>
public class MklTests
{
    private static readonly Lazy<string?> Loaded = new(() =>
    {
        try
        {
            MklLibrary.Load();
            return null;
        }
        // Only a library that is not there, or a processor it cannot run on. Anything else is a failure.
        catch (Exception error) when (error is DllNotFoundException or PlatformNotSupportedException)
        {
            return error.Message;
        }
    });

    /// <summary>Why MKL cannot run here, or null.</summary>
    public static string? Missing() => Loaded.Value;

    /// <summary>Products large enough to be divided: by matrices, rows or columns.</summary>
    [MklTheory]
    [InlineData(1, 512, 512, 512)]
    [InlineData(1, 8, 4096, 8)]
    [InlineData(1, 1, 4096, 4096)]
    [InlineData(1, 3000, 300, 1)]
    [InlineData(24, 64, 48, 64)]
    [InlineData(3, 300, 200, 100)]
    [InlineData(3, 2, 512, 1001)]
    public void LargeProducts_AreClose_AlsoFromSeveralThreads(int matrices, int rows, int inner, int columns)
    {
        Tensor a = new(Op.Input, [matrices, rows, inner]), b = new(Op.Input, [matrices, inner, columns]);
        var graph = new Graph([a, b], [MatMul(a, b)]);
        float[][] numbers = [Numbers(a.Length, 1), Numbers(b.Length, 2)];
        var expected = new CpuEngine().Prepared(graph).Run(numbers)[0];
        var program = new CpuEngine([new MklKernel(0), .. Kernels.All]).Prepared(graph);
        Assert.Equal(["mkl"], program.Kernels.Select(k => k.Kernel));

        var errors = new Exception?[3];
        Thread[] callers = [.. Enumerable.Range(0, 3).Select(who => new Thread(() =>
        {
            try
            {
                float[][] outputs = [new float[expected.Length]];
                for (int run = 0; run < 5; run++)
                {
                    program.Run(numbers, program.Hold(), outputs);
                    Near.Check(expected, outputs[0], 1e-5f, $"caller {who}, run {run}");
                }
            }
            catch (Exception error)
            {
                errors[who] = error;
            }
        }))];
        foreach (var caller in callers)
            caller.Start();
        foreach (var caller in callers)
            caller.Join();
        Assert.All(errors, Assert.Null);
    }

    [MklFact]
    public void ARepeatedStep_MakesNoNewArrays()
    {
        Tensor a = new(Op.Input, [256, 256]), w = new(Op.Input, [256, 256]), many = new(Op.Input, [32, 16, 16]);
        var graph = new Graph([a, w, many], [Sum(MatMul(MatMul(a, w), a)), Sum(MatMul(many, many))]);
        float[][] numbers = [Numbers(a.Length, 1), Numbers(w.Length, 2), Numbers(many.Length, 3)];
        var program = new CpuEngine([new MklKernel(0), .. Kernels.All]).Prepared(graph);
        var held = program.Hold();
        float[][] outputs = [new float[1], new float[1]];
        for (int i = 0; i < 5; i++)
            program.Run(numbers, held, outputs);

        // The least of a few, because the shared pool may let go of an array now and then.
        Assert.Equal(0, Enumerable.Range(0, 5).Min(_ =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
                program.Run(numbers, held, outputs);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }));
    }

    /// <summary>The coverage test of the saved formats leaves this package out, so this stands in for it.</summary>
    [Fact]
    public void ThePackage_HasNothingThatIsSaved()
        => Assert.DoesNotContain(typeof(MklKernel).Assembly.GetTypes(),
            t => t.IsAssignableTo(typeof(Abstractions.ITransform)) || t.IsAssignableTo(typeof(Abstractions.ILearnedParameters)));

    [MklFact]
    public void ASmallProduct_KeepsTheBuiltInKernel()
    {
        var kernel = new MklKernel(1000);
        Assert.False(kernel.Accepts(Product(10, 9, 11), Processor.Here));
        Assert.True(kernel.Accepts(Product(10, 10, 10), Processor.Here));

        static Tensor Product(int rows, int inner, int columns)
            => MatMul(new Tensor(Op.Input, [rows, inner]), new Tensor(Op.Input, [inner, columns]));
    }

    private static float[] Numbers(int count, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ => random.NextSingle() * 2 - 1)];
    }
}

internal sealed class MklFactAttribute : FactAttribute
{
    public MklFactAttribute() => Skip = MklTests.Missing() is { } why ? "Not run. " + why : null;
}

internal sealed class MklTheoryAttribute : TheoryAttribute
{
    public MklTheoryAttribute() => Skip = MklTests.Missing() is { } why ? "Not run. " + why : null;
}
