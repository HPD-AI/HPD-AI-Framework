namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

public static partial class OwnOperations
{
    [Operation("rk, rk -> r", Adds = "k")]
    public static partial Tensor RowProduct(Tensor a, Tensor b);

    private static void RowProductCpu(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> result, int r, int k)
    {
        for (int row = 0; row < r; row++)
        {
            float sum = 0;
            for (int i = row * k; i < (row + 1) * k; i++)
                sum += a[i] * b[i];
            result[row] = sum;
        }
    }

    private static (Tensor?, Tensor?) RowProductGradient(Tensor a, Tensor b, Tensor output, Tensor gradient)
    {
        var spread = Reshape(gradient, -1, 1);
        return (spread * b, spread * a);
    }

    /// <summary>One input, and a gradient that uses the output.</summary>
    [Operation("n -> n")]
    public static partial Tensor SoftStep(Tensor x);

    private static void SoftStepCpu(ReadOnlySpan<float> x, Span<float> result)
    {
        for (int i = 0; i < x.Length; i++)
            result[i] = 1 / (1 + MathF.Exp(-x[i]));
    }

    private static Tensor? SoftStepGradient(Tensor x, Tensor output, Tensor gradient) => gradient * output * (1f - output);

    [Operation("n -> n", NoGradient = true)]
    public static partial Tensor Whole(Tensor x);

    private static void WholeCpu(ReadOnlySpan<float> x, Span<float> result)
    {
        for (int i = 0; i < x.Length; i++)
            result[i] = MathF.Floor(x[i]);
    }
}

public class OperationAttributeTests
{
    [Fact]
    public void WhatIsDeclared_PassesItsCheck()
    {
        OwnOperations.RowProductOperation.Check();
        OwnOperations.SoftStepOperation.Check();
        OwnOperations.WholeOperation.Check();
    }

    [Fact]
    public void TheMethodCanBeUsedInAStep()
    {
        var step = new Step(x => [OwnOperations.SoftStep(OwnOperations.RowProduct(x[0], x[1]))]);
        var result = step.Run(new Values([1, 2, 3, 4], 2, 2), new Values([1, 0, 0, 1], 2, 2))[0];

        Assert.Equal([1 / (1 + MathF.Exp(-1)), 1 / (1 + MathF.Exp(-4))], result.Data);
    }
}
