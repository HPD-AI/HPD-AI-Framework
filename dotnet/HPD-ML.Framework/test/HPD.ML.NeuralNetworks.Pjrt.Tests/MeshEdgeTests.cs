namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// Training on several devices where it is easiest to go wrong: a number that only one device sees, fewer rows than
/// devices, parts computed again around loops and code of your own, weights that two layers share. Cases on 4 devices
/// need them, and are passed over with fewer.
/// </summary>
public sealed class MeshEdgeTests : IDisposable
{
    private readonly PjrtEngine _engine = new() { HostWindow = 0 };
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-edges-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private IEnumerable<int> Several => new[] { 2, 4 }.Where(n => n <= _engine.Devices);

    private static float[] All(params Module[] layers) => [.. layers.SelectMany(l => l.Numbers()).SelectMany(n => n.Stored.Data!)];

    public enum Kept { Split, PiecesInTheComputer }

    private static PlacementMap Place(Module[] layers, int devices, Kept kept, Action<Placing, Direction> split)
    {
        if (devices == 1)
            return Placement.OneDevice;
        if (kept == Kept.Split)
            return Together.Split(devices, layers, split);
        var mesh = Mesh.Over(Devices.First(devices)).Axis(out var all);
        var network = new Together(layers);
        return Placement.For<Together>(mesh, (p, net) =>
        {
            p.Rows(all);
            p.Weights(net).Store(all, Memory.Host);
        }).Of(network);
    }

    /// <summary>
    /// A gradient that is not finite on one device only: a row of the last device, or one column of a weight that the
    /// devices split. The step is skipped on all of them, whether it changes the weights or only adds up.
    /// </summary>
    [Theory]
    [InlineData(Kept.Split, false, false)]
    [InlineData(Kept.Split, false, true)]
    [InlineData(Kept.Split, true, false)]
    [InlineData(Kept.PiecesInTheComputer, false, false)]
    [InlineData(Kept.PiecesInTheComputer, false, true)]
    public void ANumberThatIsNotFiniteOnOneDevice_SkipsTheStepOnAll(Kept kept, bool oneColumn, bool addsUp)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Several)
        {
            float[] Train(bool withBad)
            {
                var (first, second) = (new Dense(4), new Dense(4));
                var adam = new Adam(0.05f);
                var learn = new Step(
                    x =>
                    {
                        var h = second.Forward(Tanh(first.Forward(x[0])));
                        // Where the mask is 0 this root is of 0, and its gradient 0 times infinity: of one column only.
                        var loss = Mean(Sqrt(h * h * x[1] + (1f - x[1]) * 0f));
                        adam.Update(Gradients.Of(loss), apply: addsUp ? x[2] : null, rows: 8);
                        return [loss];
                    },
                    seed: 3,
                    placement: Place([first, second], devices, kept, (p, model) =>
                    {
                        p.Split(first, Shard.Outputs, model);
                        p.Split(second, Shard.Outputs, model);
                    }));
                var random = new Random(1);
                float[] ones = [.. Enumerable.Repeat(1f, 32)];
                void Run(float[] rows, float[] mask, float apply) => learn.Run(new Values(rows, 8, 4), new Values(mask, 8, 4), apply);
                for (int i = 0; i < 4; i++)
                {
                    var rows = Made.Numbers(random, 32);
                    // Between two updates, so that the bad one has nothing else in it.
                    if (withBad && i == 2)
                    {
                        var broken = rows.ToArray();
                        var mask = ones.ToArray();
                        if (oneColumn)
                            for (int row = 0; row < 8; row++)
                                mask[row * 4 + 3] = 0;
                        else
                            broken[^1] = float.NaN;
                        var before = All(first, second);
                        if (addsUp)
                        {
                            // A batch that only adds up, then a good one that would make the update: it is not made.
                            Run(broken, mask, 0f);
                            Run(rows, ones, 1f);
                        }
                        else
                            Run(broken, mask, 1f);
                        Assert.Equal(before, All(first, second));
                        Assert.Equal(1, learn.Skipped);
                    }
                    Run(rows, ones, addsUp ? i % 2 : 1f);
                }
                return All(first, second);
            }

            var good = Train(false);
            Assert.All(good, n => Assert.True(float.IsFinite(n)));
            Assert.Equal(good, Train(true));
        }
    }

    /// <summary>
    /// Batches of 2 and 3 rows, which leave devices with none, through layers that look at a whole batch, at each row
    /// alone and at a table.
    /// </summary>
    [Fact]
    public void FewerRowsThanDevices_GiveTheNumbersOfOneDevice()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);

        float[] Train(PlacementMap placement)
        {
            var words = new Embedding(20, 4);
            var attention = new MultiHeadAttention(2);
            var even = new BatchNorm();
            var drop = new Dropout(0.3f);
            var last = new Dense(1);
            Tensor Network(Tensor ids, Tensor numbers)
            {
                var h = attention.Forward(words.Forward(ids));
                int rows = ids.Shape[0];
                var squares = MaxPool(Reshape(h, rows, 1, 4, 4), 2);
                var most = Max(h, 0);
                return last.Forward(drop.Forward(Concat(1,
                    Reshape(squares, rows, 4), even.Forward(numbers), Reshape(Max(h, 1), rows, 4))) + Sum(most));
            }
            var adam = new Adam(0.02f);
            var learn = new Step(
                x =>
                {
                    var difference = Network(x[0], x[2]) - x[1];
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss), clipTotal: 1f);
                    return [loss];
                },
                seed: 3, placement: placement);
            var random = new Random(4);
            var all = new List<float>();
            foreach (int rows in new[] { 3, 2, 3, 2 })
                all.Add(learn.Run(
                    new Values([.. Enumerable.Range(0, rows * 4).Select(_ => (float)random.Next(20))], rows, 4),
                    new Values(Made.Numbers(random, rows), rows, 1),
                    new Values(Made.Numbers(random, rows * 5), rows, 5))[0]);
            all.AddRange(All(words, attention, even, last));
            return [.. all];
        }

        var one = Train(Placement.OneDevice);
        foreach (int devices in Several)
            Near.Check(one, Train(Together.Rows(devices)), 1e-3f, $"{devices} devices");
    }

    private static readonly TensorOperation Doubles = new(
        "edges_double", "r -> r",
        static (in OperationCall call) =>
        {
            for (int i = 0; i < call.Output.Length; i++)
                call.Output[i] = 2 * call.Input(0)[i];
        },
        (_, _, gradient) => [gradient * 2f]);

    private sealed class Looping : Module
    {
        private readonly Dense inner = new(6);

        public override void Describe(ModuleParts parts) => parts.Add("inner", inner);

        protected override Tensor Compute(Tensor x)
            => While([x, 0f], s => s[1] < 3f, s => [Tanh(inner.Forward(s[0])), s[1] + 1f], max: 4)[0];
    }

    private sealed class Own : Module
    {
        private readonly Dense inner = new(6);

        public override void Describe(ModuleParts parts) => parts.Add("inner", inner);

        protected override Tensor Compute(Tensor x)
        {
            var y = inner.Forward(x);
            var doubled = Reshape(Doubles.Apply(Reshape(y, -1)), y.Shape[0], 6);
            return WithGradient(Tanh(doubled), doubled, g => g * 0.5f) + doubled * 0.1f;
        }
    }

    private sealed class Averaging : Module
    {
        private readonly BatchNorm even = new();
        private readonly Dense inner = new(6);
        private readonly Dropout drop = new(0.2f);

        public override void Describe(ModuleParts parts)
        {
            parts.Add("even", even);
            parts.Add("inner", inner);
            parts.Add("drop", drop);
        }

        protected override Tensor Compute(Tensor x) => drop.Forward(inner.Forward(even.Forward(x)));
    }

    private sealed class Plainly : Module
    {
        private readonly Dense inner = new(6);

        public override void Describe(ModuleParts parts) => parts.Add("inner", inner);

        protected override Tensor Compute(Tensor x) => Tanh(inner.Forward(x));
    }

    /// <summary>
    /// Parts computed again around a loop, code and a gradient of your own, BatchNorm and its running averages, one part
    /// used twice, and two parts in turn; with gradients added up and 16 bits. The numbers are the same.
    /// </summary>
    [Theory]
    [InlineData(Precision.Float32)]
    [InlineData(Precision.Float16)]
    public void ComputingPartsAgain_ChangesNoNumber(Precision precision)
    {
        if (PjrtTests.Missing() is not null || !PjrtTests.OnCpu())
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Several.Prepend(1).Where(n => n <= 2))
        {
            float[] Train(bool again)
            {
                var (loop, own, average, plain) = (new Looping(), new Own(), new Averaging(), new Plainly());
                Module[] parts = [loop, own, average, plain];
                var network = new Together(parts);
                var mesh = Mesh.Over(Devices.First(devices)).Axis(out var data);
                var placement = Placement.For<Together>(mesh, (p, _) =>
                {
                    p.Rows(data);
                    if (again)
                        foreach (var part in parts)
                            p.Recompute(part);
                }).Of(network);
                var adam = new Adam(0.02f);
                var learn = new Step(
                    x =>
                    {
                        var a = plain.Forward(x[0]);
                        var b = own.Forward(loop.Forward(a));
                        var c = average.Forward(plain.Forward(b) + a);
                        var difference = own.Forward(c) - x[1];
                        var loss = Mean(difference * difference);
                        adam.Update(Gradients.Of(loss), apply: x[2], rows: 8);
                        return [loss];
                    },
                    seed: 3, placement: placement, precision: precision);
                var random = new Random(4);
                var all = new List<float>();
                for (int run = 0; run < 4; run++)
                    all.Add(learn.Run(new Values(Made.Numbers(random, 48), 8, 6), new Values(Made.Numbers(random, 48), 8, 6), run % 2)[0]);
                all.AddRange(All(parts));
                return [.. all];
            }

            var kept = Train(false);
            Assert.All(kept, n => Assert.True(float.IsFinite(n)));
            // Not to the bit: XLA joins what it computes differently, which moves the last bit of some numbers.
            Near.Check(kept, Train(true), 1e-6f, $"{devices} devices");
        }
    }

    private sealed class Looks(Weight table) : Module
    {
        private readonly Weight shared = table;

        public override void Describe(ModuleParts parts) => parts.Add("shared", shared);

        protected override Tensor Compute(Tensor x) => MatMulTransposed(x, shared.Of(11, 6));
    }

    private sealed class Reads : Module
    {
        public readonly Weight Table = new() { LookedUp = true };

        public override void Describe(ModuleParts parts) => parts.Add("table", Table);

        protected override Tensor Compute(Tensor ids) => Take(Table.Of(11, 6), ids);
    }

    /// <summary>
    /// A table that two layers use, placed by a line for the second: in pieces, which the devices cannot share evenly,
    /// and in the computer's memory.
    /// </summary>
    [Fact]
    public void ASharedWeight_IsPlacedByItsSecondLayer()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        float[] one = [];
        foreach (int devices in Several.Prepend(1))
        {
            var reads = new Reads();
            var looks = new Looks(reads.Table);
            var network = new Together(reads, looks);
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var all);
            var placement = devices == 1
                ? Placement.OneDevice
                : Placement.For<Together>(mesh, (p, _) =>
                {
                    p.Rows(all);
                    p.Weights(looks).Store(all, Memory.Host);
                }).Of(network);
            var adam = new Adam(0.05f);
            var learn = new Step(
                x =>
                {
                    var scores = looks.Forward(reads.Forward(x[0]));
                    var loss = Mean(Losses.Classes(scores, x[1]));
                    adam.Update(Gradients.Of(loss));
                    return [loss];
                },
                seed: 3, placement: placement);
            var ids = new Values([1, 2, 3, 4, 5, 6, 7, 8], 8);
            var next = new Values([2, 3, 4, 5, 6, 7, 8, 9], 8); // the number of the next word of each row
            if (devices > 1)
            {
                var report = learn.Report(ids, next);
                Assert.True(report.Stretches > 1, report.ToString());
                var table = report.Numbers.First(n => n.Shape.SequenceEqual([11, 6]));
                Assert.NotEqual(table.Shape, table.Kept);
            }
            float[] given = [.. Enumerable.Range(0, 4).Select(_ => (float)learn.Run(ids, next)[0]), .. All(reads)];
            if (devices == 1)
                one = given;
            else
                Near.Check(one, given, 1e-4f, $"{devices} devices");
        }
    }

    /// <summary>
    /// Two updates of the same weights in one step, a weight in pieces added to one that is split, and random numbers of
    /// a weight's own shape: all give the numbers of one device.
    /// </summary>
    [Fact]
    public void TwoUpdatesInOneStep_AndRandomNumbersOfAWeightsShape_GiveTheNumbersOfOneDevice()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);

        float[] Train(int devices)
        {
            var (a, b) = (new Dense(5), new Dense(5));
            var network = new Together(a, b);
            var mesh = Mesh.Over(Devices.First(devices)).Axes(devices == 4 ? 2 : 1, devices == 4 ? 2 : devices, out var data, out var model);
            var placement = devices == 1
                ? Placement.OneDevice
                : Placement.For<Together>(mesh, (p, _) =>
                {
                    if (devices == 4)
                        p.Rows(data);
                    p.Weights(a).Store(model, Memory.Host);
                    p.Split(b, Shard.Outputs, model);
                }).Of(network);
            var adam = new Adam(0.05f);
            var learn = new Step(
                x =>
                {
                    var noise = Random([5]) * 0.1f;
                    var h = a.Forward(x[0]) + b.Forward(x[0]) + noise;
                    var loss = Mean((h - 1f) * (h - 1f));
                    adam.Update(Gradients.Of(loss));
                    adam.Update(Gradients.Of(Mean(h * h) * 0.1f));
                    return [loss, noise];
                },
                seed: 3, placement: placement);
            var random = new Random(4);
            var all = new List<float>();
            for (int run = 0; run < 4; run++)
                foreach (var output in learn.Run(new Values(Made.Numbers(random, 32), 8, 4)))
                    all.AddRange(output.Data);
            all.AddRange(All(a, b));
            return [.. all];
        }

        var one = Train(1);
        foreach (int devices in Several)
            Near.Check(one, Train(devices), 1e-4f, $"{devices} devices");
    }

    /// <summary>Each device that holds a whole weight holds the same numbers, to the bit.</summary>
    [Fact]
    public void AfterUpdates_TheCopiesOfAWeight_AreTheSameOnEveryDevice()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Several)
        {
            var (words, dense) = (new Embedding(12, 4), new Dense(3));
            var adam = new Adam(0.1f) { OnlyUsedRows = true };
            var learn = new Step(
                x =>
                {
                    var difference = dense.Forward(Reshape(words.Forward(x[0]), 8, 8)) - 1f;
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss));
                    return [loss];
                },
                seed: 3, placement: Together.Rows(devices));
            for (int run = 0; run < 6; run++)
                learn.Run(new Values([.. Enumerable.Range(run, 16).Select(i => (float)(i * 5 % 12))], 8, 2));
            foreach (var number in words.Numbers().Concat(dense.Numbers()))
            {
                var held = (PjrtHeld)number.Stored.Value!;
                var buffers = (nint[])typeof(PjrtHeld).GetField("_buffers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(held)!;
                var copies = buffers.Where(buffer => buffer != 0).Select(buffer =>
                {
                    var numbers = new float[number.Stored.Data!.Length];
                    PjrtLibrary.Load().Read<float>(buffer, numbers);
                    return numbers.Select(BitConverter.SingleToInt32Bits).ToArray();
                }).ToArray();
                Assert.Equal(devices, copies.Length);
                Assert.All(copies, copy => Assert.Equal(copies[0], copy));
            }
        }
    }

    /// <summary>New numbers for weights that are split, and for weights in pieces in the computer's memory, between two runs.</summary>
    [Theory]
    [InlineData(Kept.Split)]
    [InlineData(Kept.PiecesInTheComputer)]
    public void WeightsLoadedBetweenRuns_AreTheOnesThatTheNextRunUses(Kept kept)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Several)
        {
            var (first, second) = (new Dense(4), new Dense(2));
            var x = new Values(Made.Numbers(new Random(1), 32), 8, 4);
            var step = new Step(
                t => [second.Forward(Tanh(first.Forward(t[0])))], training: false,
                placement: Place([first, second], devices, kept, (p, model) =>
                {
                    p.Split(first, Shard.Outputs, model);
                    p.Split(second, Shard.Inputs, model);
                }));
            var alone = new Step(t => [second.Forward(Tanh(first.Forward(t[0])))], training: false);
            Near.Check(alone.Run(x)[0].Data, step.Run(x)[0].Data, 1e-5f, "as made");
            var random = new Random(9);
            foreach (var number in first.Numbers().Concat(second.Numbers()))
                number.Stored.Load(number.Name, number.Stored.Leaf!.Sizes, Made.Numbers(random, number.Stored.Data!.Length));
            var after = step.Run(x)[0].Data;
            Near.Check(alone.Run(x)[0].Data, after, 1e-5f, $"{devices} devices, loaded");
        }
    }

    private sealed class Killed : Exception;

    private sealed class Watching(Action<ProgressEvent> saw) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => saw(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    private sealed class WordsAndSum : Module
    {
        private readonly Embedding words = new(12, 4);
        private readonly Dense last = new(1);

        public override void Describe(ModuleParts parts)
        {
            parts.Add("words", words);
            parts.Add("last", last);
        }

        protected override Tensor Compute(Tensor x) => last.Forward(Reshape(words.Forward(x), x.Shape[0], 8));
    }

    /// <summary>
    /// A fit that adds up three batches for each update, with rows of a table waiting, stopped in the middle of one on as
    /// many devices as there are, and gone on with on fewer and in another placement.
    /// </summary>
    [Fact]
    public void GradientsAddedUp_GoOnFromACheckpoint_OnOtherDevices()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        var random = new Random(1);
        float[][] features = [.. Enumerable.Range(0, 28).Select(_ => new float[] { random.Next(12), random.Next(12) })];
        var rows = new InMemoryDataHandle(
            new Schema([new Column("Features", FieldType.Vector<float>(2)), new Column("Amount", FieldType.Scalar<float>())], default),
            new Dictionary<string, Array> { ["Features"] = features, ["Amount"] = features.Select(f => (f[0] - f[1]) / 12).ToArray() });
        int most = Several.LastOrDefault(1);

        ILearner Learner(PlacementMap placement, string? folder) => ILearner.NeuralNetwork(
            "Amount", () => new WordsAndSum(),
            options: new()
            {
                Seed = 4,
                Checkpoints = folder is null ? null : new(Path.Combine(_folder, folder)) { EveryMinutes = 0 }
            },
            train: (network, data) =>
            {
                var adam = new Adam(0.05f) { OnlyUsedRows = true };
                var learn = new Step(
                    x =>
                    {
                        adam.Update(Gradients.Of(Losses.Amount(network.Forward(x[0]), x[1])), apply: x[2], rows: 4);
                        return [];
                    },
                    seed: 4, placement: placement);
                foreach (var epoch in data.Epochs(6))
                    foreach (var (batch, i) in epoch.Batches(4).Select((b, i) => (b, epoch.Number * 7 + i)))
                        learn.Run(batch["Features"], batch.Target, i % 3 == 2 ? 1f : 0f);
            });
        PlacementMap On(int devices) => devices == 1 ? Placement.OneDevice : Together.Rows(devices);
        float[] Weights(IModel model) => [.. ((NetworkParameters)model.Parameters).Weights.OrderBy(w => w.Key).SelectMany(w => w.Value)];

        var straight = Weights(Learner(Placement.OneDevice, null).Fit(rows));
        foreach (int then in new[] { 1, 2 }.Where(n => n <= _engine.Devices))
        foreach (int stop in new[] { 1, 2, 5 })
        {
            string folder = $"{then} {stop}";
            var stopped = Learner(On(most), folder);
            int saves = 0;
            using (stopped.Progress.Subscribe(new Watching(e =>
                   {
                       if (e.Checkpoint is not null && ++saves == stop)
                           throw new Killed();
                   })))
                Assert.Throws<Killed>(() => stopped.Fit(rows));
            var resumed = Weights(Learner(On(then), folder).Fit(rows));
            Near.Check(straight, resumed, 1e-4f, $"stopped at {stop} on {most}, gone on with on {then}");
        }
    }

    /// <summary>A row that reads a line that is not there, seen by one device: the caches, which were written in place, are empty.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedStepWithCachesOnAMesh_LeavesThemEmpty(bool heads)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Several)
        {
            var words = new Embedding(12, 4);
            var attention = new MultiHeadAttention(2, causal: true, remember: 8);
            var network = new Together(words, attention);
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var all);
            var placement = Placement.For<Together>(mesh, (p, _) =>
            {
                if (heads)
                    p.Split(attention, Shard.Heads, all);
                else
                    p.Rows(all);
            }).Of(network);
            // The words are computed in the program, so that only a device that has the row sees one that is not there.
            Func<Tensor[], Tensor[]> body = t => [attention.Forward(words.Forward(t[0] + 0f))];
            if (heads && devices > 2)
                continue; // the attention has 2 heads
            var step = new Step(body, training: false, placement: placement);
            Values Ids(params float[] ids) => new(ids, 4, ids.Length / 4);
            var fresh = new Step(body, training: false).Run(Ids(1, 2, 3, 4, 5, 6, 7, 8))[0].Data;

            step.Run(Ids(1, 2, 3, 4));
            Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(Ids(1, 2, 3, 99)));
            Assert.All(step.CacheValues, c => Assert.All(c.Read(keep: true).Floats(), n => Assert.Equal(0f, n)));
            Near.Check(fresh, step.Run(Ids(1, 2, 3, 4, 5, 6, 7, 8))[0].Data, 1e-5f, $"{devices} devices");
        }
    }
}

/// <summary>Memory of the devices, which all tests of one process share the count of: these run alone.</summary>
[CollectionDefinition(nameof(MeasuredAlone), DisableParallelization = true)]
public sealed class MeasuredAlone;

[Collection(nameof(MeasuredAlone))]
public sealed class MeshMemoryTests
{
    private readonly PjrtEngine _engine = new() { HostWindow = 0 };

    public enum Kept { Devices, PiecesInTheComputer, AddedUp }

    private (Step Step, Action<int> Run) Training(int devices, Kept kept, bool usedRows = true, bool keepOnFailure = false)
    {
        var (words, dense) = (new Embedding(30, 8), new Dense(3));
        var network = new Together(words, dense);
        var mesh = Mesh.Over(Devices.First(devices)).Axis(out var all);
        var placement = Placement.For<Together>(mesh, (p, net) =>
        {
            p.Rows(all);
            if (kept == Kept.PiecesInTheComputer)
                p.Weights(net).Store(all, Memory.Host);
        }).Of(network);
        var adam = new Adam(0.05f) { OnlyUsedRows = usedRows };
        var step = new Step(
            x =>
            {
                var difference = dense.Forward(Reshape(words.Forward(x[0]), 8, 16)) - 1f;
                var loss = Mean(difference * difference);
                adam.Update(Gradients.Of(loss), apply: kept == Kept.AddedUp ? x[1] : null, rows: 8);
                return [loss];
            },
            seed: 3, placement: placement, keepOnFailure: keepOnFailure);
        return (step, run => step.Run(new Values([.. Enumerable.Range(run, 16).Select(i => (float)(i * 7 % 30))], 8, 2), run % 2));
    }

    [Theory]
    [InlineData(Kept.Devices)]
    [InlineData(Kept.PiecesInTheComputer)]
    [InlineData(Kept.AddedUp)]
    public void MemoryDoesNotGrow_OverSteps_NorByAStepThatFails(Kept kept)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in new[] { 1, 2, 4 }.Where(n => n <= _engine.Devices))
        {
            var (meter, stop) = _engine.Measure();
            using (stop)
            {
                var (step, run) = Training(devices, kept, keepOnFailure: true);
                for (int i = 0; i < 6; i++)
                    run(i);
                // The rows that wait grow by the eights, and are gone after each update; runs alike are compared.
                long early = meter.Live;
                for (int i = 6; i < 40; i++)
                    run(i);
                Assert.Equal(early, meter.Live);

                _engine.Before = now =>
                {
                    if (now == "rows")
                        throw new PjrtException("Says the test.");
                };
                for (int i = 40; i < 52; i += 1)
                    if (kept != Kept.AddedUp || i % 2 == 1)
                        Assert.Throws<PjrtException>(() => run(i));
                _engine.Before = null;
                for (int i = 52; i < 58; i++)
                    run(i);
                Assert.InRange(meter.Live, 1, early);
                GC.KeepAlive(step);
            }
        }
    }

    /// <summary>A step made as it is by default: what a run that failed on a device had, and gave up, is freed.</summary>
    [Fact]
    public void MemoryDoesNotGrow_ByRunsThatLoseTheWeights_AndLoadThemAgain()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in new[] { 1, 2, 4 }.Where(n => n <= _engine.Devices))
        {
            var (words, dense) = (new Embedding(30, 8), new Dense(3));
            var network = new Together(words, dense);
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var all);
            var placement = Placement.For<Together>(mesh, (p, _) => p.Rows(all)).Of(network);
            var adam = new Adam(0.05f);
            var (meter, stop) = _engine.Measure();
            using (stop)
            {
                var step = new Step(x =>
                {
                    var difference = dense.Forward(Reshape(words.Forward(x[0]), 8, 16)) - 1f;
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss));
                    return [loss];
                }, seed: 3, placement: placement);
                var state = new TrainingState(network) { Optimizers = [adam], Steps = [step] };
                var ids = new Values([.. Enumerable.Range(0, 16).Select(i => (float)(i * 7 % 30))], 8, 2);
                string path = Path.GetTempFileName();
                try
                {
                    step.Run(ids);
                    state.Save(path);
                    long early = 0;
                    for (int i = 0; i < 6; i++)
                    {
                        _engine.Before = now =>
                        {
                            if (now == "run")
                                throw new PjrtException("Says the test.");
                        };
                        Assert.Throws<PjrtException>(() => step.Run(ids));
                        _engine.Before = null;
                        state.Load(path);
                        step.Run(ids);
                        if (i == 1)
                            early = meter.Live;
                    }
                    Assert.InRange(meter.Live, 1, early);
                }
                finally
                {
                    File.Delete(path);
                }
            }
        }
    }

    /// <summary>
    /// Two generators of one network on different placements, again and again and at once: the shared weights are cut
    /// anew each time, and what was let go of while others ran is freed once none runs.
    /// </summary>
    [Fact]
    public void RunsThatOverlap_LeaveNoBuffersBehind()
    {
        if (PjrtTests.Missing() is not null || _engine.Devices < 2)
            return;
        using var used = Engine.Use(_engine);
        var (meter, stop) = _engine.Measure();
        using (stop)
        {
            var network = new Gpt2(20, 16, 8, 1, 2);
            var options = new GenerationOptions { MaxNewTokens = 4 };
            var mesh = Mesh.Over(Devices.First(2)).Axis(out var all);
            var split = Placement.For<Gpt2>(mesh, (p, net) => p.Split(net.Blocks[0].Attention, Shard.Heads, all)).Of(network);
            Generator[] generators = [new(network, options), new(network, options, placement: split)];
            long Settled()
            {
                for (int i = 0; i < 4; i++)
                    generators[i % 2].Complete([1, 2]);
                // A generator that runs while it runs makes a second step, with caches of its own, and keeps one of the
                // two: what the other held goes when the garbage is collected.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return meter.Live;
            }
            void AtOnce() => Parallel.For(0, 40, i =>
            {
                using var here = Engine.Use(_engine);
                generators[i % 2].Complete([1, 2]);
            });
            AtOnce();
            long once = Settled();
            for (int round = 0; round < 3; round++)
                AtOnce();
            // Which of the two steps was kept may differ, but what is there does not grow with the runs.
            Assert.InRange(Settled(), 1, once + once / 4);
        }
    }

    /// <summary>
    /// What the report says a run takes at most is not less than what the buffers take. Without rows written alone: a
    /// buffer that a program writes into is counted until it is let go of, beside the one that came out of it.
    /// </summary>
    [Theory]
    [InlineData(Kept.Devices)]
    [InlineData(Kept.PiecesInTheComputer)]
    [InlineData(Kept.AddedUp)]
    public void TheBuffersOfAStep_TakeNoMoreThanItsReportSays(Kept kept)
    {
        // A graphics card rounds its buffers up, which the report does not.
        if (PjrtTests.Missing() is not null || !PjrtTests.OnCpu())
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in new[] { 1, 2, 4 }.Where(n => n <= _engine.Devices))
        {
            var (meter, stop) = _engine.Measure();
            using (stop)
            {
                var (step, run) = Training(devices, kept, usedRows: false);
                var report = step.Report(new Values(new float[16], 8, 2), 0f);
                for (int i = 0; i < 6; i++)
                    run(i);
                // The buffers of all devices are counted together, and the report says what one holds.
                Assert.InRange(meter.Most, 1, report.PeakBytes * devices);
                GC.KeepAlive(step);
            }
        }
    }
}
