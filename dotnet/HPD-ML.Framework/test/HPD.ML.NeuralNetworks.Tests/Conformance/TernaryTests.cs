namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Runtime.InteropServices;

/// <summary>
/// Products with a ternary weight, which the cases cannot make: such a weight is never an input. Every kernel that takes
/// them gives the bits of the plain kernel, and that one those of <see cref="PlainEngine"/> with the same numbers in
/// float, times the scale.
/// </summary>
public class TernaryTests
{
    /// <summary>A product for each pair of sizes, as the kernels see it.</summary>
    internal static IEnumerable<Tensor> Steps
        => from rows in new[] { 1, 3, 4, 5, 8, 9, 13, 61 }
           from inner in new[] { 1, 3, 4, 5, 64, 129, 301 }
           from columns in new[] { 1, 7, 16, 17, 33, 100 }
           select Step(rows, inner, columns);

    private static Tensor Step(int rows, int inner, int columns)
        => new(Op.ByteMatMul, [rows, columns],
            [new(Op.Input, [rows, inner]), new(Op.Weight, [inner, columns]) { Type = ElementType.Ternary }]);

    [Fact]
    public void EveryKernel_GivesTheBitsOfThePlainOne_AndWritesNothingOutside()
    {
        var random = new Random(3);
        foreach (var step in Steps.Append(Step(300, 70, 520)))
        {
            int inner = step.Inputs[0].Sizes[1];
            float[] rows = [.. Enumerable.Range(0, step.Inputs[0].Length).Select(_ => random.Next(9) == 0 ? 0 : random.NextSingle() * 4 - 2)];
            float[] weight = [.. Enumerable.Range(0, step.Inputs[1].Length).Select(_ => (float)(random.Next(3) - 1))];
            Check(step, rows, weight, 0.3f, againstFloats: true);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void TheLargestSums_AreExact(int weight)
    {
        // Every byte 127 and every value the same, over the longest row there is: nothing may be cut off on the way.
        foreach (var (rows, columns) in new[] { (1, 1), (9, 17) })
        {
            var step = Step(rows, Tensor.MostByteInner, columns);
            float[] x = [.. Enumerable.Repeat(127f, step.Inputs[0].Length)];
            var result = Check(step, x, [.. Enumerable.Repeat((float)weight, step.Inputs[1].Length)], 1, againstFloats: false);
            Assert.All(result, r => Assert.Equal(127f * weight * Tensor.MostByteInner, r));
        }
        Assert.Throws<ArgumentException>(()
            => Tensor.ByteMatMul(new(Op.Input, [1, Tensor.MostByteInner + 1]), new(Op.Input, [Tensor.MostByteInner + 1, 1])));
    }

    /// <summary>Rows with NaN or an infinity, of zeros alone, of the smallest and the largest numbers, and with ties.</summary>
    [Fact]
    public void TheWorstRows_GiveTheSame()
    {
        float[][] rows =
        [
            [float.NaN, 1, 2, 3, 4], [float.PositiveInfinity, 0, 0, 0, 0], [1, float.NegativeInfinity, 1, 1, 1], [0, 0, 0, 0, 0],
            [-0f, -0f, -0f, -0f, -0f], [float.Epsilon, -float.Epsilon, 0, 0, float.Epsilon], [1e-43f, -1e-43f, 3e-43f, 0, 2e-44f],
            [float.MaxValue, float.MinValue, 1, -1, 0], [127, 0.5f, 1.5f, 2.5f, -2.5f]
        ];
        var random = new Random(8);
        var step = Step(rows.Length, 5, 19);
        float[] weight = [.. Enumerable.Range(0, step.Inputs[1].Length).Select(_ => (float)(random.Next(3) - 1))];
        float[] result = Check(step, [.. rows.SelectMany(r => r)], weight, 0.7f, againstFloats: true);
        Assert.All(result[..(3 * 19)], r => Assert.True(float.IsNaN(r)));
        Assert.All(result[(3 * 19)..(5 * 19)], r => Assert.Equal(0, BitConverter.SingleToInt32Bits(r)));
    }

    [Fact]
    public void Packing_KeepsEveryValue_AndGoesBackToTrainableNumbers()
    {
        var random = new Random(4);
        foreach (int length in new[] { 1, 2, 3, 4, 5, 63, 1000 })
        {
            float[] hidden = [.. Enumerable.Range(0, length).Select(_ => random.NextSingle() * 4 - 2)];
            var packed = new TernaryNumbers(Ternary.Pack(hidden, 1), length);
            float scale = packed.Weight.Scales.Span[0];
            Assert.Equal((length + 3) / 4, packed.Weight.Values.Length);
            Assert.Equal(hidden.Average(MathF.Abs), scale, 1e-5f);
            Assert.Equal(hidden.Select(h => MathF.Round(Math.Clamp(h / scale, -1, 1)) * scale), packed);
            var again = new TernaryNumbers(Ternary.Pack(Ternary.Trainable(packed), 1), length);
            Assert.True(packed.Weight.Values.Span.SequenceEqual(again.Weight.Values.Span));
            Assert.Equal(scale, again.Weight.Scales.Span[0], scale * 1e-5f);
        }
    }

    [Fact]
    public void TheNumberOfCores_ChangesNoResult()
    {
        var random = new Random(9);
        Tensor x = new(Op.Input, [70, 900]), w = new(Op.Weight, [900, 500]) { Type = ElementType.Ternary };
        var frozen = new Weights();
        frozen.Add(w, Ternary.Pack([.. Made.Numbers(random, w.Length)], 900));
        var program = new CpuEngine().Compile(new Graph([x], [Tensor.ByteMatMul(x, w)], [w])).Prepare(frozen);
        Assert.Equal("ternary bytes", Assert.Single(program.Kernels).Kernel);
        float[] rows = Made.Numbers(random, x.Length);
        var expected = program.Run([rows])[0];
        int before = Cores.Count;
        try
        {
            foreach (int cores in new[] { 1, 2, 3, 16 })
            {
                Cores.Count = cores;
                Near.Check(expected, program.Run([rows])[0], 0, $"{cores} cores");
            }
        }
        finally
        {
            Cores.Count = before;
        }
    }

    /// <summary>One step with every kernel that takes it, on several numbers of tiles.</summary>
    private static float[] Check(Tensor step, float[] rows, float[] values, float scale, bool againstFloats)
    {
        var bytes = new byte[Ternary.Bytes(values.Length)];
        for (int i = 0; i < values.Length; i++)
            bytes[i / 4] |= (byte)(((int)values[i] + 1) << (i % 4 * 2));
        var stored = new StoredWeight(ElementType.Ternary, bytes, new[] { scale });

        float[]? expected = null;
        if (againstFloats)
        {
            Tensor x = new(Op.Input, step.Inputs[0].Sizes), w = new(Op.Input, step.Inputs[1].Sizes);
            var made = Tensor.ByteMatMul(x, w);
            expected = [.. PlainEngine.Evaluate(new([x, w], [made]), [rows, values])[made].Select(n => n * scale)];
        }

        float[]? first = null;
        foreach (var kernel in Kernels.All.Where(k => k.Accepts(step, Processor.Here)).Reverse())
            foreach (int tiles in new[] { 1, 2, 7, 64 })
            {
                string where = $"{step} with {kernel.Name}, {step.Inputs[0]} rows, {tiles} tiles";
                var plan = kernel.Plan(step, tiles, prepared: true);
                Assert.Equal(1, kernel.Prepares(step));
                var prepared = new Guarded(checked((int)((plan.Sizes.Prepared + 3) / 4)));
                var memory = MemoryMarshal.AsBytes(prepared.Inside.AsSpan());
                plan.Prepare(stored, memory[..(int)plan.Sizes.Prepared]);
                var given = new Guarded(rows.Length, rows);
                var result = new Guarded(step.Length);
                var scratch = new Guarded(checked((int)((plan.Sizes.Scratch + 3) / 4)));
                Kernels.Call(plan, new(given.Inside, default, default, result.Inside, scratch.Inside, memory.ToArray()));
                prepared.CheckGuards(where + ", prepared");
                result.CheckGuards(where + ", result");
                scratch.CheckGuards(where + ", scratch");
                given.CheckGuards(where + ", input");

                float[] numbers = [.. result.Inside];
                expected ??= numbers;
                first ??= numbers;
                Near.Check(expected, numbers, 0, where);
            }
        return first!;
    }
}
