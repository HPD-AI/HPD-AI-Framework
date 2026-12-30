namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// What every engine must do, through nothing but <see cref="IEngine"/>. A new engine gets all of it from one line in
/// <see cref="Engines"/>. Core counts are in <see cref="CoreCountTests"/>.
/// </summary>
public class ConformanceTests
{
    [Fact]
    public void EveryOperation_HasACase_ThatUsesIt()
    {
        Assert.Equal(Engines.Operations, Cases.Operations.Order());
        Assert.All(Engines.Operations, op => Assert.All(
            Cases.Every(op), c => Assert.Contains(c.Forward.Steps, t => t.Op == op)));
    }

    /// <summary>Every operation and its gradient, over mixed values and awkward shapes.</summary>
    [Theory]
    [EveryEngine(everyOperation: true)]
    [MissingEngine(everyOperation: true)]
    public void Operation_AndItsGradient(string engine, string operation)
    {
        var op = Enum.Parse<Op>(operation);
        var under = Engines.Named(engine).For(op);
        IEngine tested = under.Make(), reference = under.Against();
        foreach (var made in Cases.Every(op))
        {
            var graph = made.WithGradients;
            var numbers = made.Numbers();
            var expected = reference.Prepared(graph).Run(numbers);
            var actual = RunIntoNaN(tested.Prepared(graph), numbers);
            for (int i = 0; i < expected.Length; i++)
                Near.Check(expected[i], actual[i], Distance(under, reference, i == 0 && IsExact(op)), $"{made.Name}, output {i}");
        }
    }

    /// <summary>The numbers that go wrong first: NaN, infinities, both zeros, and the smallest and largest ones.</summary>
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void SpecialNumbers(string engine)
    {
        var under = Engines.Named(engine);
        float smallest = under.FlushesSubnormals ? 1.17549435e-38f : float.Epsilon;
        float[] special =
        [
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0f, -0f, 1, -1, smallest, -smallest,
            float.MaxValue, float.MinValue, 1e30f, -1e-30f, 89, -104
        ];
        // Every pair of them, and then some, so that the length fits no vector.
        int count = special.Length * special.Length + 2;
        float[] a = [.. Enumerable.Range(0, count).Select(i => special[i % special.Length])];
        float[] b = [.. Enumerable.Range(0, count).Select(i => special[i / special.Length % special.Length])];
        Tensor x = new(Op.Input, [1, count]), y = new(Op.Input, [1, count]);
        Tensor images = new(Op.Input, [1, 1, 2, count / 2]), other = new(Op.Input, [1, 1, 2, count / 2]);
        Tensor[] outputs =
        [
            x + y, x - y, x * y, x / y, x * 0.5f, x * float.NaN, Exp(x), Log(x), Sqrt(x), Sigmoid(x), Tanh(x), Relu(x), x > y,
            Where(x, x, y), Where(x, 1f, y), Where(x, y, -0f), Max(x, 0), Max(x, 1), Max(x),
            Reshape(x, count, 1), Permute(Reshape(x, 1, count), 1, 0), Expand(x, [3, count]), Slice(x, 1, 1, count - 2), Pad(x, 1, 1, 1),
            MaxPool(images, 1), new(Op.MaxPoolBack, [1, 1, 2, (count / 2) - (count / 2) % 2], [images[.., .., .., ..(count / 2 - count / 2 % 2)], MaxPool(images, 2), MaxPool(other, 2)], [2])
        ];
        var graph = new Graph([x, y, images, other], outputs);
        float[][] numbers = [a, b, a[..images.Length], b[..images.Length]];

        var reference = under.Against();
        var expected = reference.Prepared(graph).Run(numbers);
        var actual = RunIntoNaN(under.Make().Prepared(graph), numbers);
        for (int i = 0; i < expected.Length; i++)
            Near.Check(expected[i], actual[i], Distance(under, reference, true), $"output {i}, {outputs[i].Op}");
    }

    [Theory]
    [EveryEngine(everyOperation: true)]
    [MissingEngine(everyOperation: true)]
    public void ARow_GivesTheSameBits_AloneAndAmongOthers(string engine, string operation)
    {
        var tested = Engines.Named(engine).Make();
        var variants = Cases.Of(Enum.Parse<Op>(operation)).Where(v => v.Alone).ToArray();
        // These mix rows in every form: they add them up, or move them.
        Assert.Equal(operation is "ConvWeight" or "AddAt" or "FirstAt", variants.Length == 0);

        foreach (var variant in variants)
        {
            Built many = new(variant, variant.Rows.Max()), one = new(variant, 1);
            var numbers = many.Numbers();
            var graph = many.WithGradients;
            var together = tested.Prepared(graph).Run(numbers);
            var alone = tested.Prepared(one.WithGradients);
            bool[] perRow = many.PerRow(graph);
            // The first, the last, and one in the middle. All of a few.
            foreach (int row in many.Rows <= 13 ? Enumerable.Range(0, many.Rows) : [0, many.Rows / 2, many.Rows - 1])
            {
                var its = alone.Run([.. numbers.Select((n, i) => many.Use.Leaves[i].PerRow ? Row(n, row, many.Rows) : n)]);
                for (int i = 0; i < its.Length; i++)
                    if (perRow[i])
                        Near.Check(Row(together[i], row, many.Rows), its[i], Engines.Named(engine).For(Enum.Parse<Op>(operation)).OwnDistance, $"{many.Name}, row {row}, output {i}");
            }
        }

        static float[] Row(float[] all, int row, int rows) => all[(row * (all.Length / rows))..((row + 1) * (all.Length / rows))];
    }

    /// <summary>A network whose steps an engine may do a few rows at a time, large enough for that.</summary>
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void ARow_GivesTheSameBits_InADeepNetwork(string engine)
    {
        var tested = Engines.Named(engine).Make();
        var made = new Built(Deep, 37);
        var one = new Built(Deep, 1);
        var numbers = made.Numbers();
        var together = tested.Prepared(made.Forward).Run(numbers)[0];
        var alone = tested.Prepared(one.Forward);
        int length = together.Length / 37;
        for (int row = 0; row < 37; row++)
            Near.Check(
                together[(row * length)..((row + 1) * length)],
                alone.Run([numbers[0][(row * 3 * 24 * 24)..((row + 1) * 3 * 24 * 24)], numbers[1]])[0], Engines.Named(engine).OwnDistance, $"row {row}");
    }

    private static readonly Variant Deep = new("A deep network", [37], r => new(
        [new([r, 3, 24, 24], PerRow: true), new([3, 3, 3, 3])],
        x =>
        {
            var h = Relu(Conv(x[0], x[1], 1, 1));
            h = Tanh(Conv(h, x[1], 1, 1)) + x[0] * 0.5f;
            return MaxPool(h, 2) * 0.7f;
        }), true);

    [Theory]
    [EveryEngine(everyOperation: true)]
    [MissingEngine(everyOperation: true)]
    public void RepeatedRuns_GiveTheSame(string engine, string operation)
    {
        var tested = Engines.Named(engine).Make();
        foreach (var made in Cases.Every(Enum.Parse<Op>(operation)))
        {
            var program = tested.Prepared(made.WithGradients);
            float[][] first = made.Numbers(1), second = made.Numbers(2);
            float[][] kept = [.. first.Select(n => n.ToArray())];
            var before = program.Run(first);
            var between = program.Run(second);
            var after = RunIntoNaN(program, first);
            for (int i = 0; i < before.Length; i++)
                Near.Check(before[i], after[i], 0, $"{made.Name}, output {i}");
            // Nothing of the run between may be left.
            var fresh = tested.Prepared(made.WithGradients).Run(second);
            for (int i = 0; i < between.Length; i++)
                Near.Check(fresh[i], between[i], 0, $"{made.Name}, second numbers, output {i}");
            for (int i = 0; i < first.Length; i++)
                Near.Check(kept[i], first[i], 0, $"{made.Name}: input {i} was written over");
        }
    }

    /// <summary>Two threads run the same compiled graph at once, each with its own numbers.</summary>
    [Theory]
    [EveryEngine(everyOperation: true)]
    [MissingEngine(everyOperation: true)]
    public void TwoCallers_DoNotDisturbEachOther(string engine, string operation)
    {
        var tested = Engines.Named(engine).Make();
        // The last of the operation's cases are its largest, which are shared between cores.
        foreach (var made in Cases.Every(Enum.Parse<Op>(operation)).TakeLast(3))
        {
            var program = tested.Prepared(made.WithGradients);
            float[][][] numbers = [made.Numbers(1), made.Numbers(2)];
            var expected = numbers.Select(n => program.Run(n)).ToArray();
            using var start = new Barrier(2);
            var errors = new Exception?[2];
            Thread[] callers = [.. Enumerable.Range(0, 2).Select(who => new Thread(() =>
            {
                try
                {
                    float[][] outputs = [.. expected[who].Select(e => new float[e.Length])];
                    start.SignalAndWait();
                    for (int run = 0; run < 20; run++)
                    {
                        program.Run(numbers[who], program.Hold(), outputs);
                        for (int i = 0; i < outputs.Length; i++)
                            Near.Check(expected[who][i], outputs[i], 0, $"{made.Name}, caller {who}, run {run}, output {i}");
                    }
                }
                catch (Exception error)
                {
                    errors[who] = error;
                }
            }))];
            foreach (var caller in callers)
                caller.Start();
            foreach (var caller in callers)
                caller.Join();
            Assert.All(errors, Assert.Null);
        }
    }

    /// <summary>A line that is not in a table makes a step fail. Nothing of that may stay behind.</summary>
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void AfterAStepThatFailed_TheNextIsRight(string engine)
    {
        var tested = Engines.Named(engine).Make();
        Tensor table = new(Op.Input, [5, 64]), ids = new(Op.Input, [2048]), x = new(Op.Input, [2048, 64]);
        var looked = Tanh(Take(table, ids) + x) * x;
        var inLoop = While([x], _ => 1f, s => [s[0] + Reshape(Take(table, s[0][.., ..1] * 0f + Reshape(ids, 2048, 1)), 2048, 64)], max: 3)[0];
        foreach (var graph in new[]
        {
            new Graph([table, ids, x], [Take(table, ids)]),
            new Graph([table, ids, x], [looked, Sum(looked, 0), looked * looked + x]),
            new Graph([table, ids, x], [x * 2f + 1f, Take(table, ids) * (x * 2f + 1f)]),
            new Graph([table, ids, x], [inLoop])
        })
        {
            var random = new Random(7);
            float[] lines = Made.Numbers(random, 320), numbers = Made.Numbers(random, x.Length);
            float[] good = [.. Enumerable.Range(0, 2048).Select(i => (float)(i % 5))];
            float[] bad = [.. good];
            bad[1500] = 5;

            var program = tested.Prepared(graph);
            var expected = program.Run([lines, good, numbers]);
            for (int again = 0; again < 3; again++)
            {
                Assert.ThrowsAny<ArgumentException>(() => program.Run([lines, bad, numbers]));
                var after = RunIntoNaN(program, [lines, good, numbers]);
                for (int i = 0; i < expected.Length; i++)
                    Near.Check(expected[i], after[i], 0, $"output {i}");
            }
            Assert.ThrowsAny<ArgumentException>(() => program.Run([lines, good[1..], numbers]));
        }
    }

    /// <summary>
    /// The same for what a <see cref="Step"/> keeps: the weights and the optimizer's numbers. A step only runs on
    /// <see cref="Engine.Current"/>, so this is not one of those that an added engine gets.
    /// </summary>
    [Fact]
    public void AStepThatFails_LeavesWeightsAndOptimizerAsTheyWere()
    {
        var (failed, failedWeight) = Trained();
        var (twin, twinWeight) = Trained();
        float[] before = [.. failedWeight.Data!];
        Assert.ThrowsAny<ArgumentException>(() => failed(5));
        Assert.Equal(before, failedWeight.Data!);

        // What the optimizer keeps is only seen in what it does next.
        failed(1);
        twin(1);
        Assert.Equal(twinWeight.Data!, failedWeight.Data!);

        static (Action<float> Run, Weight Weight) Trained()
        {
            var weight = new Weight(Start.Ones);
            var adam = new Adam();
            var step = new Step(x =>
            {
                adam.Update(Gradients.Of(Sum(Take(weight.Of(3, 2), x[0] * 1f) * 0.5f)));
                return [];
            });
            // Line 5 is not in a table of 3, but only the engine finds that out, because the number is computed.
            void Run(float line) => step.Run(new Values([line], 1));
            Run(0);
            Run(2);
            return (Run, weight);
        }
    }

    /// <summary>
    /// Against the plain definitions, a result that adds up nothing must have the very same bits. Another engine has the
    /// one distance it states, for all of its numbers.
    /// </summary>
    private static float Distance(EngineUnderTest under, IEngine reference, bool addsUpNothing)
        => reference is PlainEngine && addsUpNothing ? 0 : under.Distance;

    /// <summary>Which results must have the very bits of the plain definition: those of operations that add up nothing.</summary>
    internal static bool IsExact(Op op) => op is not (Op.Sum or Op.MatMul or Op.Conv or Op.ConvInput or Op.ConvWeight or Op.ByteMatMul or Op.While or Op.Attend or Op.MatMulTransposed);

    /// <summary>Runs into outputs full of NaN, so that a number that is not written shows.</summary>
    internal static float[][] RunIntoNaN(IPrepared program, float[][] inputs)
    {
        float[][] outputs = [.. program.Graph.Outputs.Select(o => Enumerable.Repeat(float.NaN, o.Length).ToArray())];
        program.Run(inputs, program.Hold(), outputs);
        return outputs;
    }
}

internal static class Near
{
    /// <summary>With a distance of 0, the same bits, except that any NaN is as good as another.</summary>
    public static void Check(float[] expected, float[] actual, float distance, string where)
    {
        Assert.True(expected.Length == actual.Length, $"{where}: {actual.Length} numbers instead of {expected.Length}.");
        float largest = 1;
        foreach (float number in expected)
            if (float.IsFinite(number))
                largest = MathF.Max(largest, MathF.Abs(number));
        for (int i = 0; i < expected.Length; i++)
        {
            float e = expected[i], a = actual[i];
            bool same = BitConverter.SingleToInt32Bits(e) == BitConverter.SingleToInt32Bits(a) || (float.IsNaN(e) && float.IsNaN(a));
            if (!same && !(distance > 0 && MathF.Abs(e - a) <= distance * largest))
                Assert.Fail($"{where}: number {i} of {expected.Length} is {a:R}, but should be {e:R}.");
        }
    }
}
