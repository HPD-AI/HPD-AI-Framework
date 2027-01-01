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

    /// <summary>The rows of every input shared among so many devices.</summary>
    internal static Plan Rows(Graph graph, int devices)
        => Plan.On(graph, new Mesh(devices, 1), [.. graph.Inputs.Select(_ => Role.Rows)]);

    /// <summary>The rows shared among 2 and 4 devices: a number of rows that they can share evenly, and one that they cannot.</summary>
    [Theory]
    [MemberData(nameof(Operations))]
    public void Operation_AndItsGradient(string operation)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        foreach (var variant in Cases.Of(Enum.Parse<Op>(operation)))
            foreach (int rows in new[] { 8, 7 })
            {
                var made = new Built(variant, rows);
                var graph = made.WithGradients;
                var numbers = made.Numbers();
                var expected = engine.Prepared(graph).Run(numbers);
                foreach (int devices in Counts(engine))
                {
                    Role[] roles = [.. graph.Inputs.Select(x => x.Sizes[0] == rows ? Role.Rows : Role.Same)];
                    var program = engine.Compile(Plan.On(graph, new Mesh(devices, 1), roles)).Prepare(Weights.None);
                    var actual = ConformanceTests.RunIntoNaN(program, numbers);
                    for (int i = 0; i < expected.Length; i++)
                        Near.Check(expected[i], actual[i], 1e-4f, $"{made.Name}, {devices} devices, output {i}");
                }
            }
    }

    /// <summary>
    /// Weights split while the rows are shared too, on 2 devices and on 2 by 2 of them. The leaves that are not of the
    /// rows are weights, split along one axis; and then every leaf but the first is, so that an operation of one shape
    /// meets parts of the rows and parts of the other axis. Each float weight also changes by its gradient, which puts
    /// the new numbers back into its parts.
    /// </summary>
    [Theory]
    [MemberData(nameof(Operations))]
    public void Operation_WithSplitWeights(string operation)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        Mesh[] meshes = engine.Devices >= 4 ? [new(1, 2), new(2, 2)] : [new(1, 2)];
        foreach (var variant in Cases.Of(Enum.Parse<Op>(operation)))
        {
            const int asked = 7;
            int rows = variant.Rows.Contains(asked) ? asked : variant.Rows.Max() < asked ? asked : variant.Rows.Max();
            var leaves = variant.At(rows).Leaves;
            var tried = new HashSet<string>();
            foreach (var held in new Func<int, bool>[] { i => !leaves[i].PerRow, i => i > 0 })
                foreach (int which in new[] { 0, 1, 2 })
                {
                    // The first axis, the second, and the last.
                    int[] axes =
                    [
                        .. Enumerable.Range(0, leaves.Length).Where(held)
                            .Select(i => which == 2 ? leaves[i].Sizes.Length - 1 : which < leaves[i].Sizes.Length ? which : -1)
                    ];
                    if (axes.All(axis => axis < 0) || !tried.Add(string.Join(' ', Enumerable.Range(0, leaves.Length).Where(held)) + ':' + string.Join(' ', axes)))
                        continue;
                    var made = new Built(variant, rows, held);
                    Check(engine, made, axes, meshes, $"{made.Name}, leaves {string.Join(' ', Enumerable.Range(0, leaves.Length).Where(held))} split along {string.Join(' ', axes)}");
                }
        }
    }

    // The case on one device, and on each mesh with these declared splits.
    private static void Check(PjrtEngine engine, Built made, int[] axes, Mesh[] meshes, string name)
    {
        var plain = made.WithGradients;
        var numbers = made.Numbers();
        var all = made.Inputs.Index().ToDictionary(x => x.Item, x => numbers[x.Index]);
        var wanted = made.Inputs.Where((_, i) => made.Use.Leaves[i].Slope).ToList();
        Update[] updates =
        [
            .. plain.Weights.Index()
                .Where(w => wanted.IndexOf(w.Item) is >= 0 and var at && 1 + at < plain.Outputs.Length)
                .Select(w => new Update(w.Index, w.Item - plain.Outputs[1 + wanted.IndexOf(w.Item)] * 0.25f))
        ];
        var graph = new Graph(plain.Inputs, plain.Outputs, plain.Weights, updates);
        float[][] given = [.. graph.Inputs.Select(x => all[x])];

        (float[][] Outputs, float[][] Weights) Run(Plan plan)
        {
            var program = engine.Compile(plan).Prepare(Weights.None);
            var values = program.Hold();
            foreach (var (weight, i) in graph.Weights.Index().Select(w => (w.Item, w.Index)))
            {
                values[i] = engine.Hold(ElementType.Float32, weight.Length);
                values[i]!.Write(StoredWeight.Of(all[weight].ToArray()));
            }
            float[][] outputs = [.. graph.Outputs.Select(o => new float[o.Length])];
            program.Run(given, values, outputs);
            return (outputs, [.. graph.Weights.Select((_, i) => values[i]!.Read(keep: true).Floats().ToArray())]);
        }

        var expected = Run(graph);
        foreach (var mesh in meshes)
        {
            Placed[] split = [.. graph.Weights.Select((w, i) => (Placed)Layout.Declared(w, axes[i] < w.Sizes.Length ? axes[i] : -1, mesh))];
            var actual = Run(Plan.On(graph, mesh, [.. graph.Inputs.Select(x => x.Sizes[0] == made.Rows ? Role.Rows : Role.Same)], split));
            for (int i = 0; i < expected.Outputs.Length; i++)
                Near.Check(expected.Outputs[i], actual.Outputs[i], 1e-4f, $"{name}, {mesh}, output {i}");
            for (int i = 0; i < expected.Weights.Length; i++)
                Near.Check(expected.Weights[i], actual.Weights[i], 1e-4f, $"{name}, {mesh}, weight {i}");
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
            var programs = turns.Distinct().ToDictionary(n => n, n => engine.Compile(Rows(graph, n)).Prepare(Weights.None));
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

        (float[] Losses, float[] After) Train(PlacementMap placement)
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
                seed: 3, placement: placement);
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
            var look = new Step(x => [Network(x[0], x[1])], training: false, placement: placement);
            var asked = new Values([.. Enumerable.Range(0, 24).Select(i => (float)(i % 20))], 8, 3);
            return ([.. losses], look.Run(asked, new Values(Made.Numbers(random, 40), 8, 5))[0].Data);
        }

        var one = Train(Placement.OneDevice);
        Assert.NotEqual(one.Losses[0], one.Losses[^1]);
        foreach (int devices in Counts(engine))
        {
            var several = Train(Together.Rows(devices));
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
        var graph = new Graph([x], [loss], [w], [new(0, w - Gradients.Core(loss, [w])[w])]);
        var (plan, inputs, weights) = Planner.Plan(graph, new(4, 1), [Role.Rows]);

        Assert.Equal(Entry.Split(0, Cut.Of(8, 4)), inputs[0][Mesh.Data]);
        Assert.Equal([2, 5], plan.Inputs[0].Sizes);
        Assert.True(weights[0].IsWhole);
        Assert.Contains(plan.Steps, s => s.Op == Op.Move && s.Moving!.From[Mesh.Data] == Entry.Partial && s.Moving.To.IsWhole);
        // Every device has as much, so there is no padding to clear.
        Assert.DoesNotContain(plan.Steps, s => s.Op == Op.Clear);

        // 3 devices have 3, 3 and 2 of the rows, each in room for 3, and what is added up is cleared first.
        var (uneven, spread, _) = Planner.Plan(graph, new(3, 1), [Role.Rows]);
        Assert.Equal("0|3|6|8", spread[0][Mesh.Data].Cut!.ToString());
        Assert.Equal([3, 5], uneven.Inputs[0].Sizes);
        Assert.Contains(uneven.Steps, s => s.Op == Op.Clear);

        // Without a role, an input is not split, however many rows it has.
        Assert.True(Planner.Plan(graph, new(4, 1)).Inputs[0].IsWhole);
    }

    /// <summary>A cut of so many, as equal as can be, and at multiples of what a form keeps in one block.</summary>
    [Theory]
    [InlineData(12, 8, 1, "0|2|4|6|8|9|10|11|12")]
    [InlineData(7, 2, 1, "0|4|7")]
    [InlineData(2, 4, 1, "0|1|2|2|2")]
    [InlineData(100, 4, 32, "0|32|64|96|100")]
    [InlineData(64, 4, 32, "0|32|64|64|64")]
    public void ACut_SaysWhereEachPartBegins(int extent, int parts, int align, string begins)
        => Assert.Equal(begins, Cut.Of(extent, parts, align).ToString());

    /// <summary>Without a placement, a step that trains shares the rows among all devices, and one that predicts has one.</summary>
    [PjrtFact]
    public void TheMeshOfAStep()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        var rows = new Values(Made.Numbers(new Random(1), 16), 8, 2);
        var learns = new Step(x => [x[0] * 2f]).Report(rows);
        Assert.Equal($"{engine.Devices}", learns.Mesh);
        Assert.Equal(Enumerable.Range(0, engine.Devices), learns.Devices);
        Assert.Equal([0], new Step(x => [x[0] * 2f], training: false).Report(rows).Devices);
    }

    /// <summary>
    /// An operation of your own, whose work along one axis adds up: its rows are shared, however many there are, and its
    /// columns too, where the devices get as many each.
    /// </summary>
    [Theory]
    [InlineData(8, 6)]
    [InlineData(7, 5)]
    public void AnOperationOfYourOwn(int rows, int columns)
    {
        if (PjrtTests.Missing() is not null || !PjrtTests.OnCpu())
            return;
        var engine = new PjrtEngine();
        var rowDot = new TensorOperation(
            "devices_row_dot", "rk, rk -> r",
            static (in OperationCall call) =>
            {
                int k = call.Size('k');
                for (int r = 0; r < call.Output.Length; r++)
                {
                    float sum = 0;
                    for (int i = 0; i < k; i++)
                        sum += call.Input(0)[r * k + i] * call.Input(1)[r * k + i];
                    call.Output[r] = sum;
                }
            },
            (inputs, _, gradient) => [Expand(Reshape(gradient, gradient.Shape[0], 1), [.. inputs[0].Shape]) * inputs[1], Expand(Reshape(gradient, gradient.Shape[0], 1), [.. inputs[0].Shape]) * inputs[0]],
            adds: "k");
        Tensor x = new(Op.Input, [rows, columns]), w = new(Op.Weight, [rows, columns]);
        var y = rowDot.Apply(x, w);
        var graph = new Graph([x], [y, Gradients.Core(Sum(y), [w])[w]], [w]);
        float[][] numbers = [Made.Numbers(new Random(1), x.Length)];
        var frozen = new Weights();
        frozen.Add(w, StoredWeight.Of(Made.Numbers(new Random(2), w.Length)));
        var expected = engine.Compile(graph).Prepare(frozen).Run(numbers);
        foreach (var mesh in new Mesh[] { new(2, 1), new(4, 1), new(1, 2), new(2, 2) }.Where(m => m.Devices <= engine.Devices))
            foreach (int axis in new[] { -1, 0, 1 })
            {
                var actual = engine.Compile(Plan.On(graph, mesh, [Role.Rows], [Layout.Declared(w, axis, mesh)])).Prepare(frozen).Run(numbers);
                for (int i = 0; i < expected.Length; i++)
                    Near.Check(expected[i], actual[i], 1e-5f, $"{mesh}, split along {axis}, output {i}");
            }
    }

    /// <summary>An input without rows is every device's whole, and what comes out is the same.</summary>
    [PjrtFact]
    public void ValuesThatAreNotPerRow_AreNotSplit()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        var table = new Values(Made.Numbers(new Random(1), 16), 8, 2);
        var ids = new Values([.. Enumerable.Range(0, 8).Select(i => (float)(i * 3 % 8))], 8);
        Func<Tensor[], Tensor[]> body = x => [Take(x[0], x[1])];
        var expected = new Step(body, placement: Placement.OneDevice).Run(table, ids)[0].Data;
        foreach (int devices in Counts(engine))
        {
            var step = new Step(body, placement: Together.Rows(devices));
            Near.Check(expected, step.Run(table, ids)[0].Data, 0, $"{devices} devices");
            Near.Check(expected, step.Run(new Values(table.Data, 8, 2) { PerRow = false }, ids)[0].Data, 0, $"{devices} devices, the table whole");
        }
    }

    [PjrtFact]
    public void MoreDevicesThanThereAre_AreRefused()
    {
        using var used = Engine.Use(new PjrtEngine());
        var step = new Step(x => [x[0] * 2f], placement: Placement.Rows(Devices.First(1000)));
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
            var program = engine.Compile(Rows(graph, devices)).Prepare(Weights.None);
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
            var actual = engine.Compile(Rows(graph, devices)).Prepare(frozen).Run(numbers);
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
    [InlineData(false, false, false, 8, 16)]
    [InlineData(true, false, false, 8, 16)]
    [InlineData(false, true, false, 8, 16)]
    // Sizes that 2 and 4 devices cannot share evenly.
    [InlineData(false, false, false, 7, 15)]
    [InlineData(true, true, false, 7, 15)]
    // Rows of a table split by columns, written alone.
    [InlineData(false, true, true, 7, 15)]
    public void Training_GivesTheNumbersOfOneDevice(bool muon, bool inParts, bool usedRows, int size, int wider)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);

        (float[] Losses, float[] After) Train(int devices)
        {
            var words = new Embedding(20, size);
            var wide = new Dense(wider);
            var narrow = new Dense(wider - 4);
            var last = new Dense(4);
            var placement = Together.Split(devices, [words, wide, narrow, last], (p, model) =>
            {
                p.Split(words, Shard.Outputs, model);
                p.Split(wide, Shard.Outputs, model);
                p.Split(narrow, Shard.Inputs, model);
                p.Split(last, Shard.Inputs, model);
            });
            Tensor Network(Tensor ids) => last.Forward(narrow.Forward(Relu(wide.Forward(Reshape(words.Forward(ids), ids.Shape[0], 3 * size)))));
            Optimizer optimizer = muon ? new Muon(0.02f) { OnlyUsedRows = usedRows } : new Adam(0.02f) { OnlyUsedRows = usedRows };
            var learn = new Step(
                x =>
                {
                    var difference = Network(x[0]) - x[1];
                    var loss = Mean(difference * difference);
                    optimizer.Update(Gradients.Of(loss), clipTotal: 1f, apply: inParts ? x[2] : null, rows: 7);
                    return [loss];
                },
                seed: 3, placement: placement);
            var alone = new Step(x => [Network(x[0])], training: false);
            var together = new Step(x => [Network(x[0])], training: false, placement: placement);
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

        var one = Train(1);
        foreach (int devices in Counts(engine))
        {
            var several = Train(devices);
            Near.Check(one.Losses, several.Losses, 1e-4f, $"{devices} devices, losses");
            Near.Check(one.After, several.After, 1e-3f, $"{devices} devices, after training");
        }
    }

    [PjrtFact]
    public void RowsOfATableSplitByColumns_AreWritten()
    {
        var engine = new PjrtEngine();
        Tensor ids = new(Op.Input, [3]), table = new(Op.Weight, [6, 5]);
        var picked = Take(table, ids);
        var graph = new Graph([ids], [Sum(picked)], [table], [new(0, picked * 2f, Rows: ids)]);
        float[] start = Made.Numbers(new Random(1), 30);
        float[] expected = [.. start.Select((number, i) => i / 5 is 1 or 4 or 5 ? number * 2 : number)];
        // The columns by 2 and by 4, unevenly, and with the row numbers shared as well.
        foreach (var mesh in new Mesh[] { new(1, 2), new(1, 4), new(2, 2) }.Where(m => m.Devices <= engine.Devices))
        {
            var program = engine.Compile(Plan.On(graph, mesh, [Role.Rows], [Layout.Declared(table, 1, mesh)])).Prepare(Weights.None);
            var held = program.Hold();
            held[0] = engine.Hold(ElementType.Float32, 30);
            held[0]!.Write(StoredWeight.Of(start));
            program.Run([[4, 1, 5]], held);
            Near.Check(expected, held[0]!.Read(keep: true).Floats(), 0, $"{mesh}");
        }
    }

    [Fact]
    public void AnAxisThatTheWeightHasNot_IsRefused()
    {
        Tensor w = new(Op.Weight, [2, 3]);
        var error = Assert.Throws<ArgumentException>(() => Layout.Declared(w, 2, new Mesh(1, 2)));
        Assert.Contains("no axis 2", error.Message);
    }

    /// <summary>
    /// A layer split into parts that are not equal, and into fewer parts than there are devices, through a step that
    /// chooses the mesh itself.
    /// </summary>
    [PjrtFact]
    public void ALayerWhoseSizeCannotBeShared_GivesTheSameNumbers()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        foreach (int outputs in new[] { 3, 1 })
        {
            var layer = new Dense(outputs);
            var alone = new Step(x => [layer.Forward(x[0])], training: false);
            var asked = new Values(Made.Numbers(new Random(2), 10), 5, 2);
            var expected = alone.Run(asked)[0].Data;
            foreach (int devices in Counts(engine))
            {
                var placement = Together.Split(devices, [layer], (p, model) => p.Split(layer, Shard.Outputs, model));
                Near.Check(expected, new Step(x => [layer.Forward(x[0])], placement: placement).Run(asked)[0].Data, 1e-6f, $"{outputs} outputs, {devices} devices");
            }
        }
    }

    /// <summary>
    /// Ternary weights split among devices, in training and in a saved model, give the very bits that one device gives:
    /// the sums of every part are whole numbers, and are added up before anything is rounded.
    /// </summary>
    [Theory]
    [InlineData(Precision.Float32)]
    [InlineData(Precision.Float16)]
    public void TernaryWeights_SplitAmongDevices_GiveTheSameBits(Precision precision)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        const int width = 512, size = 34;
        var random = new Random(5);
        float[] Between(int length) => [.. Enumerable.Range(0, length).Select(_ => random.NextSingle() * 2 - 1)];
        var asked = new Values(Between(7 * width), 7, width);
        float[] numbers = Between(width * size), bias = Between(size);

        // What a Dense layer gives in training, or as a saved model.
        float[] Run(Shard? shard, int devices, bool training)
        {
            var layer = new Dense(size, ternary: true);
            var placement = Together.Split(devices, [layer], (p, model) => p.Split(layer, shard!, model));
            var step = new Step(x => [layer.Forward(x[0])], training, precision: precision, placement: placement);
            _ = step.Run(asked);
            layer.Bias.Restore([.. bias]);
            if (training)
                layer.Weights.Restore([.. numbers]);
            else
                layer.Weights.Freeze(Ternary.Pack(numbers, width));
            return step.Run(asked)[0].Data;
        }

        float[] one = Run(null, 1, training: true);
        Assert.Equal(one, Run(null, 1, training: false));
        foreach (int devices in Counts(engine))
            foreach (var shard in new[] { Shard.Outputs, Shard.Inputs })
            {
                Assert.Equal(one, Run(shard, devices, training: true));
                Assert.Equal(one, Run(shard, devices, training: false));
            }
    }

    /// <summary>The same of attention whose ternary weights are split by heads, with its attention in floats too.</summary>
    [Fact]
    public void TernaryAttention_SplitByHeads_TrainsAndPredictsWithTheSameBits()
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        const int width = 64;
        var random = new Random(6);
        float[] Between(int length) => [.. Enumerable.Range(0, length).Select(_ => random.NextSingle() * 2 - 1)];
        var asked = new Values(Between(4 * 5 * width), 4, 5, width);
        float[][] numbers = [.. Enumerable.Range(0, 4).Select(_ => Between(width * width))];

        float[] Run(int devices, bool training)
        {
            var layer = new MultiHeadAttention(4, causal: true, ternary: true);
            var placement = Together.Split(devices, [layer], (p, model) => p.Split(layer, Shard.Heads, model));
            var step = new Step(x => [layer.Forward(x[0])], training, placement: placement);
            _ = step.Run(asked);
            foreach (var (weight, values) in new[] { layer.Query, layer.Key, layer.Value, layer.Output }.Zip(numbers))
                if (training)
                    weight.Restore([.. values]);
                else
                    weight.Freeze(Ternary.Pack(values, width));
            return step.Run(asked)[0].Data;
        }

        float[] one = Run(1, training: true);
        Assert.Equal(one, Run(1, training: false));
        foreach (int devices in Counts(engine))
        {
            Assert.Equal(one, Run(devices, training: true));
            Assert.Equal(one, Run(devices, training: false));
        }
    }

    /// <summary>
    /// Weights in 8 and 4 bits and ternary ones, split by the numbers that go in and by those that come out, give what
    /// they give whole. A split of 8 and 4 bits keeps blocks of 32 together, and of ternary ones bytes.
    /// </summary>
    [Theory]
    [InlineData(WeightFormat.Int8)]
    [InlineData(WeightFormat.Int4)]
    [InlineData(WeightFormat.Ternary)]
    public void SmallWeights_AreSplit(WeightFormat format)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);

        float[] Run(Shard? first, Shard? second, int devices)
        {
            bool ternary = format == WeightFormat.Ternary;
            var wide = new Dense(70, ternary);
            var narrow = new Dense(34, ternary);
            var words = new Embedding(20, 40);
            var placement = Together.Split(devices, [words, wide, narrow], (p, model) =>
            {
                p.Split(wide, first!, model);
                p.Split(narrow, second!, model);
                if (first == Shard.Outputs)
                    p.Split(words, Shard.Outputs, model);
            });
            Tensor Network(Tensor ids) => narrow.Forward(Relu(wide.Forward(Reshape(words.Forward(ids), ids.Shape[0], 120))));
            var asked = new Values([.. Enumerable.Range(0, 21).Select(i => (float)(i * 7 % 20))], 7, 3);
            var look = new Step(x => [Network(x[0])], training: false, placement: placement);
            _ = look.Run(asked);
            if (!ternary)
                foreach (var weight in new Module[] { words, wide, narrow }.SelectMany(m => m.Numbers()).Select(n => n.Stored).OfType<Weight>())
                    weight.Shrink(format);
            else
                foreach (var weight in new Module[] { wide, narrow }.SelectMany(m => m.Numbers()).Select(n => n.Stored).OfType<Weight>())
                    if (weight.Format == WeightFormat.Ternary)
                        weight.Freeze(Ternary.Pack(weight.Data!, weight.Leaf!.Sizes[0]));
            return look.Run(asked)[0].Data;
        }

        var one = Run(null, null, 1);
        foreach (int devices in Counts(engine))
            foreach (var (first, second) in new[] { (Shard.Outputs, Shard.Inputs), (Shard.Inputs, Shard.Outputs), (Shard.Outputs, Shard.Outputs) })
                Near.Check(one, Run(first, second, devices), 1e-4f, $"{format}, {first} then {second}, {devices} devices");
    }

    /// <summary>That each device holds less, and that nothing but a sum moves between two layers split to go together.</summary>
    [Fact]
    public void ThePlan_GivesEachDeviceAPart_AndMovesOnlyASum()
    {
        Tensor x = new(Op.Input, [8, 5]), first = new(Op.Weight, [5, 12]), second = new(Op.Weight, [12, 3]);
        var graph = new Graph([x], [MatMul(Relu(MatMul(x, first)), second)], [first, second]);
        var mesh = new Mesh(1, 4);
        var (plan, inputs, _) = Planner.Plan(
            graph, mesh, [Role.Rows], [Layout.Declared(first, 1, mesh), Layout.Declared(second, 0, mesh)]);

        Assert.Equal([5, 3], plan.Weights[0].Sizes);
        Assert.Equal([3, 3], plan.Weights[1].Sizes);
        Assert.True(inputs[0].IsWhole); // every device takes the whole batch
        var move = Assert.Single(plan.Steps, s => s.Op is Op.Move or Op.Clear);
        Assert.Equal(Entry.Partial, move.Moving!.From[Mesh.Model]);
        Assert.True(move.Moving.To.IsWhole);
    }

    /// <summary>With rows shared one way and weights the other, a device holds a part of both, and each sum moves once.</summary>
    [Fact]
    public void ThePlan_SharesTheRows_AndSplitsTheWeights_AtOnce()
    {
        Tensor x = new(Op.Input, [8, 5]), first = new(Op.Weight, [5, 12]), second = new(Op.Weight, [12, 3]);
        var loss = Sum(MatMul(Relu(MatMul(x, first)), second));
        var gradients = Gradients.Core(loss, [first, second]);
        var graph = new Graph(
            [x], [loss], [first, second], [new(0, first - gradients[first]), new(1, second - gradients[second])]);
        var mesh = new Mesh(2, 2);
        var (plan, inputs, weights) = Planner.Plan(
            graph, mesh, [Role.Rows], [Layout.Declared(first, 1, mesh), Layout.Declared(second, 0, mesh)]);

        Assert.Equal([4, 5], plan.Inputs[0].Sizes);
        Assert.Equal([5, 6], plan.Weights[0].Sizes);
        Assert.Equal([6, 3], plan.Weights[1].Sizes);
        Assert.Contains(plan.Steps, s => s.Op == Op.MatMul && s.Sizes.SequenceEqual([4, 6])); // a part of rows and of columns
        // The new weights are in the parts that the old ones were in.
        Assert.Equal([[5, 6], [6, 3]], plan.Updates.Select(u => u.Value.Sizes));
        // Weights are never put together: what moves is sums, and the rows' share of a gradient.
        Assert.DoesNotContain(plan.Steps, s => s.Op == Op.Move && s.Inputs[0].Op == Op.Weight);
    }

    [Fact]
    public void OnlyWhatCanBeSplit_IsTaken()
    {
        var table = new Embedding(4, 4);
        var dense = new Dense(2);
        var mesh = Mesh.Over(Devices.First(2)).Axis(out var model);
        var network = new Together(table, dense);
        PlacementMap Of(Action<Placing> place) => Placement.For<Together>(mesh, (p, _) => place(p)).Of(network);

        Assert.Throws<ArgumentException>(() => Of(p => p.Split(table, Shard.Inputs, model)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Of(p => p.Split(dense.Weights, -1, model)));
        Assert.Equal(Shard.Inputs, Of(p => p.Split(dense, Shard.Inputs, model)).Rules[0].Shard);
        // Nothing is split unless something says so.
        Assert.Empty(Placement.Rows(Devices.First(2)).Rules);
    }
}
