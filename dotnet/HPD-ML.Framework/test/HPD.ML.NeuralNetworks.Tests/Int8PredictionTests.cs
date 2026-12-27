namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Predicting with <see cref="Precision.Int8"/>.</summary>
public class Int8PredictionTests
{
    private static Values Rows(int rows, int width, int seed)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, rows * width).Select(_ => random.NextSingle() * 2 - 1)], rows, width);
    }

    [Fact]
    public void Training_IsRefused()
    {
        var error = Assert.Throws<ArgumentException>(() => new Step(x => [x[0]], precision: Precision.Int8));
        Assert.Contains("training: false", error.Message);
        Assert.Throws<ArgumentException>(() => new NetworkOptions { Precision = Precision.Int8 });
    }

    [Theory]
    [InlineData(1, 70, 32)]
    [InlineData(3, 300, 100)]
    [InlineData(9, 70, 1)]
    public void AStep_IsNear32Bits_AndRoundsTheWeightAgainWhenItChanges(int rows, int width, int columns)
    {
        var layer = new Dense(columns);
        var full = new Step(x => [layer.Forward(x[0])], training: false);
        var eight = new Step(x => [layer.Forward(x[0])], training: false, precision: Precision.Int8);
        var x = Rows(rows, width, 1);

        float[] SameEveryTime()
        {
            var first = new Step(v => [layer.Forward(v[0])], training: false, precision: Precision.Int8).Run(x)[0].Data;
            // Between runs in 32 bits, which keep a layout of their own.
            for (int run = 0; run < 3; run++)
            {
                var exact = full.Run(x)[0].Data;
                var rounded = eight.Run(x)[0].Data;
                Assert.Equal(first, rounded);
                float largest = exact.Max(MathF.Abs);
                Assert.All(exact.Zip(rounded), p => Assert.Equal(p.First, p.Second, 0.02f * largest));
            }
            return first;
        }

        var before = SameEveryTime();
        var rule = new Adam(0.1f);
        new Step(v =>
        {
            var loss = Sum(layer.Forward(v[0]));
            rule.Update(Gradients.Of(loss, layer));
            return [loss];
        }).Run(x);
        Assert.NotEqual(before, SameEveryTime());
    }

    // A network whose weights are frozen lays them out once, and gives the same bits as a step, which holds them.
    [Fact]
    public void FrozenWeights_GiveTheBitsOfHeldOnes()
    {
        float[] numbers = Rows(40, 20, 2).Data, x = Rows(3, 40, 3).Data;
        Tensor input = new(Op.Input, [3, 40]), weight = new(Op.Weight, [40, 20]);
        var graph = new Graph([input], [new Tensor(Op.MatMul, [3, 20], [input, weight], [(int)Precision.Int8])], [weight]);
        var frozen = Weights.None;
        frozen.Add(weight, numbers);
        var program = new CpuEngine().Compile(graph);
        var held = new CpuHeld(numbers.Length);
        held.Write(StoredWeight.Of(numbers));
        var holding = program.Prepare(Weights.None);
        var values = holding.Hold();
        values[0] = held;
        Assert.Equal(program.Prepare(frozen).Run([x])[0], holding.Run([x], values)[0]);
    }

    [Fact]
    public void AGenerator_WritesTheSameAgain_AlsoWordByWord()
    {
        var network = new SmallWriter();
        var generator = new Generator(network, new() { MaxNewTokens = 8, PromptChunk = 4 }, Precision.Int8);
        int[] prompt = [3, 1, 4, 1, 5, 9];
        var written = generator.Run(prompt).ToArray();
        Assert.Equal(8, written.Length);
        Assert.Equal(written, generator.Run(prompt));
    }
}
