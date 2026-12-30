namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Mlx;
using HPD.ML.NeuralNetworks.TestOperations;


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

    [Fact]
    public void TheTestOperations_AreAsTheyAreDeclared()
    {
        using var used = Engine.Use(new CpuEngine());
        MetalOperations.RowDotOperation.Check();
        MetalOperations.ClippedOperation.Check();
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
