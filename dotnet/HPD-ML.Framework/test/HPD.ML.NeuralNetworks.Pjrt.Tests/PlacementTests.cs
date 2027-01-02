namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// Weights that are kept in pieces on the devices and computed with whole, or kept in the computer's memory: the numbers
/// are those of one device.
/// </summary>
public sealed class PlacementTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-placement-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static int[] Counts(IEngine engine) => [.. new[] { 2, 4 }.Where(n => n <= engine.Devices)];

    /// <summary>An optimizer of a user's own, which remembers one value.</summary>
    private sealed class Momentum() : Optimizer(0.05f)
    {
        protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        {
            var direction = memory["direction"] = memory["direction"] * 0.9f + gradient;
            return weight - direction * 0.05f;
        }
    }

    /// <summary>Every weight of these layers cut into pieces, or not, and kept in this memory.</summary>
    private static void InPieces(Placing p, Memory memory, bool pieces, Module[] layers, params Direction[] along)
    {
        foreach (var layer in layers.Where(l => l.Numbers().Any(n => n.Stored is Weight)))
            if (pieces)
                foreach (var direction in along)
                    p.Weights(layer).Store(direction, memory);
            else
                p.Weights(layer).Store(memory);
    }

    [Theory]
    // Pieces on the device, pieces in the computer's memory, and whole there.
    [InlineData("adam", false, false, true, false, false)]
    [InlineData("adam", true, false, true, false, false)]
    [InlineData("muon", false, false, true, false, false)]
    [InlineData("muon", true, false, true, true, false)]
    [InlineData("own", false, false, true, false, false)]
    [InlineData("own", true, false, true, true, false)]
    [InlineData("adam", true, false, false, true, false)]
    [InlineData("adam", false, false, false, true, false)]
    // Rows of a table written alone, its pieces cut by columns.
    [InlineData("adam", false, true, true, false, false)]
    [InlineData("adam", true, true, true, true, false)]
    // Split for computing too: the rows are shared one way, and the weights the other.
    [InlineData("adam", false, false, true, false, true)]
    [InlineData("muon", true, false, true, true, true)]
    [InlineData("sgd", false, true, true, false, false)]
    [InlineData("sgd", true, false, true, true, true)]
    public void Training_GivesTheNumbersOfOneDevice(string optimizer, bool inParts, bool usedRows, bool pieces, bool host, bool split)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine { HostWindow = 0 };
        using var used = Engine.Use(engine);

        (float[] Losses, float[] After) Train(int devices)
        {
            var words = new Embedding(20, 6);
            var dense = new Dense(10);
            var even = new BatchNorm();
            var drop = new Dropout(0.3f);
            var last = new Dense(3);
            Tensor Network(Tensor ids, Tensor numbers)
                => last.Forward(drop.Forward(Relu(dense.Forward(Reshape(words.Forward(ids), ids.Shape[0], 18)) + even.Forward(numbers))));
            Optimizer made = optimizer switch
            {
                "muon" => new Muon(0.02f) { OnlyUsedRows = usedRows },
                "own" => new Momentum { OnlyUsedRows = usedRows },
                "sgd" => new Sgd(0.05f, momentum: 0.9f, decay: 0.1f, nesterov: true) { OnlyUsedRows = usedRows },
                _ => new Adam(0.02f, decay: 0.1f) { OnlyUsedRows = usedRows }
            };
            // One device keeps them as they are: that is what the others are compared with.
            PlacementMap on = Placement.OneDevice;
            if (devices > 1)
            {
                // Split for computing too: of 4 devices 2 then share the rows and 2 the weights.
                int sharing = !split ? devices : devices == 4 ? 2 : 1;
                var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
                Module[] layers = [words, dense, even, last];
                on = Placement.For<Together>(mesh, (p, _) =>
                {
                    p.Rows(data);
                    if (split)
                    {
                        p.Split(words, Shard.Outputs, model);
                        p.Split(dense, Shard.Outputs, model);
                        p.Split(last, Shard.Inputs, model);
                    }
                    InPieces(p, host ? Memory.Host : Memory.Device, pieces, layers, split ? [data, model] : [data]);
                }).Of(new Together(layers));
            }
            var learn = new Step(
                x =>
                {
                    var difference = Network(x[0], x[3]) - x[1];
                    var loss = Mean(difference * difference);
                    made.Update(Gradients.Of(loss), clipTotal: 0.5f, apply: inParts ? x[2] : null, rows: x[1].Shape[0]);
                    return [loss];
                },
                seed: 3, placement: on);
            var look = new Step(x => [Network(x[0], x[1])], training: false, placement: on);
            var random = new Random(4);
            var losses = new List<float>();
            for (int run = 0; run < 8; run++)
            {
                int rows = run % 4 == 3 ? 6 : 8;
                var ids = new Values([.. Enumerable.Range(0, rows * 3).Select(_ => (float)random.Next(20))], rows, 3);
                var target = new Values(Made.Numbers(random, rows * 3), rows, 3);
                var numbers = new Values(Made.Numbers(random, rows * 10), rows, 10);
                // The weights change at every third run, or at every run.
                losses.Add(learn.Run(ids, target, run % 3 == 2 ? 1f : 0f, numbers)[0]);
            }
            var asked = new Values([.. Enumerable.Range(0, 24).Select(i => (float)(i % 20))], 8, 3);
            float[] outputs = look.Run(asked, new Values(Made.Numbers(random, 80), 8, 10))[0].Data;
            float[] weights = [.. new Module[] { words, dense, even, last }.SelectMany(l => l.Numbers()).SelectMany(n => n.Stored.Data!)];

            // Each device keeps its piece only, where it was asked to.
            if (devices > 1)
                foreach (var (_, stored) in dense.Numbers())
                {
                    var held = (PjrtHeld)stored.Value!;
                    Assert.Equal(host ? Memory.Host : Memory.Device, held.Memory);
                    if (pieces)
                        Assert.All(held.Kept.Take(devices), kept => Assert.InRange(kept, 0, (held.Length + 1) / 2 + 9));
                    if (pieces && held.Length >= 100)
                        Assert.Equal(held.Length / devices, held.Kept.Take(devices).Max(), tolerance: 20);
                }
            return ([.. losses], [.. outputs, .. weights]);
        }

        var one = Train(1);
        Assert.NotEqual(one.Losses[0], one.Losses[^1]);
        foreach (int devices in Counts(engine))
        {
            var several = Train(devices);
            Near.Check(one.Losses, several.Losses, 1e-4f, $"{devices} devices, losses");
            Near.Check(one.After, several.After, 1e-3f, $"{devices} devices, after training");
        }
    }

    [Fact]
    public void ThePlan_PutsTogetherBeforeUse_CutsTheGradient_AndUpdatesThePiece()
    {
        Tensor x = new(Op.Input, [8, 5]), w = new(Op.Weight, [5, 12]);
        var loss = Sum(MatMul(x, w));
        var gradient = Gradients.Core(loss, [w])[w];
        var graph = new Graph([x], [loss], [w], [new(0, w - gradient * 0.1f)]) { Summed = [new(gradient, 0)] };
        var mesh = new Mesh(4, 1);
        var (plan, _, weights) = Planner.Plan(graph, mesh, [Role.Rows], [new Home(Pieces: [new(0, 0)]).On(w, mesh, used: true)]);

        // 5 lines among 4 devices: 2 places on each.
        Assert.Equal([2, 12], plan.Weights[0].Sizes);
        Assert.Equal([2, 12], plan.Updates[0].Value.Sizes);
        Assert.Equal("0|2|3|4|5", weights[0][Mesh.Data].Cut!.ToString());
        var moves = plan.Steps.Where(s => s.Op == Op.Move).Select(s => (s.Moving!.From[0].Holds, s.Moving.To[0].Holds, Weight: s.Inputs[0].Op == Op.Weight)).ToList();
        // The weight is put together once, for the product and for nothing else.
        Assert.Single(moves, m => m is (Holds.Split, Holds.Whole, true));
        // Its gradient is added up and cut in one move.
        Assert.Single(moves, m => m is (Holds.Partial, Holds.Split, false));
        Assert.DoesNotContain(plan.Steps, s => s.Op == Op.Move && s.Moving!.Sizes.SequenceEqual([5, 12])
                                               && s.Moving.From[Mesh.Data] == Entry.Partial && s.Moving.To.IsWhole);
    }

    /// <summary>Two batches added up into one update, on a mesh: the weights, and the sum that waits for the second one.</summary>
    private static Graph AddingUp()
    {
        Tensor x = new(Op.Input, [8, 5]), now = new(Op.Input, []), w = new(Op.Weight, [5, 3]), so = new(Op.Weight, [5, 3]);
        var sum = so + Gradients.Core(Sum(MatMul(x, w)), [w])[w] * 8f;
        var total = sum / (Tensor)16f;
        return new Graph([x, now], [], [w, so], [new(0, Where(now, w - total, w)), new(1, Where(now, 0f, sum))])
        {
            Summed = [new(total, 0)]
        };
    }

    /// <summary>
    /// A file holds one number for each that is kept, so nothing is kept as parts of a sum: a run that went on from the
    /// file would add up in another order than the one that did not stop, and get other last bits.
    /// </summary>
    [Fact]
    public void ThePlan_AddsUpAGradientBeforeItIsKept()
    {
        var mesh = new Mesh(4, 1);
        var graph = AddingUp();
        var home = Home.Whole.On(graph.Weights[1], mesh, used: false);
        var (plan, _, weights) = Planner.Plan(graph, mesh, [Role.Rows, Role.Same], [Layout.Whole(mesh), home]);

        Assert.True(weights[1].IsWhole);
        var move = Assert.Single(plan.Steps, s => s.Op == Op.Move && s.Moving!.From[0].Holds == Holds.Partial);
        Assert.Equal(Holds.Whole, move.Moving!.To[0].Holds);
        // Added up before it joins what waits, and for every batch.
        Assert.Contains(plan.Steps, s => s.Op == Op.Add && s.Inputs.Contains(plan.Weights[1]));
        Assert.Single(move.Inputs);
    }

    [PjrtFact]
    public void AStepThatAddsUp_IsKept_AndWorksWhenItIsReadBack()
    {
        if (new PjrtEngine().Devices < 2)
            return;
        float[] numbers = Made.Numbers(new Random(1), 40);
        var expected = Enumerable.Range(0, 15).Select(i => -Enumerable.Range(0, 8).Sum(row => numbers[row * 5 + i / 3])).ToArray();
        var mesh = new Mesh(2, 1);
        int kept = 0;
        for (int start = 0; start < 2; start++)
        {
            var engine = new PjrtEngine(cache: new ProgramCache(_folder));
            var graph = AddingUp();
            var plan = Plan.On(graph, mesh, [Role.Rows, Role.Same],
                [Layout.Whole(mesh), Home.Whole.On(graph.Weights[1], mesh, used: false)]);
            var program = engine.Compile(plan).Prepare(Weights.None);
            var held = program.Hold();
            for (int i = 0; i < 2; i++)
            {
                held[i] = engine.Hold(ElementType.Float32, 15);
                held[i]!.Write(StoredWeight.Of(new float[15]));
            }
            program.Run([numbers, [0f]], held);
            program.Run([numbers, [1f]], held);

            // Half of the two batches added up, which is the sum of each column of the rows, taken off a weight that was zero.
            Near.Check(expected, held[0]!.Read(keep: true).Floats(), 1e-5f, "weights");
            if (start == 0)
                Assert.NotEqual(0, kept = Directory.GetFiles(_folder).Length);
            Assert.Equal(kept, Directory.GetFiles(_folder).Length);
        }
    }

    /// <summary>
    /// A step in three programs: the first layer forward on two devices, the rest on two others, or on one, and the
    /// first layer backward on the first two again, with numbers that go from one group to the other and back.
    /// </summary>
    [Theory]
    [InlineData(new[] { 2, 3 }, false)]
    [InlineData(new[] { 2, 3 }, true)]
    [InlineData(new[] { 3 }, false)]
    public void TwoGroupsOfDevices_HandNumbersToEachOther(int[] second, bool hostAndPieces)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine(cache: new ProgramCache(_folder)) { HostWindow = 0 };
        if (engine.Devices < 4)
            return;
        int[] first = [0, 1];

        // What it computes, as one device would.
        Tensor x = new(Op.Input, [8, 5]), y = new(Op.Input, [8, 3]), w1 = new(Op.Weight, [5, 6]), w2 = new(Op.Weight, [6, 3]);
        var middle = MatMul(x, w1);
        var difference = MatMul(Relu(middle), w2) - y;
        var loss = Sum(difference * difference) * (1f / 8);
        var gradients = Gradients.Core(loss, [w1, w2]);
        var whole = new Graph(
            [x, y], [loss, Sum(middle)], [w1, w2], [new(0, w1 - gradients[w1] * 0.05f), new(1, w2 - gradients[w2] * 0.05f)]);

        // The first layer forward.
        Tensor ax = new(Op.Input, [8, 5]), aw = new(Op.Weight, [5, 6]);
        var forward = new Graph([ax], [MatMul(ax, aw)], [aw]);
        // The rest, forward and backward, which also gives the gradient of what it got.
        Tensor bh = new(Op.Input, [8, 6]), by = new(Op.Input, [8, 3]), bw = new(Op.Weight, [6, 3]);
        var off = MatMul(Relu(bh), bw) - by;
        var bloss = Sum(off * off) * (1f / 8);
        var back = Gradients.Core(bloss, [bw, bh]);
        var rest = new Graph([bh, by], [bloss, back[bh]], [bw], [new(0, bw - back[bw] * 0.05f)]);
        // The first layer backward, on the group that did it forward.
        Tensor cx = new(Op.Input, [8, 5]), cg = new(Op.Input, [8, 6]), ch = new(Op.Input, [8, 6]), cw = new(Op.Weight, [5, 6]);
        var own = Gradients.Core(Sum(MatMul(cx, cw) * cg), [cw])[cw];
        var backward = new Graph([cx, cg, ch], [Sum(ch)], [cw], [new(0, cw - own * 0.05f)]);

        var mesh = new Mesh(first.Length, 1);
        var other = new Mesh(second.Length, 1);
        Placed[]? Kept(Tensor weight) => hostAndPieces ? [new Home(Pieces: [new(0, 0)], Memory: Memory.Host).On(weight, mesh, used: true)] : null;
        Role[] rows = [Role.Rows];
        var plan = new Plan(
            whole,
            new(forward, first, mesh, rows, Kept(aw), [new(Source.Step, 0)], [0], [-1]),
            new(rest, second, other, [Role.Same, Role.Rows], null, [new(0, 0), new(Source.Step, 1)], [1], [0, -1]),
            new(backward, first, mesh, [Role.Rows, Role.Same, Role.Same], Kept(cw),
                [new(Source.Step, 0), new(1, 1), new(0, 0)], [0], [1]));

        float[][] numbers = [Made.Numbers(new Random(1), 40), Made.Numbers(new Random(2), 24)];

        (float[] Given, float[] Weights) Run(IPrepared program)
        {
            var held = program.Hold();
            foreach (int i in new[] { 0, 1 })
            {
                held[i] = engine.Hold(ElementType.Float32, whole.Weights[i].Length);
                held[i]!.Write(StoredWeight.Of(Made.Numbers(new Random(i + 7), whole.Weights[i].Length)));
            }
            var given = new List<float>();
            for (int step = 0; step < 4; step++)
                given.AddRange(program.Run(numbers, held).SelectMany(o => o));
            return ([.. given], [.. held[0]!.Read(keep: true).Floats(), .. held[1]!.Read(keep: true).Floats()]);
        }

        var one = Run(engine.Compile(whole).Prepare(Weights.None));
        var several = Run(engine.Compile(plan).Prepare(Weights.None));
        Near.Check(one.Given, several.Given, 1e-4f, "outputs");
        Near.Check(one.Weights, several.Weights, 1e-4f, "weights");

        // And again with the programs as they were saved, each for its devices.
        var loaded = new PjrtEngine(cache: new ProgramCache(_folder)) { HostWindow = 0 };
        var again = Run(loaded.Compile(plan).Prepare(Weights.None));
        Assert.Equal(several.Given, again.Given);

        var refused = Assert.Throws<NotSupportedException>(() => new CpuEngine().Compile(plan));
        Assert.Contains("one device", refused.Message);
    }

    [Fact]
    public void APlanThatDoesNotFit_IsRefused()
    {
        Tensor x = new(Op.Input, [4]);
        var graph = new Graph([x], [x * 2f]);
        var mesh = new Mesh(1);
        GroupProgram Program(Source from, int gives) => new(graph, [0], mesh, null, null, [from], [], [gives]);

        Assert.Throws<ArgumentException>(() => new Plan(graph, Program(new(0, 0), 0)));
        Assert.Throws<ArgumentException>(() => new Plan(graph, Program(new(Source.Step, 0), -1)));
        Assert.Throws<ArgumentException>(() => new Plan(graph, Program(new(Source.Step, 0), 0), Program(new(0, 0), 0)));
        Assert.Throws<NotSupportedException>(() => new CpuEngine().Compile(Plan.On(graph, new Mesh(2))));
    }

    /// <summary>A fit whose weights are in pieces, stopped and gone on with, and the model it gives.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AFit_WithPieces_GoesOnFromItsCheckpoint(bool host, bool muon)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine { HostWindow = 0 };
        using var used = Engine.Use(engine);
        var random = new Random(1);
        float[][] features = [.. Enumerable.Range(0, 30).Select(_ => Made.Numbers(random, 6))];
        var rows = Made.Table(
            ("Features", DataType.Vector(DataType.Float32, 6), features), ("Amount", DataType.Float32, features.Select(f => f[0] - 2 * f[1]).ToArray()));

        Placement InPiecesOn(int devices)
        {
            if (devices == 1)
                return Placement.OneDevice;
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var all);
            return Placement.For<Dense>(mesh, (p, layer) =>
            {
                p.Rows(all);
                p.Weights(layer).Store(all, host ? Memory.Host : Memory.Device);
            });
        }

        ILearner Learner(int devices, string? folder) => ILearner.NeuralNetwork(
            "Amount",
            () => new Dense(1),
            options: new()
            {
                Epochs = 4, Seed = 1, BatchSize = 8, Placement = InPiecesOn(devices),
                Optimizer = muon ? () => new Muon(0.05f) : () => new Adam(0.05f),
                Checkpoints = folder is null ? null : new(Path.Combine(_folder, folder)) { EveryMinutes = 0 }
            });

        float[] Weights(IModel model) => [.. ((NetworkParameters)model.Parameters).Weights.OrderBy(w => w.Key).SelectMany(w => w.Value)];

        var expected = Weights(Learner(1, null).Fit(rows));
        foreach (int devices in Counts(engine))
        {
            var straight = Weights(Learner(devices, null).Fit(rows));
            Near.Check(expected, straight, 1e-4f, $"{devices} devices");

            var stopped = Learner(devices, $"{devices}");
            int saves = 0;
            using (stopped.Progress.Subscribe(new Watcher(e =>
                   {
                       if (e.Checkpoint is not null && ++saves == 5)
                           throw new Killed();
                   })))
                Assert.Throws<Killed>(() => stopped.Fit(rows));
            var resumed = Weights(Learner(devices, $"{devices}").Fit(rows));
            Assert.Equal(straight, resumed);
        }
    }

    /// <summary>On one device there are no pieces, and a weight can still be kept in the computer's memory.</summary>
    [PjrtFact]
    public void AWeightInTheComputersMemory_OnOneDevice()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        var inputs = new Values(Made.Numbers(new Random(1), 40), 8, 5);
        var target = new Values(Made.Numbers(new Random(2), 24), 8, 3);

        float[] Train(Memory memory)
        {
            var layer = new Dense(3);
            var mesh = Mesh.Over(Devices.First(1)).Axis(out var one);
            var placement = Placement.For<Dense>(mesh, (p, net) =>
            {
                p.Rows(one);
                p.Weights(net).Store(memory);
            }).Of(layer);
            var adam = new Adam(0.05f);
            var learn = new Step(
                x =>
                {
                    var difference = layer.Forward(x[0]) - x[1];
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss));
                    return [loss];
                },
                seed: 3, placement: placement);
            float[] losses = [.. Enumerable.Range(0, 3).Select(_ => (float)learn.Run(inputs, target)[0])];
            Assert.All(layer.Numbers(), n => Assert.Equal(memory, ((PjrtHeld)n.Stored.Value!).Memory));
            return [.. losses, .. layer.Numbers().SelectMany(n => n.Stored.Data!)];
        }

        Assert.Equal(Train(Memory.Device), Train(Memory.Host));
    }

    [PjrtFact]
    public void ASavedModel_HasTheWholeWeights()
    {
        var engine = new PjrtEngine { HostWindow = 0 };
        using var used = Engine.Use(engine);
        var layer = new Dense(7);
        var mesh = Mesh.Over(Devices.First(Math.Min(4, engine.Devices))).Axis(out var all);
        var placement = Placement.For<Dense>(mesh, (p, net) =>
        {
            p.Rows(all);
            p.Weights(net).Store(all, Memory.Host);
        }).Of(layer);
        var random = new Random(2);
        var inputs = new Values(Made.Numbers(random, 40), 8, 5);
        var target = new Values(Made.Numbers(random, 56), 8, 7);
        var adam = new Adam(0.05f);
        var learn = new Step(
            x =>
            {
                var difference = layer.Forward(x[0]) - x[1];
                var loss = Mean(difference * difference);
                adam.Update(Gradients.Of(loss));
                return [loss];
            },
            seed: 3, placement: placement);
        for (int i = 0; i < 3; i++)
            learn.Run(inputs, target);

        string path = Path.Combine(_folder, "model");
        layer.Save(path);
        var loaded = Module.Load<Dense>(path);
        var expected = new Step(x => [layer.Forward(x[0])], training: false, placement: Placement.OneDevice).Run(inputs)[0].Data;
        Assert.Equal(expected, new Step(x => [loaded.Forward(x[0])], training: false, placement: Placement.OneDevice).Run(inputs)[0].Data);
        Assert.Equal(layer.Numbers().SelectMany(n => n.Stored.Data!), loaded.Numbers().SelectMany(n => n.Stored.Data!));
    }

    private sealed class Killed : Exception;

    private sealed class Watcher(Action<ProgressEvent> watch) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => watch(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
