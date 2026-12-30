namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

public class UserOperationTests
{
    /// <summary>The product of each row of a with the same row of b.</summary>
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

    private static Tensor?[] RowDotGradient(IReadOnlyList<Tensor> x, Tensor y, Tensor g)
    {
        var spread = Reshape(g, -1, 1);
        return [spread * x[1], spread * x[0]];
    }

    internal static readonly TensorOperation Dot = new("row_dot", "rk, rk -> r", RowDot, RowDotGradient, adds: "k");

    private static Values Random(int seed, params int[] shape)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, shape.Aggregate(1, (n, s) => n * s)).Select(_ => random.NextSingle() - 0.5f)], shape);
    }

    internal static readonly TensorOperation Silent = new("row_dot", "rk, rk -> r", RowDot, TensorOperation.NoGradient, adds: "k");

    /// <summary>A step of a user's operation, for the tests of what kernels there are.</summary>
    internal static Tensor[] Steps => [Dot.Apply(new(Op.Weight, [3, 4]), new(Op.Weight, [3, 4]))];

    [Fact]
    public void ADeclarationThatHolds_PassesItsCheck() => Dot.Check();

    [Theory]
    [InlineData(3, 4)]
    [InlineData(5000, 8)] // enough rows that several cores share them
    public void ItGivesWhatItsCodeSays(int rows, int width)
    {
        Values a = Random(1, rows, width), b = Random(2, rows, width);
        var result = new Step(x => [Dot.Apply(x[0], x[1])]).Run(a, b)[0];

        Assert.Equal([rows], result.Shape);
        for (int r = 0; r < rows; r++)
            Assert.Equal(Enumerable.Range(r * width, width).Sum(i => a.Data[i] * b.Data[i]), result.Data[r], 1e-5f);
    }

    [Fact]
    public void ANetworkTrainsThroughIt_AsThroughTheBuiltInOperations()
    {
        static float[] Train(int way)
        {
            var network = new Pairs(way);
            var adam = new Adam(0.05f);
            var step = new Step(x =>
            {
                var difference = network.Forward(x[0]) - x[1];
                var loss = Mean(difference * difference);
                adam.Update(Gradients.Of(loss));
                return [loss];
            }, seed: 3);
            Values rows = Random(1, 8, 4), wanted = Random(3, 8);
            return [.. Enumerable.Range(0, 5).Select(_ => step.Run(rows, wanted)[0].Data[0])];
        }

        var own = Train(1);
        var builtIn = Train(0);

        Assert.All(own.Zip(builtIn), p => Assert.Equal(p.Second, p.First, 1e-5f));
        Assert.True(own[^1] < own[0]);
    }

    [Fact]
    public void WhatDoesNotFitItsShape_IsRefused()
    {
        var refused = Assert.ThrowsAny<Exception>(() => new Step(x => [Dot.Apply(x[0], x[1])]).Run(Random(1, 3, 4), Random(2, 3, 5)));
        Assert.Contains("'k' is 4 in one input and 5", refused.Message);
    }

    [Theory]
    [InlineData("rk, rk")]
    [InlineData("rr -> r")]
    [InlineData("rk -> q")]
    [InlineData("rk, rk, rk, rk, rk -> r")]
    public void AShapeThatSaysNothing_IsRefused(string shape)
        => Assert.Throws<ArgumentException>(() => new TensorOperation("wrong", shape, RowDot, TensorOperation.NoGradient));

    [Fact]
    public void AWrongGradient_FailsTheCheck()
    {
        var wrong = new TensorOperation("row_dot", "rk, rk -> r", RowDot, (x, _, g) => [Reshape(g, -1, 1) * x[1], Reshape(g, -1, 1) * x[1]], adds: "k");
        var found = Assert.Throws<OperationCheckException>(() => wrong.Check());
        Assert.Contains("The gradient for input 1", found.Message);
    }

    [Fact]
    public void AnAxisThatDoesNotAddUp_FailsTheCheck()
    {
        // The largest of a row is not the sum of the largest of its halves.
        var wrong = new TensorOperation("row_max", "rk -> r", (in OperationCall call) =>
        {
            for (int r = 0; r < call.Size('r'); r++)
                call.Output[r] = MathF.Max(call.Input(0)[r * call.Size('k')], call.Input(0)[(r + 1) * call.Size('k') - 1]);
        }, TensorOperation.NoGradient, adds: "k");
        Assert.Contains("'k' is declared to add up", Assert.Throws<OperationCheckException>(() => wrong.Check()).Message);
    }

    [Fact]
    public void RowsThatNeedOtherRows_FailTheCheck()
    {
        var wrong = new TensorOperation("minus_first", "r -> r", (in OperationCall call) =>
        {
            for (int r = 0; r < call.Size('r'); r++)
                call.Output[r] = call.Input(0)[r] - call.Input(0)[0];
        }, TensorOperation.NoGradient);
        Assert.Contains("Cut along 'r'", Assert.Throws<OperationCheckException>(() => wrong.Check()).Message);
    }

    [Fact]
    public void NumbersThatAreNotWritten_FailTheCheck()
    {
        var wrong = new TensorOperation("half", "r -> r", (in OperationCall call) => call.Input(0)[..1].CopyTo(call.Output), TensorOperation.NoGradient);
        Assert.Contains("is not written", Assert.Throws<OperationCheckException>(() => wrong.Check()).Message);
    }

    [Fact]
    public void WithoutAGradient_TrainingThroughIt_SaysSo()
    {
        var network = new Pairs(2);
        var adam = new Adam(0.05f);
        var step = new Step(x =>
        {
            adam.Update(Gradients.Of(Sum(network.Forward(x[0]))));
            return [];
        });
        Assert.ThrowsAny<Exception>(() => step.Run(Random(1, 8, 4)));
    }
}

/// <summary>Two layers, and the product of each row of the one with the same row of the other.</summary>
public partial class Pairs(int way) : Module
{
    private readonly Dense left = new(6), right = new(6);

    public override Tensor Forward(Tensor x)
    {
        Tensor a = left.Forward(x), b = right.Forward(x);
        return way switch
        {
            0 => Tensor.Reshape(Tensor.Sum(a * b, 1), -1),
            1 => UserOperationTests.Dot.Apply(a, b),
            _ => UserOperationTests.Silent.Apply(a, b)
        };
    }
}
