namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using System.Diagnostics;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary><see cref="Optimizer.OnlyUsedRows"/>: an update changes only the rows of a table that the batch used.</summary>
public sealed partial class RowsTests : IDisposable
{
    private const int Lines = 12, Width = 3;
    private const float Rate = 0.1f, Decay = 0.2f;

    // Different lines, lines that come twice, and lines 10 and 11 that nothing ever uses.
    private static readonly float[][] Batches =
    [
        [1, 4, 1, 7], [2, 2, 2, 2], [4, 0, 9, 1], [3, 5, 6, 8], [1, 1, 4, 0], [7, 9, 2, 3]
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-rows-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static float[] Table(int lines = Lines) => [.. Enumerable.Range(0, lines * Width).Select(i => (i * 7 % 11 - 5) * 0.1f)];

    private static Weight Held(float[] numbers, int lines = Lines)
    {
        var weight = new Weight();
        weight.Load("table", [lines, Width], [.. numbers]);
        return weight;
    }

    /// <summary>A loss whose gradient for each looked up line depends on that line and on the place in the batch.</summary>
    private static Tensor Loss(Tensor table, Tensor ids)
    {
        var taken = Take(table, ids);
        var factors = Constant([.. Enumerable.Range(0, ids.Shape[0] * Width).Select(i => 0.3f + i % 5 * 0.2f)], ids.Shape[0], Width);
        return Sum(taken * taken * factors + taken);
    }

    private static Step Training(Weight table, Optimizer optimizer, float? clipTotal = null, int lines = Lines, Func<Gradients, Gradients>? change = null)
        => new(x =>
        {
            var gradients = Gradients.Of(Loss(table.Of(lines, Width), x[0]));
            optimizer.Update(change is null ? gradients : change(gradients), clipTotal);
            return [];
        });

    private static Values Ids(float[] ids) => new(ids, ids.Length);

    /// <summary>The gradient of <see cref="Loss"/>, a line at a time, with those of a line that comes twice added up.</summary>
    private static SortedDictionary<int, float[]> Gradient(float[] table, float[] ids)
    {
        var rows = new SortedDictionary<int, float[]>();
        for (int i = 0; i < ids.Length; i++)
        {
            int line = (int)ids[i];
            if (!rows.TryGetValue(line, out var row))
                rows[line] = row = new float[Width];
            for (int c = 0; c < Width; c++)
                row[c] += 2 * table[line * Width + c] * (0.3f + (i * Width + c) % 5 * 0.2f) + 1;
        }
        return rows;
    }

    /// <summary>Adam written out: it looks at the lines of the gradient and at nothing else.</summary>
    private sealed class ByHand(float[] table)
    {
        public readonly float[] Table = [.. table];
        private readonly float[] _mean = new float[table.Length], _size = new float[table.Length];
        private int _count;

        public void Update(SortedDictionary<int, float[]> gradient, float? clipTotal = null)
        {
            _count++;
            double total = Math.Sqrt(gradient.Values.Sum(row => row.Sum(g => (double)g * g)));
            double factor = clipTotal is { } most && total > most ? most / total : 1;
            foreach (var (line, row) in gradient)
                for (int c = 0; c < Width; c++)
                {
                    int at = line * Width + c;
                    double g = row[c] * factor;
                    _mean[at] = (float)(_mean[at] * 0.9 + g * 0.1);
                    _size[at] = (float)(_size[at] * 0.999 + g * g * 0.001);
                    double step = _mean[at] / (1 - Math.Pow(0.9, _count)) / (Math.Sqrt(_size[at] / (1 - Math.Pow(0.999, _count))) + 1e-8);
                    Table[at] -= (float)(Rate * (step + Decay * Table[at]));
                }
        }
    }

    private static void Near(float[] expected, float[] actual, float distance = 1e-4f)
        => Assert.Equal(expected, actual, (a, b) => MathF.Abs(a - b) <= distance);

    private static uint[] Bits(IEnumerable<float> numbers) => [.. numbers.Select(BitConverter.SingleToUInt32Bits)];

    private static float[] Line(float[] table, int line) => table[(line * Width)..((line + 1) * Width)];

    private static Adam Adam(bool rows, float decay = Decay) => new(Rate, decay: decay) { OnlyUsedRows = rows };

    [Theory]
    [InlineData(null)]
    [InlineData(2f)]
    public void UsedRows_AreChangedByAdam_AndTheOthersNotAtAll(float? clipTotal)
    {
        var table = Held(Table());
        var step = Training(table, Adam(rows: true), clipTotal);
        var expected = new ByHand(Table());
        var used = new HashSet<int>();
        foreach (var ids in Batches)
        {
            float[] before = [.. table.Data!];
            expected.Update(Gradient(expected.Table, ids), clipTotal);
            step.Run(Ids(ids));
            used.UnionWith(ids.Select(i => (int)i));

            // Weight decay, momentum and the fading of sizes would all move a row that this batch does not use.
            foreach (int line in Enumerable.Range(0, Lines).Except(ids.Select(i => (int)i)))
                Assert.Equal(Bits(Line(before, line)), Bits(Line(table.Data!, line)));
            // And what is remembered about a row that was left alone shows in what happens when it is used again.
            Near(expected.Table, table.Data!);
        }
        Assert.DoesNotContain(10, used);
        Assert.Equal(Bits(Line(Table(), 11)), Bits(Line(table.Data!, 11)));
    }

    [Fact]
    public void WhenEveryRowIsUsed_ItIsTheOrdinaryUpdate()
    {
        float[] all = [.. Enumerable.Range(0, Lines).Select(i => (float)i), 3, 3];
        Weight rows = Held(Table()), whole = Held(Table());
        Step byRows = Training(rows, Adam(rows: true), clipTotal: 3), ordinary = Training(whole, Adam(rows: false), clipTotal: 3);
        for (int i = 0; i < 5; i++)
        {
            byRows.Run(Ids(all));
            ordinary.Run(Ids(all));
        }
        Near(whole.Data!, rows.Data!, 1e-5f);
    }

    [Fact]
    public void TheChoiceOff_MovesRowsThatAreNotUsed()
    {
        var table = Held(Table());
        var step = Training(table, Adam(rows: false));
        step.Run(Ids([1]));
        Assert.NotEqual(Line(Table(), 10), Line(table.Data!, 10)); // by the decay
    }

    [Fact]
    public void SeveralLookupsOfOneTable_AreAddedUp_AndGradientChangesApplyToTheRows()
    {
        Weight rows = Held(Table()), whole = Held(Table());
        var a = Step(rows, true);
        var b = Step(whole, false);
        for (int i = 0; i < 4; i++)
        {
            a.Run(Ids([1, 4, 1]), Ids([4, 6]));
            b.Run(Ids([1, 4, 1]), Ids([4, 6]));
            foreach (int line in new[] { 1, 4, 6 })
                Near(Line(whole.Data!, line), Line(rows.Data!, line), 1e-5f);
        }
        Assert.Equal(Line(Table(), 0), Line(rows.Data!, 0));

        static Step Step(Weight table, bool byRows)
        {
            var adam = Adam(byRows, decay: 0);
            return new(x =>
            {
                var t = table.Of(Lines, Width);
                var gradients = Gradients.Of(Loss(t, x[0]) + Sum(Take(t, x[1]) * 3f));
                adam.Update(gradients.Clip(2).Each(g => g * 0.5f).ClipTotal(1), clipTotal: 0.8f);
                return [];
            });
        }
    }

    /// <summary>A row is compared with a whole update: it has no momentum yet in either, at its first use.</summary>
    [Fact]
    public void AWeightThatIsAlsoReadAsAWhole_IsChangedAsAWhole()
    {
        Weight chosen = Held(Table()), ordinary = Held(Table());
        var a = Step(chosen, true);
        var b = Step(ordinary, false);
        for (int i = 0; i < 4; i++)
        {
            a.Run(Ids(Batches[i]));
            b.Run(Ids(Batches[i]));
            Assert.Equal(Bits(ordinary.Data!), Bits(chosen.Data!));
        }

        static Step Step(Weight table, bool rows)
        {
            var adam = Adam(rows);
            return new(x =>
            {
                var t = table.Of(Lines, Width);
                adam.Update(Gradients.Of(Loss(t, x[0]) + Sum(t * t) * 0.01f));
                return [];
            });
        }
    }

    [Fact]
    public void TheRestOfTheStep_SeesTheNewRows()
    {
        var table = Held(Table());
        var adam = Adam(rows: true);
        var step = new Step(x =>
        {
            var t = table.Of(Lines, Width);
            adam.Update(Gradients.Of(Loss(t, x[0])));
            return [table.Of(Lines, Width)];
        });
        foreach (var ids in Batches)
            Assert.Equal(Bits(step.Run(Ids(ids))[0].Data), Bits(table.Data!));
    }

    private sealed partial class Momentum() : Optimizer(0.01f)
    {
        protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        {
            var speed = memory["speed"] = memory["speed"] * 0.5f + gradient;
            return weight - speed * 0.01f;
        }
    }

    [Fact]
    public void AnOptimizerOfYourOwn_GetsTheUsedRows()
    {
        var table = Held(Table());
        var step = Training(table, new Momentum { OnlyUsedRows = true });
        float[] expected = Table(), speed = new float[Lines * Width];
        foreach (var ids in Batches)
        {
            foreach (var (line, row) in Gradient(expected, ids))
                for (int c = 0; c < Width; c++)
                {
                    speed[line * Width + c] = speed[line * Width + c] * 0.5f + row[c];
                    expected[line * Width + c] -= speed[line * Width + c] * 0.01f;
                }
            step.Run(Ids(ids));
            Near(expected, table.Data!);
        }
    }

    /// <summary>Gradients added up over batches of different sizes and then applied once.</summary>
    [Fact]
    public void InParts_OnlyTheRowsOfAnyPartChange_AsFromOneBatch()
    {
        float[][] parts = [[1, 4, 1, 7], [4, 4], [2, 7, 9]];
        var table = Held(Table());
        var step = InParts(table, Adam(rows: true));
        var expected = new ByHand(Table());
        for (int update = 0; update < 4; update++)
        {
            // The loss of a part is a sum over its rows, and the mean over the parts weighs each by its rows.
            var total = new SortedDictionary<int, float[]>();
            int rows = 0;
            foreach (var ids in parts)
            {
                rows += ids.Length;
                foreach (var (line, row) in Gradient(expected.Table, ids))
                {
                    if (!total.TryGetValue(line, out var sum))
                        total[line] = sum = new float[Width];
                    for (int c = 0; c < Width; c++)
                        sum[c] += row[c] * ids.Length;
                }
            }
            foreach (var row in total.Values)
                for (int c = 0; c < Width; c++)
                    row[c] /= rows;
            expected.Update(total, clipTotal: 3);

            for (int i = 0; i < parts.Length; i++)
            {
                float[] before = [.. table.Data!];
                step.Run(Ids(parts[i]), i == parts.Length - 1 ? 1f : 0f);
                if (i < parts.Length - 1)
                    Assert.Equal(Bits(before), Bits(table.Data!));
            }
            Near(expected.Table, table.Data!);
        }
        Assert.Equal(Bits(Line(Table(), 11)), Bits(Line(table.Data!, 11)));
    }

    private static Step InParts(Weight table, Optimizer optimizer)
        => new(x =>
        {
            var loss = Loss(table.Of(Lines, Width), x[0]);
            optimizer.Update(Gradients.Of(loss), clipTotal: 3, apply: x[1], rows: x[0].Shape[0]);
            return [];
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASkippedStep_LeavesTheRowsAndWhatIsRemembered(bool inParts)
    {
        Weight table = Held(Table()), twinTable = Held(Table());
        var (step, run) = Make(table);
        var (_, twin) = Make(twinTable);
        foreach (var run1 in new[] { run, twin })
            run1([1, 4], 1);

        float[] before = [.. table.Data!];
        if (inParts)
        {
            run([2, 4], float.NaN);
            run([1, 3], 1);
        }
        else
            run([1, 3], float.NaN);
        Assert.Equal(1, step.Skipped);
        Assert.Equal(Bits(before), Bits(table.Data!));

        run([1, 4], 1);
        twin([1, 4], 1);
        if (inParts)
        {
            run([2, 2], 1);
            twin([2, 2], 1);
        }
        // The skipped update was not counted and nothing of it stayed, neither in the rows nor in what waited.
        Assert.Equal(Bits(twinTable.Data!), Bits(table.Data!));

        (Step, Action<float[], float>) Make(Weight weight)
        {
            var adam = Adam(rows: true);
            int parts = 0;
            var step = new Step(x =>
            {
                var loss = Sum(Take(weight.Of(Lines, Width), x[0]) * x[1]);
                adam.Update(Gradients.Of(loss), apply: inParts ? x[2] : null);
                return [];
            });
            // In parts, every second run makes the update.
            return (step, (ids, factor) => step.Run(Ids(ids), factor, inParts && ++parts % 2 != 0 ? 1f : 0f));
        }
    }

    [Fact]
    public void Checkpoints_SayWhetherOnlyUsedRowsChange()
    {
        Assert.NotEqual(new Adam(Rate).Description, Adam(rows: true, decay: 0).Description);
        Assert.Equal(new Adam(Rate).Description, Adam(rows: false, decay: 0).Description);
    }

    /// <summary>Stopped between the parts of an update, a fit has rows waiting, and they are in the checkpoint.</summary>
    [Fact]
    public void AStoppedFit_GoesOnToTheSameBits_AlsoInTheMiddleOfParts()
    {
        var data = Made.Reviews(48, seed: 1);
        var options = new NetworkOptions
        {
            Epochs = 3, Seed = 1, BatchSize = 8, BatchParts = 3, ClipTotal = 1,
            Optimizer = () => new Adam(0.01f, decay: 0.1f) { OnlyUsedRows = true }
        };
        var straight = Fits.Reviews(options).Fit(data);

        // Saved after every batch, and stopped after every second one of those.
        var saving = options with { Checkpoints = new(Path.Combine(_root, "run")) { EveryMinutes = 0 } };
        IModel? resumed = null;
        for (int stops = 0; resumed is null; stops++)
        {
            Assert.True(stops < 20, "It does not get on.");
            var learner = Fits.Reviews(saving);
            int saved = 0;
            using var watching = learner.Progress.Subscribe(new Stopper(e =>
            {
                if (e.Checkpoint is not null && ++saved == 2)
                    throw new Stopped();
            }));
            try
            {
                resumed = learner.Fit(data);
            }
            catch (Stopped)
            {
            }
        }

        var expected = ((NetworkParameters)straight.Parameters).Weights;
        var actual = ((NetworkParameters)resumed.Parameters).Weights;
        Assert.All(expected.Keys, name => Assert.Equal(Bits(expected[name]), Bits(actual[name])));
    }

    private sealed class Stopped : Exception;

    private sealed class Stopper(Action<ProgressEvent> watch) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => watch(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}

[CollectionDefinition(nameof(RowsTimeTests), DisableParallelization = true)]
public class RowsTimeCollection;

/// <summary>Times are measured with no other test running.</summary>
[Collection(nameof(RowsTimeTests))]
public class RowsTimeTests
{
    /// <summary>
    /// A step on a table 50 times as large takes about as long. With a whole update it takes some 30 times as long, so
    /// the limit is far from both.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ALargeTable_CostsAStepLittleMore(int parts)
    {
        double small = Milliseconds(20_000), large = Milliseconds(1_000_000);
        Assert.True(large < 3 * small + 1, $"A step takes {small:F2} ms with 20,000 rows and {large:F2} ms with 1,000,000.");

        double Milliseconds(int lines)
        {
            const int width = 16, batch = 512;
            var table = new Weight();
            var adam = new Adam(0.01f, decay: 0.1f) { OnlyUsedRows = true };
            var step = new Step(x =>
            {
                var taken = Take(table.Of(lines, width), x[0]);
                adam.Update(Gradients.Of(Mean(taken * taken)), clipTotal: 1, apply: parts == 1 ? null : x[1], rows: batch);
                return [];
            });
            var random = new Random(1);
            Values[] ids = [.. Enumerable.Range(0, 8).Select(_ => new Values([.. Enumerable.Range(0, batch).Select(_ => (float)random.Next(lines))], batch))];
            int run = 0;
            void Run() => step.Run(ids[run % ids.Length], ++run % parts == 0 ? 1f : 0f);
            for (int i = 0; i < 4 * parts; i++)
                Run();
            var times = new double[15];
            for (int i = 0; i < times.Length; i++)
            {
                var watch = Stopwatch.StartNew();
                for (int part = 0; part < parts; part++)
                    Run();
                times[i] = watch.Elapsed.TotalMilliseconds / parts;
            }
            // The fastest, which other programs on the machine have disturbed least.
            return times.Min();
        }
    }
}
