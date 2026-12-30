namespace HPD.ML.NeuralNetworks.Tests.Conformance;

/// <summary>
/// Products with a weight in 8 or 4 bits (<see cref="SmallWeights"/>), which the cases cannot make. Every way of adding
/// them up that runs here gives the bits of the plain loop, on any number of tiles, and the results are near those in 32
/// bits.
/// </summary>
public class SmallWeightTests
{
    // Rows and widths around the blocks of 32, and lines around the panels of 16 and the four of them that go together.
    private static readonly (int Rows, int Inner, int Lines)[] Shapes =
    [
        (1, 1, 1), (1, 31, 5), (1, 33, 16), (4, 64, 17), (5, 70, 70), (9, 100, 33), (3, 65, 129), (1, 768, 1001), (61, 129, 40)
    ];

    private static readonly ElementType[] Forms = [ElementType.Int8, ElementType.Int4];

    /// <summary>A product for each form and shape, with the weight as columns and as the lines of a table.</summary>
    internal static IEnumerable<Tensor> Steps
        => Forms.SelectMany(f => Shapes.SelectMany(s => new[] { Step(f, s.Rows, s.Inner, s.Lines, false), Step(f, s.Rows, s.Inner, s.Lines, true) }));

    /// <summary>Those whose bits are recorded.</summary>
    internal static IEnumerable<(string Op, string Name, Tensor Step, float[][] Numbers)> Recorded
        => Steps.Select(step => (
            $"{step.Op} in {(step.Inputs[1].Type == ElementType.Int8 ? 8 : 4)} bits", $"{step.Inputs[0]} and {step.Inputs[1]}",
            step, Numbers(step)));

    private static Tensor Weight(ElementType form, bool turned, params int[] sizes)
        => new(Op.Weight, sizes, args: turned ? [1] : null) { Type = form };

    private static Tensor Step(ElementType form, int rows, int inner, int lines, bool turned)
    {
        Tensor x = new(Op.Input, [rows, inner]), weight = turned ? Weight(form, true, lines, inner) : Weight(form, false, inner, lines);
        return new(turned ? Op.MatMulTransposed : Op.MatMul, [rows, lines], [x, weight]);
    }

    /// <summary>The product as the built-in engine runs it, with the weight packed from these numbers.</summary>
    internal static float[] Run(Tensor step, float[][] numbers)
    {
        Tensor x = step.Inputs[0], weight = step.Inputs[1];
        var frozen = Weights.None;
        frozen.Add(weight, SmallWeights.Pack(numbers[1], weight));
        return new CpuEngine().Compile(new Graph([x], [step], [weight])).Prepare(frozen).Run([numbers[0]])[0];
    }

    // Numbers of very different sizes, and blocks of zeros.
    private static float[][] Numbers(Tensor step)
    {
        var random = new Random(step.Inputs[0].Length + 7 * step.Inputs[1].Length);
        float[] sizes = [1, 1e-3f, 300, 0, 1e-20f, 1e15f, 1];
        float Number(int i) => (random.NextSingle() * 2 - 1) * sizes[i / 32 % sizes.Length];
        return [.. step.Inputs.Select(input => Enumerable.Range(0, input.Length).Select(Number).ToArray())];
    }

    [Fact]
    public void TheEngine_TakesTheKernelThatReadsThem()
        => Assert.All(Steps, step => Assert.Equal("small weights", Kernels.For(step).Name));

    [Fact]
    public void EveryPath_GivesTheBitsOfThePlainOne_AndWritesNothingOutside()
    {
        foreach (var step in Steps)
            Compare(step, Numbers(step));
    }

    /// <summary>Rows and weights with NaN or infinities, the smallest and the largest numbers, and ties.</summary>
    [Fact]
    public void TheWorstNumbers_GiveTheSame()
    {
        float[][] worst =
        [
            [float.NaN, 1, 2, 3], [float.PositiveInfinity, 0, 0], [float.NegativeInfinity, 1], [-0f, 0f], [float.Epsilon, 1e-43f, -1e-31f],
            [float.MaxValue, float.MinValue, 1], [0.5f, 1.5f, 2.5f, -0.5f, -1.5f, 127, -127], [5, 5.001f], [-7]
        ];
        foreach (var form in Forms)
        foreach (var step in new[] { Step(form, 5, 40, 19, false), Step(form, 5, 40, 19, true) })
        foreach (var numbers in worst)
        {
            float[] Filled(Tensor input, float[] with) => [.. Enumerable.Range(0, input.Length).Select(i => with[i % with.Length])];
            float[] ordinary = [1, -2, 0.25f, 3, 0];
            Compare(step, [Filled(step.Inputs[0], numbers), Filled(step.Inputs[1], ordinary)]);
            Compare(step, [Filled(step.Inputs[0], ordinary), Filled(step.Inputs[1], numbers)]);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public void ARowThatIsNotFinite_GivesNaN_AndTheOthersDoNot(int bits)
    {
        var step = Step(bits == 8 ? ElementType.Int8 : ElementType.Int4, 2, 40, 3, false);
        float[] x = [.. Enumerable.Repeat(1f, 80)];
        x[50] = float.PositiveInfinity;
        var result = Call(step, [x, [.. Enumerable.Repeat(1f, 120)]], Int8Products.Best, 1);
        Assert.All(result[..3], r => Assert.Equal(40, r, 0.5f));
        Assert.All(result[3..], r => Assert.True(float.IsNaN(r)));
    }

    [Theory]
    [InlineData(8, false, 0.01)]
    [InlineData(8, true, 0.01)]
    [InlineData(4, false, 0.09)]
    [InlineData(4, true, 0.09)]
    public void TheResults_AreNearThoseIn32Bits(int bits, bool turned, double most)
    {
        var step = Step(bits == 8 ? ElementType.Int8 : ElementType.Int4, 7, 301, 90, turned);
        var random = new Random(5);
        float[][] numbers = [.. step.Inputs.Select(i => Enumerable.Range(0, i.Length).Select(_ => random.NextSingle() * 2 - 1).ToArray())];
        var exact = new Guarded(step.Length);
        Tensor x = new(Op.Input, step.Inputs[0].Sizes), floats = new(Op.Weight, step.Inputs[1].Sizes);
        var plain = new PlainPlan(new Tensor(step.Op, step.Sizes, [x, floats]), 1);
        Kernels.Call(plain, new((ArraySegment<float>)numbers[0], (ArraySegment<float>)numbers[1], default, exact.Inside, default));
        var rounded = Call(step, numbers, Int8Products.Best, 3);
        double error = 0, size = 0;
        for (int i = 0; i < step.Length; i++)
        {
            error += Math.Pow(rounded[i] - exact.Inside[i], 2);
            size += Math.Pow(exact.Inside[i], 2);
        }
        Assert.InRange(Math.Sqrt(error / size), 0, most);
    }

    // What is read of a stored matrix in any other way is what the products are computed with.
    [Theory]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void TheFloatsAndTheLines_AreThoseThatAreStored(int bits, bool byRows)
    {
        var form = bits == 8 ? ElementType.Int8 : ElementType.Int4;
        var weight = Weight(form, byRows, 35, 70);
        var random = new Random(bits);
        // One side of zero, so that the zero points of 4 bits are far out.
        float[] numbers = [.. Enumerable.Range(0, weight.Length).Select(_ => random.NextSingle() + 3)];
        var stored = SmallWeights.Pack(numbers, weight);
        Assert.Equal(SmallWeights.Bytes(weight), stored.Values.Length);
        var floats = SmallWeights.Expand(weight, stored);
        Assert.All(numbers.Zip(floats), p => Assert.Equal(p.First, p.Second, bits == 8 ? 0.02f : 0.07f));

        var frozen = Weights.None;
        frozen.Add(weight, stored);
        var all = new CpuEngine().Compile(new Graph([], [Tensor.Widen(weight)], [weight])).Prepare(frozen).Run([])[0];
        Assert.Equal(floats, all);
        if (byRows)
        {
            var ids = new Tensor(Op.Input, [4]);
            var taken = new CpuEngine().Compile(new Graph([ids], [Tensor.Take(Tensor.Widen(weight), ids)], [weight]))
                .Prepare(frozen).Run([[34, 0, 17, 16]])[0];
            Assert.Equal(new[] { 34, 0, 17, 16 }.SelectMany(line => floats.Skip(line * 70).Take(70)), taken);
        }
    }

    private static void Compare(Tensor step, float[][] numbers)
    {
        var expected = Call(step, numbers, Int8Path.Plain, 1);
        foreach (var path in Int8Products.Supported)
        foreach (int tiles in new[] { 1, 2, 7, 64 })
        {
            var result = Call(step, numbers, path, tiles);
            for (int i = 0; i < expected.Length; i++)
                Assert.True(
                    BitConverter.SingleToInt32Bits(expected[i]) == BitConverter.SingleToInt32Bits(result[i])
                        || float.IsNaN(expected[i]) && float.IsNaN(result[i]),
                    $"{step.Op} of {step.Inputs[0]} and {step.Inputs[1]} in {step.Inputs[1].Type} with {path}, {tiles} tiles: " +
                    $"number {i} is {result[i]:R}, but should be {expected[i]:R}.");
        }
    }

    private static float[] Call(Tensor step, float[][] numbers, Int8Path path, int tiles)
    {
        var plan = new SmallProductPlan(step, tiles, path);
        var x = new Guarded(numbers[0].Length, numbers[0]);
        var result = new Guarded(step.Length);
        var scratch = new Guarded(checked((int)((plan.Sizes.Scratch + 3) / sizeof(float))));
        var stored = SmallWeights.Pack(numbers[1], step.Inputs[1]);
        Assert.Equal(plan.Sizes.Prepared, stored.Values.Length);
        Kernels.Call(plan, new(x.Inside, default, default, result.Inside, scratch.Inside, stored.Values));
        result.CheckGuards("result");
        scratch.CheckGuards("scratch");
        x.CheckGuards("rows");
        return [.. result.Inside];
    }
}
