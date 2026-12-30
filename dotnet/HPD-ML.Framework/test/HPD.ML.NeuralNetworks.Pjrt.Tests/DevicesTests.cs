namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// One program on several devices gives the numbers of one device, up to the order in which they are added. XLA's plugin
/// for the CPU offers one device for each of some cores, so this needs no graphics card.
/// </summary>
public class DevicesTests
{
    /// <summary>How many devices are tried: those of 2 and 4 that are there.</summary>
    private static int[] Counts(IEngine engine) => [.. new[] { 2, 4 }.Where(n => n <= engine.Devices)];

    public static TheoryData<string> Operations => [.. Engines.Operations.Select(op => op.ToString())];

    [PjrtFact]
    public void ThereAreSeveralDevices_ToTryThisOn()
    {
        // The test below would pass by doing nothing on a single one.
        if (PjrtTests.OnCpu())
            Assert.True(new PjrtEngine().Devices >= 2, "The plugin for the CPU offers one device only here.");
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public void Operation_AndItsGradient(string operation)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        foreach (var variant in Cases.Of(Enum.Parse<Op>(operation)))
        {
            // A number of rows that the devices can share, and one that they cannot.
            foreach (int rows in new[] { 8, 7 })
            {
                var made = new Built(variant, rows);
                var graph = made.WithGradients;
                var numbers = made.Numbers();
                var expected = engine.Prepared(graph).Run(numbers);
                foreach (int devices in Counts(engine))
                {
                    var program = engine.Compile(graph, new(devices, rows)).Prepare(Weights.None);
                    var actual = ConformanceTests.RunIntoNaN(program, numbers);
                    for (int i = 0; i < expected.Length; i++)
                        Near.Check(expected[i], actual[i], 1e-4f, $"{made.Name}, {devices} devices, output {i}");
                }
            }
        }
    }

    /// <summary>A network's step in small: a product, a loss that is a mean, its gradients and new weights.</summary>
    [PjrtFact]
    public void HeldValues_AreTheSame_HoweverManyDevicesTookTurns()
    {
        var engine = new PjrtEngine();
        Tensor x = new(Op.Input, [8, 5]), y = new(Op.Input, [8, 1]), ids = new(Op.Input, [8]);
        Tensor w = new(Op.Weight, [5, 1]), table = new(Op.Weight, [10, 5]), seen = new(Op.Weight, [8, 5]);
        var difference = MatMul(x + Take(table, ids), w) - y;
        var loss = Sum(difference * difference) * (1f / 8);
        var gradients = Gradients.Core(loss, [w, table]);
        var graph = new Graph(
            [x, y, ids], [loss], [w, table, seen],
            [
                new(0, w - gradients[w] * 0.05f),
                new(1, Take(table, ids) - Take(gradients[table], ids) * 0.05f, Rows: ids),
                new(2, x * 2f)
            ]);
        float[][] numbers =
        [
            Made.Numbers(new Random(1), x.Length), Made.Numbers(new Random(2), y.Length),
            [.. Enumerable.Range(0, 8).Select(i => (float)(i * 3 % 10))]
        ];

        float[][] Run(int[] turns)
        {
            var programs = turns.Distinct().ToDictionary(n => n, n => engine.Compile(graph, new(n, 8)).Prepare(Weights.None));
            var held = programs.Values.First().Hold();
            foreach (var (weight, i) in graph.Weights.Select((weight, i) => (weight, i)))
            {
                held[i] = engine.Hold(ElementType.Float32, weight.Length);
                held[i]!.Write(StoredWeight.Of(Made.Numbers(new Random(i + 9), weight.Length)));
            }
            float[] losses = [.. turns.Select(n => programs[n].Run(numbers, held)[0][0])];
            return [losses, .. Enumerable.Range(0, graph.Weights.Length).Select(i => held[i]!.Read(keep: true).Floats())];
        }

        var one = Run([1, 1, 1, 1, 1, 1]);
        foreach (int devices in Counts(engine))
        {
            var taking = Run([1, devices, devices, 1, devices, 1]);
            for (int i = 0; i < one.Length; i++)
                Near.Check(one[i], taking[i], 1e-4f, $"{devices} devices, value {i}");
        }
    }

    /// <summary>
    /// Whole steps with real layers: a word table, a dense layer, BatchNorm, which looks at a batch as a whole, Dropout,
    /// gradients added up over two batches and cut, and a last batch that the devices cannot share evenly.
    /// </summary>
    /// <remarks>
    /// BatchNorm takes the numbers of the rows as they come. After a layer it would take away whatever that layer adds to
    /// every row, whose gradient is then nothing but rounding, and Adam makes steps of full size of rounding.
    /// </remarks>
    [PjrtFact]
    public void Training_GivesTheNumbersOfOneDevice()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);

        (float[] Losses, float[] After) Train(Devices devices)
        {
            var words = new Embedding(20, 6);
            var dense = new Dense(5);
            var even = new BatchNorm();
            var drop = new Dropout(0.3f);
            var last = new Dense(1);
            Tensor Network(Tensor ids, Tensor numbers)
                => last.Forward(drop.Forward(Relu(dense.Forward(Reshape(words.Forward(ids), ids.Shape[0], 18)) + even.Forward(numbers))));
            var adam = new Adam(0.05f);
            var learn = new Step(
                x =>
                {
                    var difference = Network(x[0], x[3]) - x[1];
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss), clipTotal: 0.5f, apply: x[2], rows: x[1].Shape[0]);
                    return [loss];
                },
                seed: 3, devices: devices);
            var losses = new List<float>();
            var random = new Random(4);
            for (int run = 0; run < 8; run++)
            {
                int rows = run % 4 == 3 ? 6 : 8;
                var ids = new Values([.. Enumerable.Range(0, rows * 3).Select(_ => (float)random.Next(20))], rows, 3);
                var target = new Values(Made.Numbers(random, rows), rows, 1);
                var numbers = new Values(Made.Numbers(random, rows * 5), rows, 5);
                losses.Add(learn.Run(ids, target, run % 2 == 1 ? 1f : 0f, numbers)[0]);
            }
            var look = new Step(x => [Network(x[0], x[1])], training: false, devices: devices);
            var asked = new Values([.. Enumerable.Range(0, 24).Select(i => (float)(i % 20))], 8, 3);
            return ([.. losses], look.Run(asked, new Values(Made.Numbers(random, 40), 8, 5))[0].Data);
        }

        var one = Train(Devices.One);
        Assert.NotEqual(one.Losses[0], one.Losses[^1]);
        foreach (int devices in Counts(engine))
        {
            var several = Train(Devices.First(devices));
            Near.Check(one.Losses, several.Losses, 1e-4f, $"{devices} devices, losses");
            Near.Check(one.After, several.After, 1e-3f, $"{devices} devices, after training");
        }
    }

    /// <summary>That the tests above tried what they say: the rows are shared, and what each device has is added up.</summary>
    [Fact]
    public void ThePlan_SharesTheRows_AndAddsUpBetweenTheDevices()
    {
        Tensor x = new(Op.Input, [8, 5]), w = new(Op.Weight, [5, 1]);
        var loss = Sum(MatMul(x, w));
        var (plan, split) = Planner.Plan(new([x], [loss], [w], [new(0, w - Gradients.Core(loss, [w])[w])]), devices: 4, rows: 8);

        Assert.Equal([true], split);
        Assert.Equal([2, 5], plan.Inputs[0].Sizes);
        Assert.Contains(plan.Steps, s => s.Op == Op.AddUp);
        // Nothing to share among 3.
        Assert.Equal([false], Planner.Plan(new([x], [loss], [w]), devices: 3, rows: 8).Split);
    }

    [PjrtFact]
    public void MoreDevicesThanThereAre_AreRefused()
    {
        using var used = Engine.Use(new PjrtEngine());
        var step = new Step(x => [x[0] * 2f], devices: Devices.First(1000));
        Assert.Contains("1000 devices", Assert.Throws<ArgumentException>(() => step.Run(new Values([1, 2], 2))).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => Devices.First(0));
    }

    [PjrtFact]
    public void ANumberThatOnlyOneDeviceSees_IsRefused_AndNothingChanges()
    {
        var engine = new PjrtEngine();
        Tensor ids = new(Op.Input, [8]), table = new(Op.Weight, [3, 2]);
        var graph = new Graph([ids], [Sum(Take(table, ids))], [table], [new(0, table * 2f)]);
        foreach (int devices in Counts(engine))
        {
            var program = engine.Compile(graph, new(devices, 8)).Prepare(Weights.None);
            var held = program.Hold();
            held[0] = engine.Hold(ElementType.Float32, 6);
            held[0]!.Write(StoredWeight.Of(new float[] { 1, 2, 3, 4, 5, 6 }));
            // The last row, which is the last device's.
            Assert.Throws<ArgumentOutOfRangeException>(() => program.Run([[0, 1, 2, 0, 1, 2, 0, 3]], held));
            Assert.Equal([1f, 2, 3, 4, 5, 6], held[0]!.Read(keep: true).Floats());
        }
    }

    [PjrtFact]
    public void AStepInSixteenBits_AndAFrozenWeight_Run()
    {
        var engine = new PjrtEngine();
        Tensor x = new(Op.Input, [8, 6]), w = new(Op.Weight, [6, 3]);
        var graph = new Graph([x], [new(Op.MatMul, [8, 3], [x, w], [(int)Precision.Float16]), Sum(x, 0)], [w]);
        float[][] numbers = [Made.Numbers(new Random(5), x.Length)];
        var frozen = new Weights();
        frozen.Add(w, StoredWeight.Of(Made.Numbers(new Random(6), w.Length)));
        var expected = engine.Compile(graph).Prepare(frozen).Run(numbers);
        foreach (int devices in Counts(engine))
        {
            var actual = engine.Compile(graph, new(devices, 8)).Prepare(frozen).Run(numbers);
            for (int i = 0; i < expected.Length; i++)
                Near.Check(expected[i], actual[i], 2e-3f, $"{devices} devices, output {i}");
        }
    }
}

/// <summary>Weights that each device holds a part of: the numbers are those of one device, which holds them whole.</summary>
public class SplitModelTests
{
    private static int[] Counts(IEngine engine) => [.. new[] { 2, 4 }.Where(n => n <= engine.Devices)];

    /// <summary>
    /// A word table and two layers split so that nothing but a sum has to move, and a third that is split against the
    /// grain, with Adam, whose memory is split as the weights are, or with Muon, which needs each matrix whole, on
    /// gradients added up over two batches. The devices take turns with one device, so a weight
    /// goes from whole to parts and back.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Training_GivesTheNumbersOfOneDevice(bool muon, bool inParts)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);

        (float[] Losses, float[] After) Train(Devices devices)
        {
            var words = new Embedding(20, 8) { Split = Shard.Outputs };
            var wide = new Dense(16) { Split = Shard.Outputs };
            var narrow = new Dense(12) { Split = Shard.Inputs };
            var last = new Dense(4) { Split = Shard.Inputs };
            Tensor Network(Tensor ids) => last.Forward(narrow.Forward(Relu(wide.Forward(Reshape(words.Forward(ids), ids.Shape[0], 24)))));
            Optimizer optimizer = muon ? new Muon(0.02f) : new Adam(0.02f);
            var learn = new Step(
                x =>
                {
                    var difference = Network(x[0]) - x[1];
                    var loss = Mean(difference * difference);
                    optimizer.Update(Gradients.Of(loss), clipTotal: 1f, apply: inParts ? x[2] : null, rows: 7);
                    return [loss];
                },
                seed: 3, devices: devices);
            var alone = new Step(x => [Network(x[0])], training: false);
            var together = new Step(x => [Network(x[0])], training: false, devices: devices);
            var random = new Random(4);
            var losses = new List<float>();
            var after = new List<float>();
            for (int run = 0; run < 6; run++)
            {
                var ids = new Values([.. Enumerable.Range(0, 21).Select(_ => (float)random.Next(20))], 7, 3);
                var target = new Values(Made.Numbers(random, 28), 7, 4);
                losses.Add(learn.Run(ids, target, run % 2 == 1 ? 1f : 0f)[0]);
                after.AddRange(alone.Run(ids)[0].Data);
                after.AddRange(together.Run(ids)[0].Data);
            }
            return ([.. losses], [.. after]);
        }

        var one = Train(Devices.One);
        foreach (int devices in Counts(engine))
        {
            var several = Train(Devices.First(devices));
            Near.Check(one.Losses, several.Losses, 1e-4f, $"{devices} devices, losses");
            Near.Check(one.After, several.After, 1e-3f, $"{devices} devices, after training");
        }
    }

    [PjrtFact]
    public void RowsOfATableSplitByColumns_AreWritten()
    {
        var engine = new PjrtEngine();
        Tensor ids = new(Op.Input, [3]), table = new(Op.Weight, [6, 4]);
        var picked = Take(table, ids);
        var graph = new Graph([ids], [Sum(picked)], [table], [new(0, picked * 2f, Rows: ids)]);
        float[] start = Made.Numbers(new Random(1), 24);
        float[] expected = [.. start.Select((number, i) => i / 4 is 1 or 4 or 5 ? number * 2 : number)];
        foreach (int devices in Counts(engine))
        {
            var program = engine.Compile(graph, new(devices, 3, [1])).Prepare(Weights.None);
            var held = program.Hold();
            held[0] = engine.Hold(ElementType.Float32, 24);
            held[0]!.Write(StoredWeight.Of(start));
            program.Run([[4, 1, 5]], held);
            Near.Check(expected, held[0]!.Read(keep: true).Floats(), 0, $"{devices} devices");
        }
    }

    [Fact]
    public void ASizeThatTheDevicesCannotShare_IsRefused()
    {
        Tensor x = new(Op.Input, [1, 2]), w = new(Op.Weight, [2, 3]);
        var graph = new Graph([x], [MatMul(x, w)], [w]);
        var error = Assert.Throws<ArgumentException>(() => Planner.Plan(graph, devices: 2, rows: 1, splits: [1]));
        Assert.Contains("evenly", error.Message);
    }

    /// <summary>The same through a layer and a step, where there are two devices to ask for.</summary>
    [PjrtFact]
    public void ALayerWhoseSizeCannotBeShared_IsRefused()
    {
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);
        var layer = new Dense(3) { Split = Shard.Outputs };
        var step = new Step(x => [layer.Forward(x[0])], devices: Devices.First(2));
        Assert.Contains("evenly", Assert.Throws<ArgumentException>(() => step.Run(new Values([1, 2], 1, 2))).Message);
    }

    /// <summary>That each device holds less, and that nothing but a sum moves between two layers split to go together.</summary>
    [Fact]
    public void ThePlan_GivesEachDeviceAPart_AndMovesOnlyASum()
    {
        Tensor x = new(Op.Input, [8, 5]), first = new(Op.Weight, [5, 12]), second = new(Op.Weight, [12, 3]);
        var graph = new Graph([x], [MatMul(Relu(MatMul(x, first)), second)], [first, second]);
        var (plan, split) = Planner.Plan(graph, devices: 4, rows: 8, splits: [1, 0]);

        Assert.Equal([5, 3], plan.Weights[0].Sizes);
        Assert.Equal([3, 3], plan.Weights[1].Sizes);
        Assert.Equal([false], split); // every device takes the whole batch
        Assert.Equal([Op.AddUp], plan.Steps.Select(s => s.Op).Where(op => op is Op.AddUp or Op.Gather or Op.Share));
    }

    [Fact]
    public void OnlyWhatCanBeSplit_IsTaken()
    {
        Assert.Throws<ArgumentException>(() => new Embedding(4, 4) { Split = Shard.Inputs });
        Assert.Throws<ArgumentOutOfRangeException>(() => new Weight { Split = -1 });
        Assert.Equal(Shard.Inputs, new Dense(2) { Split = Shard.Inputs }.Split);
        Assert.Null(new Weight().Split);
    }
}
