namespace HPD.ML.NeuralNetworks.Tests.Conformance;

/// <summary>
/// A ternary weight while it is trained, as floats, against the same weight packed, as a saved model has it: the same
/// bits, on every engine and with every precision.
/// </summary>
public class TernaryTrainingTests
{
    private const int Rows = 16, Columns = 32;

    public static TheoryData<int, Precision> Widths
    {
        get
        {
            var data = new TheoryData<int, Precision>();
            foreach (var precision in new[] { Precision.Float32, Precision.Float16 })
                foreach (int width in new[] { 5, 64, 512, 1024, 2048 })
                    data.Add(width, precision);
            return data;
        }
    }

    /// <summary>A Dense layer in training gives what its saved model gives, on this engine and on the built-in one.</summary>
    [Theory]
    [MemberData(nameof(Widths))]
    public void Dense_TrainsWithTheBitsOfItsSavedModel(int width, Precision precision)
    {
        foreach (var under in Engines.All.Where(e => e.Missing?.Invoke() is null))
        {
            var random = new Random(width);
            var x = new Values(Between(random, Rows * width), Rows, width);
            float[] weights = Between(random, width * Columns), bias = Between(random, Columns);

            var builtIn = Saved(new CpuEngine(), precision);
            var engine = under.Make();
            float[] here = Saved(engine, precision);
            Same(builtIn, here, $"{under.Name}: the saved model on the engine, width {width}, {precision}");

            using var used = Engine.Use(engine);
            var layer = new Dense(Columns, ternary: true);
            var optimizer = new Adam();
            var train = new Step(
                v =>
                {
                    var y = layer.Forward(v[0]);
                    optimizer.Update(Gradients.Of(Tensor.Mean(y * y)));
                    return [y];
                },
                precision: precision);
            train.Run(x);
            layer.Weights.Restore([.. weights]);
            layer.Bias.Restore([.. bias]);
            Same(builtIn, train.Run(x)[0].Data, $"{under.Name}: training, width {width}, {precision}");
            // The step changed the weights, so what it learned has to pass too.
            float[] learned = layer.Weights.Data!.ToArray(), learnedBias = layer.Bias.Data!.ToArray();
            Assert.NotEqual(weights, learned);
            (weights, bias) = (learned, learnedBias);
            var after = Saved(new CpuEngine(), precision);
            using var again = Engine.Use(engine);
            Same(after, train.Run(x)[0].Data, $"{under.Name}: training after an update, width {width}, {precision}");

            float[] Saved(IEngine on, Precision computed)
            {
                using var saving = Engine.Use(on);
                var frozen = new Dense(Columns, ternary: true);
                var predict = new Step(v => [frozen.Forward(v[0])], training: false, precision: computed);
                predict.Run(x);
                frozen.Bias.Restore([.. bias]);
                frozen.Weights.Freeze(Ternary.Pack(weights, width));
                return predict.Run(x)[0].Data;
            }
        }
    }

    /// <summary>
    /// Attention with ternary weights. Its attention itself is in floats, and each engine and precision has its own bits
    /// of that, so the saved model is run as the training is.
    /// </summary>
    [Theory]
    [MemberData(nameof(Widths))]
    public void Attention_TrainsWithTheBitsOfItsSavedModel(int width, Precision precision)
    {
        if (width % 2 != 0)
            width++; // two heads
        const int rows = 2, length = 6;
        foreach (var under in Engines.All.Where(e => e.Missing?.Invoke() is null))
        {
            var random = new Random(width);
            var x = new Values(Between(random, rows * length * width), rows, length, width);
            float[][] weights = [.. Enumerable.Range(0, 4).Select(_ => Between(random, width * width))];
            using var used = Engine.Use(under.Make());

            var trained = Layer();
            var train = new Step(v => [trained.Forward(v[0])], precision: precision);
            train.Run(x);
            foreach (var (weight, numbers) in All(trained).Zip(weights))
                weight.Restore([.. numbers]);

            var saved = Layer();
            var predict = new Step(v => [saved.Forward(v[0])], training: false, precision: precision);
            predict.Run(x);
            foreach (var (weight, numbers) in All(saved).Zip(weights))
                weight.Freeze(Ternary.Pack(numbers, width));

            Same(predict.Run(x)[0].Data, train.Run(x)[0].Data, $"{under.Name}: width {width}, {precision}");
        }

        static MultiHeadAttention Layer() => new(2, causal: true, ternary: true);
        static Weight[] All(MultiHeadAttention a) => [a.Query, a.Key, a.Value, a.Output];
    }

    /// <summary>The scale of a large weight, or of an odd shape, is the one that packing finds.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 5)]
    [InlineData(5, 3)]
    [InlineData(1, 4097)]
    [InlineData(4097, 1)]
    [InlineData(1001, 999)]
    [InlineData(2048, 2048)]
    public void TheScale_IsTheOneOfThePackedWeight(int rows, int columns)
    {
        var random = new Random(rows + columns);
        float[] numbers = Between(random, rows * columns);
        var all = new Values(numbers, rows, columns);
        float packed = Ternary.Pack(numbers, rows).Scales.Span[0];
        // The average, up to rounding.
        Assert.Equal(numbers.Average(n => (double)Math.Abs(n)), packed, 1e-5);
        foreach (var under in Engines.All.Where(e => e.Missing?.Invoke() is null))
        {
            using var used = Engine.Use(under.Make());
            float trained = new Step(v => [Ternary.Scale(v[0])]).Run(all)[0];
            Assert.True(BitConverter.SingleToInt32Bits(packed) == BitConverter.SingleToInt32Bits(trained),
                $"{under.Name}: {trained:R} in training, {packed:R} packed");
        }
    }

    /// <summary>A weight of zeros alone, of either sign, gives +0 in both forms.</summary>
    [Fact]
    public void AWeightOfZeros_GivesTheSame()
    {
        var x = new Values(Between(new Random(1), 2 * 5), 2, 5);
        float[] weights = [.. Enumerable.Range(0, 5 * 3).Select(i => i % 2 == 0 ? 0f : -0f)];
        foreach (var under in Engines.All.Where(e => e.Missing?.Invoke() is null))
        {
            using var used = Engine.Use(under.Make());
            var weight = new Weight(format: WeightFormat.Ternary);
            var step = new Step(v => [weight.Multiply(v[0], 3)]);
            step.Run(x);
            weight.Restore([.. weights]);
            float[] trained = step.Run(x)[0].Data;
            weight.Freeze(Ternary.Pack(weights, 5));
            Same(step.Run(x)[0].Data, trained, under.Name);
            Assert.All(trained, t => Assert.Equal(0, BitConverter.SingleToInt32Bits(t)));
        }
    }

    /// <summary>A row that is not finite gives NaN in both forms, and leaves the other rows their bits.</summary>
    [Fact]
    public void ARowThatIsNotFinite_GivesNaNInBothForms()
    {
        float[] rows = [float.NaN, 1, 2, float.PositiveInfinity, 0, 0, 1, float.NegativeInfinity, 1, 0.5f, -1, 0.25f];
        var x = new Values(rows, 4, 3);
        float[] weights = Between(new Random(2), 3 * 5);
        foreach (var under in Engines.All.Where(e => e.Missing?.Invoke() is null))
        {
            using var used = Engine.Use(under.Make());
            var weight = new Weight(format: WeightFormat.Ternary);
            var step = new Step(v => [weight.Multiply(v[0], 5)]);
            step.Run(x);
            weight.Restore([.. weights]);
            float[] trained = step.Run(x)[0].Data;
            weight.Freeze(Ternary.Pack(weights, 3));
            float[] saved = step.Run(x)[0].Data;
            Assert.All(trained[..15], t => Assert.True(float.IsNaN(t), under.Name));
            Assert.All(saved[..15], s => Assert.True(float.IsNaN(s), under.Name));
            Same(saved[15..], trained[15..], under.Name);
        }
    }

    private static float[] Between(Random random, int length)
        => [.. Enumerable.Range(0, length).Select(_ => random.NextSingle() * 2 - 1)];

    private static void Same(float[] expected, float[] actual, string what)
    {
        Assert.Equal(expected.Length, actual.Length);
        int different = expected.Zip(actual).Count(p => BitConverter.SingleToInt32Bits(p.First) != BitConverter.SingleToInt32Bits(p.Second));
        Assert.True(different == 0, $"{what}: {different} of {expected.Length} numbers differ.");
    }
}
