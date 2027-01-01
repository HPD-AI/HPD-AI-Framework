namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

internal sealed partial class OneMatrix(int inputs, int outputs) : Module
{
    private readonly Weight weights = new();

    public Weight Weights => weights;

    protected override Tensor Compute(Tensor x) => MatMul(x, weights.Of(inputs, outputs));
}

internal sealed partial class HiddenLayers(bool more = false) : Module
{
    private readonly Dense? extra = more ? new(4) : null;
    private readonly Dense hidden = new(4), output = new(1);

    public Dense Hidden_ => hidden;
    public Dense Output_ => output;

    protected override Tensor Compute(Tensor x)
    {
        if (extra is not null)
            x = x | extra;
        return x | hidden | output;
    }
}

/// <summary>What weights are before any training.</summary>
public class StartTests
{
    private static float[] Numbers(Start start, int[] shape, int seed = 3)
    {
        var weight = new Weight(start);
        new Step(x => [Sum(weight.Of(shape))], seed: seed).Run();
        return weight.Data!;
    }

    private static (double Mean, double Spread, double Largest) Measure(float[] numbers)
    {
        double mean = numbers.Average(n => (double)n);
        return (mean, Math.Sqrt(numbers.Average(n => (n - mean) * (n - mean))), numbers.Max(Math.Abs));
    }

    [Fact]
    public void OneNumberRepeated()
    {
        Assert.All(Numbers(Start.Zeros, [3, 4]), n => Assert.Equal(0, n));
        Assert.All(Numbers(Start.Ones, [3, 4]), n => Assert.Equal(1, n));
        Assert.All(Numbers(Start.Constant(-2.5f), [7]), n => Assert.Equal(-2.5f, n));
    }

    [Fact]
    public void EachDistributionHasItsSpread()
    {
        // Filters of 300 inputs (the second axis times the filter) and 450 outputs.
        int[] filters = [50, 100 / 3, 3, 3];
        double inputs = 33 * 9, outputs = 50 * 9;
        foreach (var shape in new[] { new[] { 200, 100 }, filters })
        {
            var (fanIn, fanOut) = shape.Length == 2 ? (200.0, 100.0) : (inputs, outputs);
            var expected = new (Start Start, double Spread, double Largest)[]
            {
                (Start.Uniform(0.5f), 0.5 / Math.Sqrt(3), 0.5),
                (Start.Normal(0.02f), 0.02, 0.2),
                (Start.TruncatedNormal(0.02f), 0.02, 2 * 0.02 / 0.87962566103423978),
                (Start.Glorot, Math.Sqrt(2 / (fanIn + fanOut)), Math.Sqrt(6 / (fanIn + fanOut))),
                (Start.He, Math.Sqrt(2 / fanIn), Math.Sqrt(6 / fanIn)),
                (Start.LeCun, Math.Sqrt(1 / fanIn), Math.Sqrt(3 / fanIn))
            };
            foreach (var (start, spread, largest) in expected)
            {
                var (mean, measured, most) = Measure(Numbers(start, shape));
                Assert.InRange(mean, -0.03 * spread, 0.03 * spread);
                Assert.InRange(measured, 0.98 * spread, 1.02 * spread);
                Assert.True(most <= largest * 1.0001, $"{start}: {most} > {largest}");
            }
        }
    }

    [Theory]
    [InlineData(new[] { 5, 9 })]
    [InlineData(new[] { 9, 5 })]
    [InlineData(new[] { 6, 6 })]
    [InlineData(new[] { 4, 2, 3, 3 })]
    public void OrthogonalRowsOrColumns(int[] shape)
    {
        const float gain = 1.5f;
        var data = Numbers(Start.Orthogonal(gain), shape);
        int rows = shape[0], columns = data.Length / rows;
        bool byRows = rows <= columns;
        int count = byRows ? rows : columns, size = byRows ? columns : rows;
        double At(int vector, int i) => byRows ? data[vector * columns + i] : data[i * columns + vector];
        for (int a = 0; a < count; a++)
            for (int b = 0; b < count; b++)
                Assert.Equal(a == b ? gain * gain : 0, Enumerable.Range(0, size).Sum(i => At(a, i) * At(b, i)), 1e-5);
    }

    [Fact]
    public void NumbersFromAFunction()
    {
        int[]? asked = null;
        var data = Numbers(Start.From(shape =>
        {
            asked = [.. shape];
            return [.. Enumerable.Range(0, 6).Select(i => (float)i)];
        }), [2, 3]);
        Assert.Equal([2, 3], asked);
        Assert.Equal([0, 1, 2, 3, 4, 5], data);
    }

    [Fact]
    public void AFunctionThatGivesTooFew_LeavesEveryWeightWithoutNumbers()
    {
        var net = new HiddenLayers();
        net.Output_.Weights.Start = Start.From(_ => [1]);
        var error = Assert.Throws<InvalidOperationException>(
            () => new Step(x => [net.Forward(x[0])]).Run(new Values([1, 2], [1, 2])));
        Assert.Contains("1 numbers", error.Message);
        Assert.All(net.Numbers(), n => Assert.Null(n.Stored.Data));
    }

    [Fact]
    public void WhatCannotBe()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Start.Constant(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => Start.Uniform(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Start.Normal(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => Start.TruncatedNormal(-0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => Start.Orthogonal(float.NaN));
        Assert.Throws<ArgumentNullException>(() => Start.From(null!));
        Assert.Throws<ArgumentNullException>(() => new Weight().Start = null!);
        Assert.Throws<InvalidOperationException>(() => Numbers(Start.Orthogonal(), [4]));
        Assert.Equal(Start.Normal(0.5f), Start.Normal(0.5f));
        Assert.NotEqual(Start.Normal(0.5f), Start.Uniform(0.5f));
        Assert.Equal("TruncatedNormal(0.5)", Start.TruncatedNormal(0.5f).ToString());
    }

    [Fact]
    public void ItIsChosenUntilThereAreNumbers()
    {
        var net = new HiddenLayers();
        net.Hidden_.Weights.Start = Start.Constant(2);
        Assert.Equal(Start.Constant(2), net.Hidden_.Weights.Start);
        new Step(x => [net.Forward(x[0])]).Run(new Values([1, 2], [1, 2]));
        Assert.All(net.Hidden_.Weights.Data!, n => Assert.Equal(2, n));
        Assert.Throws<InvalidOperationException>(() => net.Hidden_.Weights.Start = Start.Zeros);
    }

    /// <summary>A layer added before the others changes none of their numbers, and creation order none.</summary>
    [Fact]
    public void NumbersComeFromTheSeedAndTheName()
    {
        static Dictionary<string, float[]> Of(bool more, int seed)
        {
            var net = new HiddenLayers(more);
            new Step(x => [net.Forward(x[0])], seed: seed).Run(new Values([1, 2, 3, 4], [1, 4]));
            return net.Numbers().ToDictionary(n => n.Name, n => n.Stored.Data!);
        }
        var without = Of(false, 1);
        var with = Of(true, 1);
        Assert.Equal(without["hidden.weights"], with["hidden.weights"]);
        Assert.Equal(without["output.weights"], with["output.weights"]);
        Assert.NotEqual(with["hidden.weights"], with["extra.weights"]);
        Assert.NotEqual(without["hidden.weights"], Of(false, 2)["hidden.weights"]);
    }

    [Fact]
    public void AStepAndAFit_GiveANetworkTheSameNumbers()
    {
        var alone = new HiddenLayers();
        new Step(x => [alone.Forward(x[0])], seed: 11).Run(new Values([1, 2], [1, 2]));

        // A fit whose loop changes nothing ends with the numbers it started with.
        HiddenLayers? fitted = null;
        var data = InMemoryDataHandle.FromColumns(
            ("Features", new float[][] { [1, 2], [3, 4] }), ("Label", new[] { 1f, 2f }));
        ILearner.NeuralNetwork<HiddenLayers>("Label", () => fitted = new HiddenLayers(), options: new() { Seed = 11 }, train: (_, _) => { })
            .Fit(data);
        Assert.Equal(alone.Numbers().SelectMany(n => n.Stored.Data!), fitted!.Numbers().SelectMany(n => n.Stored.Data!));
    }

    [Fact]
    public void LayersThatNoNetworkHolds_DoNotStartAlike()
    {
        Dense first = new(3), second = new(3);
        var loose = new Weight();
        var other = new Weight();
        new Step(x => [first.Forward(x[0]) + second.Forward(x[0]) + Sum(loose.Of(2, 3)) + Sum(other.Of(2, 3))])
            .Run(new Values([1, 2], [1, 2]));
        Assert.NotEqual(first.Weights.Data, second.Weights.Data);
        Assert.NotEqual(loose.Data, other.Data);
    }

    /// <summary>What the layer said counts for decay and Muon, not what its start was changed to.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMatrixThatStartsAtZerosByChoice_StillDecaysAndGetsMuon(bool muon)
    {
        float[] After(Start? chosen, Optimizer optimizer)
        {
            var net = new OneMatrix(2, 2);
            if (chosen is not null)
                net.Weights.Start = chosen;
            var step = new Step(x => { optimizer.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; });
            for (int i = 0; i < 3; i++)
                step.Run(new Values([1, 2], [1, 2]));
            return net.Weights.Data!;
        }
        Func<Optimizer> with = muon ? () => new Muon(0.1f, decay: 0.5f) : () => new Adam(0.1f, decay: 0.5f);
        var zeros = After(Start.Zeros, with());

        // The same numbers from a function, which a layer that is declared random gives too.
        Assert.Equal(After(Start.From(_ => [0, 0, 0, 0]), with()), zeros);
        // And not what a matrix declared to start at zeros gets: no decay, and Adam.
        var declared = new Weight(Start.Zeros);
        var optimizer = with();
        var other = new Step(x => { optimizer.Update(Gradients.Of(Sum(MatMul(x[0], declared.Of(2, 2))))); return []; });
        for (int i = 0; i < 3; i++)
            other.Run(new Values([1, 2], [1, 2]));
        Assert.NotEqual(declared.Data, zeros);
    }

    [Fact]
    public void BuiltInLayers_ListEachOfTheirNumbersOnce()
    {
        Module[] layers =
        [
            new Dense(2), new Embedding(3, 2), new Conv2D(2), new BatchNorm(), new GroupNorm(1), new LayerNorm(), new RmsNorm(),
            new Positions(4), new MultiHeadAttention(2, remember: 3, bias: true), new Gpt2(5, 4, 4, 2, 2)
        ];
        foreach (var layer in layers)
        {
            var numbers = layer.Numbers();
            Assert.NotEmpty(numbers);
            Assert.Equal(numbers.Count, numbers.Select(n => n.Stored).Distinct().Count());
            Assert.Equal(numbers.Count, numbers.Select(n => n.Name).Distinct().Count());
        }
    }
}
