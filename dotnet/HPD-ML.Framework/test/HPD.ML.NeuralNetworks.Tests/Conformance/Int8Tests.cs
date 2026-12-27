namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Runtime.InteropServices;

/// <summary>
/// Products in 8 bits (<see cref="Precision.Int8"/>), which the cases cannot make. Every way of adding them up that runs
/// here gives the bits of the plain loop, on any number of tiles, and the results are near those in 32 bits.
/// </summary>
public class Int8Tests
{
    // Rows and widths around the blocks of 32, and lines around the panels of 16 and the four of them that go together.
    private static readonly (int Rows, int Inner, int Lines)[] Shapes =
    [
        (1, 1, 1), (1, 31, 5), (1, 33, 16), (4, 64, 17), (5, 70, 70), (9, 100, 33), (3, 65, 129), (1, 768, 1001), (61, 129, 40)
    ];

    /// <summary>A product for each shape, with the weight as columns and as the lines of a table.</summary>
    internal static IEnumerable<Tensor> Steps => Shapes.SelectMany(s => new[] { Step(s.Rows, s.Inner, s.Lines, false), Step(s.Rows, s.Inner, s.Lines, true) });

    /// <summary>Those whose bits are recorded.</summary>
    internal static IEnumerable<(string Op, string Name, Graph Graph, float[][] Numbers)> Recorded
        => Steps.Select(step => (
            $"{step.Op} in 8 bits", $"{step.Inputs[0]} and {step.Inputs[1]}",
            new Graph([.. step.Inputs.Where(i => i.Op == Op.Input)], [step], [.. step.Inputs.Where(i => i.Op == Op.Weight)]),
            Numbers(step)));

    private static Tensor Step(int rows, int inner, int lines, bool turned)
    {
        Tensor x = new(Op.Input, [rows, inner]), weight = new(Op.Weight, turned ? [lines, inner] : [inner, lines]);
        return new(turned ? Op.MatMulTransposed : Op.MatMul, [rows, lines], [x, weight], [(int)Precision.Int8]);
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
    public void TheEngine_TakesThe8BitKernel()
        => Assert.All(Steps, step => Assert.Equal("8-bit", Kernels.For(step).Name));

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
            [float.MaxValue, float.MinValue, 1], [0.5f, 1.5f, 2.5f, -0.5f, -1.5f, 127, -127]
        ];
        foreach (var step in new[] { Step(5, 40, 19, false), Step(5, 40, 19, true) })
        foreach (var numbers in worst)
        {
            float[] Filled(Tensor input, float[] with) => [.. Enumerable.Range(0, input.Length).Select(i => with[i % with.Length])];
            float[] ordinary = [1, -2, 0.25f, 3, 0];
            Compare(step, [Filled(step.Inputs[0], numbers), Filled(step.Inputs[1], ordinary)]);
            Compare(step, [Filled(step.Inputs[0], ordinary), Filled(step.Inputs[1], numbers)]);
        }
    }

    [Fact]
    public void ARowThatIsNotFinite_GivesNaN_AndTheOthersDoNot()
    {
        var step = Step(2, 40, 3, false);
        float[] x = [.. Enumerable.Repeat(1f, 80)];
        x[50] = float.PositiveInfinity;
        var result = Call(step, [x, [.. Enumerable.Repeat(1f, 120)]], Int8Products.Best, 1, prepare: false);
        Assert.All(result[..3], r => Assert.Equal(40, r, 0.5f));
        Assert.All(result[3..], r => Assert.True(float.IsNaN(r)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheResults_AreNearThoseIn32Bits(bool turned)
    {
        var step = Step(7, 301, 90, turned);
        var random = new Random(5);
        float[][] numbers = [.. step.Inputs.Select(i => Enumerable.Range(0, i.Length).Select(_ => random.NextSingle() * 2 - 1).ToArray())];
        var exact = new Guarded(step.Length);
        var plain = new PlainPlan(step, 1);
        Kernels.Call(plain, new((ArraySegment<float>)numbers[0], (ArraySegment<float>)numbers[1], default, exact.Inside, default));
        var rounded = Call(step, numbers, Int8Products.Best, 3, prepare: true);
        double error = 0, size = 0;
        for (int i = 0; i < step.Length; i++)
        {
            error += Math.Pow(rounded[i] - exact.Inside[i], 2);
            size += Math.Pow(exact.Inside[i], 2);
        }
        Assert.InRange(Math.Sqrt(error / size), 0, 0.01);
    }

    private static void Compare(Tensor step, float[][] numbers)
    {
        var expected = Call(step, numbers, Int8Path.Plain, 1, prepare: false);
        foreach (var path in Int8Products.Supported)
        foreach (int tiles in new[] { 1, 2, 7, 64 })
        foreach (bool prepare in new[] { false, true })
        {
            var result = Call(step, numbers, path, tiles, prepare);
            for (int i = 0; i < expected.Length; i++)
                Assert.True(
                    BitConverter.SingleToInt32Bits(expected[i]) == BitConverter.SingleToInt32Bits(result[i])
                        || float.IsNaN(expected[i]) && float.IsNaN(result[i]),
                    $"{step.Op} of {step.Inputs[0]} and {step.Inputs[1]} with {path}, {tiles} tiles, prepared {prepare}: " +
                    $"number {i} is {result[i]:R}, but should be {expected[i]:R}.");
        }
    }

    private static float[] Call(Tensor step, float[][] numbers, Int8Path path, int tiles, bool prepare)
    {
        var plan = new Int8Plan(step, tiles, prepare, path);
        var x = new Guarded(numbers[0].Length, numbers[0]);
        var weight = new Guarded(numbers[1].Length, numbers[1]);
        var result = new Guarded(step.Length);
        var scratch = new Guarded(checked((int)((plan.Sizes.Scratch + 3) / sizeof(float))));
        var memory = default(ReadOnlyMemory<byte>);
        if (prepare)
        {
            var bytes = new Guarded(checked((int)(plan.Sizes.Prepared / sizeof(float))));
            plan.Prepare(StoredWeight.Of(numbers[1]), MemoryMarshal.AsBytes(bytes.Inside.AsSpan()));
            bytes.CheckGuards("prepared");
            memory = StoredWeight.Of([.. bytes.Inside]).Values;
        }
        Kernels.Call(plan, new(x.Inside, prepare ? default(ArraySegment<float>) : weight.Inside, default, result.Inside, scratch.Inside, memory));
        result.CheckGuards("result");
        scratch.CheckGuards("scratch");
        x.CheckGuards("rows");
        weight.CheckGuards("weight");
        return [.. result.Inside];
    }
}
