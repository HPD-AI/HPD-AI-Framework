namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// What lasts from one run to the next, and weights that are frozen, through nothing but <see cref="IEngine"/>. Every
/// engine of <see cref="Engines"/> gets all of it.
/// </summary>
public class HeldValueTests
{
    /// <summary>Frozen or held, a weight means the same, whether or not a kernel lays it out first.</summary>
    [Theory]
    [EveryEngine(everyOperation: true)]
    [MissingEngine(everyOperation: true)]
    public void FrozenAndHeldWeights_GiveTheSameAsGiven(string engine, string operation)
    {
        var tested = Engines.Named(engine).Make();
        foreach (var made in Cases.Every(Enum.Parse<Op>(operation)))
        {
            var graph = made.WithGradients;
            var numbers = made.Numbers();
            var expected = tested.Prepared(graph).Run(numbers);

            // The inputs that all rows share are the weights here.
            bool[] isWeight = [.. made.Use.Leaves.Select(l => !l.PerRow && l.Kind != Kind.Lines)];
            var weights = made.Inputs.Select((x, i) => (Leaf: x, i)).Where(x => isWeight[x.i]).ToArray();
            Tensor[] given = [.. made.Inputs.Where((_, i) => !isWeight[i])];
            float[][] rest = [.. numbers.Where((_, i) => !isWeight[i])];
            var split = new Graph(given, graph.Outputs, [.. weights.Select(w => w.Leaf)]);
            var compiled = tested.Compile(split);

            var frozen = new Weights();
            foreach (var (leaf, i) in weights)
                frozen.Add(leaf, numbers[i]);
            var whenFrozen = compiled.Prepare(frozen).Run(rest);

            var program = compiled.Prepare(Weights.None);
            var held = program.Hold();
            for (int w = 0; w < weights.Length; w++)
                held[w] = Hold(tested, numbers[weights[w].i]);
            var whenHeld = program.Run(rest, held);

            for (int i = 0; i < expected.Length; i++)
            {
                Near.Check(expected[i], whenFrozen[i], 0, $"{made.Name}, frozen, output {i}");
                Near.Check(expected[i], whenHeld[i], 0, $"{made.Name}, held, output {i}");
            }
        }
    }

    /// <summary>
    /// A small training step: weights and their momentum change in every run, some rows of a table are written by their
    /// numbers, and a cache gets one line more, in place. What one run leaves is what the next one reads.
    /// </summary>
    private sealed class Stepping
    {
        public const int Rows = 9, Width = 33, Places = 24;

        private readonly Tensor _x = new(Op.Input, [Rows, Width]), _lines = new(Op.Input, [4]), _at = new(Op.Input, [1]), _line = new(Op.Input, [1]);
        private readonly Tensor _weights = new(Op.Weight, [Width, Width]), _momentum = new(Op.Weight, [Width, Width]);
        private readonly Tensor _table = new(Op.Weight, [50, 7]), _cache = new(Op.Weight, [2, Places, 5]);

        public Graph Graph { get; }

        public Stepping()
        {
            var y = Tanh(MatMul(_x, _weights));
            var gradient = MatMul(Transpose(_x), (1f - y * y) * y);
            var momentum = _momentum * 0.9f + gradient * 0.1f;
            var rows = Take(_table, _lines) * 0.5f + Sum(y);
            var newest = Reshape(Slice(y, 1, 0, 10), Rows, 2, 5)[..2, ..1, ..];
            var cache = Put(_cache, newest, 1, _at);
            // The position goes through a lookup, so that a wrong one fails only when it runs.
            var checkedLine = Take(_table, _line);
            Graph = new(
                [_x, _lines, _at, _line],
                [y, rows, Sum(cache, 2), checkedLine],
                [_weights, _momentum, _table, _cache],
                [
                    new(0, _weights - momentum * 0.05f), new(1, momentum), new(2, rows, Rows: _lines),
                    new(3, cache, InPlace: true)
                ]);
        }

        public static float[][] Start(int seed)
        {
            var random = new Random(seed);
            return [Made.Numbers(random, Width * Width), new float[Width * Width], Made.Numbers(random, 350), new float[2 * Places * 5]];
        }

        public static float[][] Inputs(int run)
        {
            var random = new Random(run + 100);
            // Four different rows.
            return [Made.Numbers(random, Rows * Width), [run % 50, (run + 7) % 50, 49 - run % 7, (run + 23) % 50], [run % Places], [run % 50]];
        }
    }

    private static IHeldValue Hold(IEngine engine, float[] numbers)
    {
        var value = engine.Hold(ElementType.Float32, numbers.Length);
        value.Write(StoredWeight.Of([.. numbers]));
        return value;
    }

    private static (IPrepared Program, Held Held) Prepare(IEngine engine, Stepping stepping, float[][] start, IPrepared? program = null)
    {
        program ??= engine.Prepared(stepping.Graph);
        var held = program.Hold();
        for (int i = 0; i < start.Length; i++)
            held[i] = Hold(engine, start[i]);
        return (program, held);
    }

    private static float[][] Read(Held held) => [.. Enumerable.Range(0, held.Count).Select(i => held[i]!.Read(keep: false).Floats().ToArray())];

    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void HeldValues_OverManyRuns_AreThoseOfTheReference(string engine)
    {
        var under = Engines.Named(engine);
        var stepping = new Stepping();
        var (tested, held) = Prepare(under.Make(), stepping, Stepping.Start(1));
        var (reference, expected) = Prepare(under.Against(), stepping, Stepping.Start(1));
        float distance = under.Against() is PlainEngine ? 1e-4f : under.Distance;
        var kept = new List<(float[] Numbers, float[] Then)>();
        for (int run = 0; run < 30; run++)
        {
            var inputs = Stepping.Inputs(run);
            float[][] outputs = tested.Run(inputs, held), wanted = reference.Run(inputs, expected);
            for (int i = 0; i < wanted.Length; i++)
                Near.Check(wanted[i], outputs[i], distance, $"run {run}, output {i}");
            var now = Read(held);
            var then = Read(expected);
            for (int i = 0; i < then.Length; i++)
                Near.Check(then[i], now[i], distance, $"run {run}, held value {i}");

            // Numbers that are kept stay as they are, whatever runs after.
            if (run % 3 == 0)
            {
                var numbers = held[run / 3 % 4]!.Read(keep: true).Floats();
                kept.Add((numbers, [.. numbers]));
            }
            Assert.All(kept, k => Near.Check(k.Then, k.Numbers, 0, $"kept numbers after run {run}"));
        }
    }

    /// <summary>Two threads run one prepared program at once, each with its own held values.</summary>
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void TwoCallers_HaveTheirOwnHeldValues(string engine)
    {
        var tested = Engines.Named(engine).Make();
        var stepping = new Stepping();
        var program = tested.Prepared(stepping.Graph);
        float[][][] expected = [.. Enumerable.Range(0, 2).Select(who =>
        {
            var (_, held) = Prepare(tested, stepping, Stepping.Start(who), program);
            for (int run = 0; run < 40; run++)
                program.Run(Stepping.Inputs(run + who), held);
            return Read(held);
        })];
        using var start = new Barrier(2);
        var errors = new Exception?[2];
        Thread[] callers = [.. Enumerable.Range(0, 2).Select(who => new Thread(() =>
        {
            try
            {
                var (_, held) = Prepare(tested, stepping, Stepping.Start(who), program);
                start.SignalAndWait();
                for (int run = 0; run < 40; run++)
                    program.Run(Stepping.Inputs(run + who), held);
                var now = Read(held);
                for (int i = 0; i < now.Length; i++)
                    Near.Check(expected[who][i], now[i], 0, $"caller {who}, held value {i}");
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

    /// <summary>
    /// A failed step leaves the weights, the optimizer's numbers and the table as they were. A cache that it may write
    /// in place is lost: all 0.
    /// </summary>
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void AFailedStep_ChangesNoWeight_AndDiscardsWhatItWroteInPlace(string engine)
    {
        var tested = Engines.Named(engine).Make();
        var stepping = new Stepping();
        var (program, held) = Prepare(tested, stepping, Stepping.Start(2));
        program.Run(Stepping.Inputs(0), held);

        // A line that is not in the table, a row to write that is not, and a position where there is no room.
        foreach (var (input, place, number) in new[] { (3, 0, 50f), (1, 2, 50f), (2, 0, Stepping.Places) })
        {
            program.Run(Stepping.Inputs(1), held);
            var before = Read(held);
            Assert.Contains(before[3], x => x != 0);
            var inputs = Stepping.Inputs(2);
            inputs[input][place] = number;
            Assert.ThrowsAny<ArgumentException>(() => program.Run(inputs, held));
            var after = Read(held);
            for (int i = 0; i < 3; i++)
                Near.Check(before[i], after[i], 0, $"held value {i} after a failure of input {input}");
            Assert.All(after[3], x => Assert.Equal(0, x));

            // And the next is as if nothing had happened, but for the cache.
            var (_, twin) = Prepare(tested, stepping, after, program);
            var good = Stepping.Inputs(3);
            float[][] outputs = program.Run(good, held), wanted = program.Run(good, twin);
            for (int i = 0; i < wanted.Length; i++)
                Near.Check(wanted[i], outputs[i], 0, $"output {i}");
        }
    }

    /// <summary>A write in place must not be seen by what reads what was there before.</summary>
    [Theory]
    [EveryEngine]
    [MissingEngine]
    public void WhatWasThereBefore_IsStillRead_WhenASliceIsWritten(string engine)
    {
        var tested = Engines.Named(engine).Make();
        Tensor x = new(Op.Input, [1, 1]), cache = new(Op.Weight, [1, 5]);
        var put = Put(cache, x, 1, Fill(2, 1));
        // In one order or another, the old numbers are needed: as an output, and in a step after the write.
        foreach (Tensor[] outputs in new Tensor[][] { [cache, put], [put, cache], [put, Sum(put) * 0f + cache], [put], [put, put * 2f] })
        {
            var program = tested.Prepared(new([x], outputs, [cache], [new(0, put, InPlace: true)]));
            var held = program.Hold();
            held[0] = Hold(tested, [1, 2, 3, 4, 5]);
            var results = program.Run([[9]], held);
            for (int i = 0; i < outputs.Length; i++)
            {
                float[] wanted = outputs[i] == cache || (outputs[i] != put && outputs.Length == 2 && outputs[i].Inputs[^1] == cache) ? [1, 2, 3, 4, 5]
                    : outputs[i] == put ? [1, 2, 9, 4, 5] : [2, 4, 18, 8, 10];
                Assert.Equal(wanted, results[i]);
            }
            Assert.Equal([1, 2, 9, 4, 5], held[0]!.Read(keep: false).Floats());
        }
    }
}
