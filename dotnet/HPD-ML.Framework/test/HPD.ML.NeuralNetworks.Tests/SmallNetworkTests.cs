namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>A network whose matrices are in 8 or 4 bits (<see cref="Module.Shrink"/>).</summary>
public class SmallNetworkTests
{
    private static Values Rows(int rows, int width, int seed)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, rows * width).Select(_ => random.NextSingle() * 2 - 1)], rows, width);
    }

    private static Step Predicting(Module network) => new(x => [network.Forward(x[0])], training: false);

    private static Gpt2 Writer()
    {
        var network = new Gpt2(words: 90, positions: 40, width: 32, layers: 2, heads: 4);
        Predicting(network).Run(new Values([1, 2, 3], 1, 3));
        return network;
    }

    [Theory]
    [InlineData(WeightFormat.Int8, 0.02f)]
    [InlineData(WeightFormat.Int4, 0.25f)]
    public void AShrunkNetwork_PredictsNearTheSame_InAStepThatHadRunBefore(WeightFormat format, float near)
    {
        var network = new Dense(20);
        var step = Predicting(network);
        var x = Rows(3, 70, 1);
        var exact = step.Run(x)[0].Data;

        network.Shrink(format);
        var small = step.Run(x)[0].Data;

        float largest = exact.Max(MathF.Abs);
        Assert.All(exact.Zip(small), p => Assert.Equal(p.First, p.Second, near * largest));
        Assert.NotEqual(exact, small);
        // The floats are gone, and a new step gives the same bits.
        Assert.All(network.Numbers().Where(n => n.Name == "weights"), n => Assert.Null(n.Stored.Data));
        Assert.Equal(small, Predicting(network).Run(x)[0].Data);
    }

    [Theory]
    [InlineData(WeightFormat.Int8)]
    [InlineData(WeightFormat.Int4)]
    public void WhatIsSaved_IsSmall_AndLoadsAsItWas(WeightFormat format)
    {
        var network = Writer();
        var x = new Values([1, 5, 9, 2], 1, 4);
        string path = Path.GetTempFileName();
        try
        {
            network.Save(path);
            long full = new FileInfo(path).Length;
            network.Shrink(format);
            var expected = Predicting(network).Run(x)[0].Data;
            network.Save(path);

            Assert.True(new FileInfo(path).Length < full * 0.6);
            Assert.Equal(expected, Predicting(Module.Load<Gpt2>(path)).Run(x)[0].Data);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void InFourBits_TablesAreKeptInEight_AndPositionsInFloats()
    {
        var network = Writer();
        network.Shrink(WeightFormat.Int4);
        var types = network.Numbers().ToDictionary(n => n.Name, n => n.Stored.Leaf!.Type);
        Assert.Equal(ElementType.Int8, types["table"]);
        Assert.Equal(ElementType.Float32, types["places.table"]);
        Assert.Equal(ElementType.Float32, types["last.scale"]);
        Assert.Equal(ElementType.Int4, types["blocks[0].attention.inputs"]);
    }

    [Theory]
    [InlineData(WeightFormat.Int8)]
    [InlineData(WeightFormat.Int4)]
    public void AGenerator_WritesWithIt_TheSameEveryTime(WeightFormat format)
    {
        var network = Writer();
        var generator = new Generator(network, new() { MaxNewTokens = 8, PromptChunk = 4 });
        int[] prompt = [3, 1, 4, 1, 5, 9];
        _ = generator.Run(prompt).ToArray(); // a step of the floats, which the generator keeps

        network.Shrink(format);

        var written = generator.Run(prompt).ToArray();
        Assert.Equal(8, written.Length);
        Assert.Equal(written, new Generator(network, new() { MaxNewTokens = 8 }).Run(prompt));
    }

    [Fact]
    public void Training_IsRefused_AndWhatStaysInFloatsCanStillBeTrained()
    {
        Dense below = new(16), head = new(2);
        var x = Rows(4, 8, 2);
        new Step(v => [head.Forward(below.Forward(v[0]))], training: false).Run(x);
        below.Shrink(WeightFormat.Int4);
        var rule = new Adam(0.1f);

        var error = Assert.Throws<InvalidOperationException>(() => new Step(v =>
        {
            rule.Update(Gradients.Of(Sum(head.Forward(below.Forward(v[0])))));
            return [];
        }).Run(x));
        Assert.Contains("cannot be trained", error.Message);

        var train = new Step(v =>
        {
            var loss = Sum(head.Forward(below.Forward(v[0])));
            rule.Update(Gradients.Of(loss, head));
            return [loss];
        });
        float first = train.Run(x)[0].Data[0];
        Assert.True(train.Run(x)[0].Data[0] < first);
    }

    // A product that a gradient goes back through reads the floats of the matrix.
    [Fact]
    public void TheGradientOfAnInput_GoesThroughAShrunkLayer()
    {
        var layer = new Dense(5);
        var x = Rows(2, 40, 3);
        new Step(v => [layer.Forward(v[0])], training: false).Run(x);
        layer.Shrink(WeightFormat.Int8);
        var gradient = new Step(v => [Gradients.Of(Sum(layer.Forward(v[0])), v[0])], training: false).Run(x)[0].Data;
        Assert.Equal(80, gradient.Length);
        Assert.Contains(gradient, g => g != 0);
    }

    [Fact]
    public void ALoop_ReadsAShrunkLayer()
    {
        var layer = new Dense(40);
        var x = Rows(2, 40, 4);
        var step = new Step(
            v => [While([v[0], 0f], s => s[1] < 3f, s => [layer.Forward(s[0]), s[1] + 1f], max: 3)[0]], training: false);
        step.Run(x);
        layer.Shrink(WeightFormat.Int8);
        Assert.All(step.Run(x)[0].Data, n => Assert.True(float.IsFinite(n)));
    }

    [Fact]
    public void WhatCannotBeShrunk_SaysWhy()
    {
        Assert.Throws<InvalidOperationException>(() => new Dense(4).Shrink(WeightFormat.Int8));
        Assert.Throws<ArgumentException>(() => new Weight(format: WeightFormat.Int4));
        var layer = new Dense(4);
        Predicting(layer).Run(Rows(1, 4, 5));
        Assert.Throws<ArgumentException>(() => layer.Shrink(WeightFormat.Float));
        layer.Shrink(WeightFormat.Int8);
        layer.Shrink(WeightFormat.Int8);
        Assert.Contains("floats again", Assert.Throws<InvalidOperationException>(() => layer.Shrink(WeightFormat.Int4)).Message);
    }
}
