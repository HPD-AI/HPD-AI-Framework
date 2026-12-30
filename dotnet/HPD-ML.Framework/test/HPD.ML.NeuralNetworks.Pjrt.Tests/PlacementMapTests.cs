namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// A placement as a user writes it: what comes out is that of one device, it is data, what cannot be done is refused with
/// a word about what to change, and a report says beforehand what each device holds.
/// </summary>
public sealed class PlacementMapTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-placement-map-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private const int Words = 30, Length = 8, Width = 16, Heads = 4;

    private static Gpt2 NewGpt2() => new(Words, Length, Width, 2, Heads);

    private static Values Ids(Random random, int rows)
        => new([.. Enumerable.Range(0, rows * Length).Select(_ => (float)random.Next(Words))], rows, Length);

    /// <summary>Heads and the two layers after them split, the table kept in pieces in the computer's memory.</summary>
    private static Placement SplitGpt2(Mesh mesh, Direction data, Direction model)
        => Placement.For<Gpt2>(mesh, (p, net) =>
        {
            p.Rows(data);
            foreach (var block in net.Blocks)
            {
                p.Split(block.Attention, Shard.Heads, model);
                p.Split(block.Wide, Shard.Outputs, model);
                p.Split(block.Back, Shard.Inputs, model);
            }
            // Cut by its columns, which both the looking up and the last product can take.
            p.Weights(net.Table).Store(data, Memory.Host);
        });

    // Without the bias of the keys: it adds the same to every score of a query, which softmax takes out again, so its
    // gradient is nothing but the error of rounding, and Adam moves it by that.
    private static float[] Numbers(Module network)
        => [.. network.Numbers().Where(n => !n.Name.EndsWith("keyBias", StringComparison.Ordinal)).SelectMany(n => n.Stored.Data!)];

    /// <summary>The losses of some updates, the scores for one batch afterwards, and the weights.</summary>
    private static (float[] Losses, float[] After) Train(int devices, Devices? chosen = null)
    {
        var network = NewGpt2();
        PlacementMap on = Placement.OneDevice;
        if (devices > 1)
        {
            int sharing = devices == 4 ? 2 : 1;
            var mesh = Mesh.Over(chosen ?? Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
            on = SplitGpt2(mesh, data, model).Of(network);
        }
        var adam = new Adam(0.01f);
        var learn = new Step(
            x =>
            {
                var difference = network.Forward(x[0]) - x[1];
                var loss = Mean(difference * difference);
                adam.Update(Gradients.Of(loss));
                return [loss];
            },
            seed: 3, placement: on);
        // In training, so that it keeps no caches; GPT-2 draws no numbers that would differ.
        var look = new Step(x => [network.Forward(x[0])], seed: 3, placement: on);
        var random = new Random(4);
        float[] losses =
        [
            .. Enumerable.Range(0, 4).Select(_ =>
            {
                var ids = Ids(random, 4);
                return learn.Run(ids, new Values(Made.Numbers(random, 4 * Length * Words), 4, Length, Words))[0].Data[0];
            })
        ];
        float[] scores = look.Run(Ids(random, 4))[0].Data;
        return (losses, [.. scores, .. Numbers(network)]);
    }

    [PjrtFact]
    public void Gpt2_SplitByHeads_TrainsAndScoresAsOnOneDevice()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        var one = Train(1);
        Assert.NotEqual(one.Losses[0], one.Losses[^1]);
        foreach (int devices in new[] { 2, 4 }.Where(n => n <= engine.Devices))
        {
            var several = Train(devices);
            Near.Check(one.Losses, several.Losses, 1e-4f, $"{devices} devices, losses");
            Near.Check(one.After, several.After, 1e-3f, $"{devices} devices, after training");
        }
    }

    /// <summary>Needs 4 devices.</summary>
    [PjrtFact]
    public void DevicesChosenByNumber_AreTheOnesThatRun()
    {
        var engine = new PjrtEngine();
        if (engine.Devices < 4)
            return;
        using var used = Engine.Use(engine);
        var one = Train(1);
        var two = Train(2, Devices.Numbered(3, 1));
        Near.Check(one.After, two.After, 1e-3f, "devices 3 and 1");

        var report = new Step(x => [x[0] * 2f], placement: Placement.Rows(Devices.Numbered(3, 1)))
            .Report(new Values(new float[8], 4, 2));
        Assert.Equal([3, 1], report.Devices);
    }

    [PjrtFact]
    public void BlocksOfGpt2_PredictAsOnOneDevice()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        Gpt2Block[] blocks = [new(Width, Heads, 0), new(Width, Heads, 0)];
        var network = new Together(blocks);
        var x = new Values(Made.Numbers(new Random(1), 4 * Length * Width), 4, Length, Width);
        Step Predict(PlacementMap on)
            => new(t => [blocks.Aggregate(t[0], (y, block) => block.Forward(y))], training: false, seed: 1, placement: on);
        var expected = Predict(Placement.OneDevice).Run(x)[0].Data;

        foreach (int devices in new[] { 2, 4 }.Where(n => n <= engine.Devices))
        {
            var mesh = Mesh.Over(Devices.First(devices)).Axis(out var model);
            var placement = Placement.For<Together>(mesh, (p, _) =>
            {
                foreach (var block in blocks)
                {
                    p.Split(block.Attention, Shard.Heads, model);
                    p.Split(block.Wide, Shard.Outputs, model);
                    p.Split(block.Back, Shard.Inputs, model);
                }
            }).Of(network);
            Near.Check(expected, Predict(placement).Run(x)[0].Data, 1e-5f, $"{devices} devices");
        }
    }

    /// <summary>Needs 4 devices: one weight split two ways, and another split one way and stored in pieces the other.</summary>
    [PjrtFact]
    public void TwoDirectionsForWeights_GiveTheNumbersOfOneDevice()
    {
        var engine = new PjrtEngine();
        if (engine.Devices < 4)
            return;
        using var used = Engine.Use(engine);
        var x = new Values(Made.Numbers(new Random(1), 8 * 12), 8, 12);
        var target = new Values(Made.Numbers(new Random(2), 8 * 4), 8, 4);

        float[] Run(bool split)
        {
            Dense wide = new(16), middle = new(16), last = new(4);
            var network = new Together(wide, middle, last);
            PlacementMap on = Placement.OneDevice;
            if (split)
            {
                var mesh = Mesh.Over(Devices.First(4)).Axes(2, 2, out var one, out var two);
                on = Placement.For<Together>(mesh, (p, _) =>
                {
                    p.Split(wide, Shard.Outputs, one);
                    p.Weights(wide).Store(two);
                    p.Split(middle, Shard.Inputs, one);
                    p.Split(middle, Shard.Outputs, two);
                    p.Split(last, Shard.Inputs, two);
                }).Of(network);
            }
            var adam = new Adam(0.05f);
            var learn = new Step(
                t =>
                {
                    var difference = last.Forward(Relu(middle.Forward(Relu(wide.Forward(t[0]))))) - t[1];
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss));
                    return [loss];
                },
                seed: 3, placement: on);
            // Asking first changes nothing of what comes after.
            if (split)
                Assert.True(learn.Report(x, target).Fits);
            float[] losses = [.. Enumerable.Range(0, 4).Select(_ => learn.Run(x, target)[0].Data[0])];
            return [.. losses, .. new Module[] { wide, middle, last }.SelectMany(Numbers)];
        }

        Near.Check(Run(false), Run(true), 1e-4f, "two directions");
    }

    /// <summary>Layers of a user's own: an adapter that follows its weight, and a way of splitting of its own.</summary>
    [PjrtFact]
    public void LayersOfYourOwn_SayHowTheyAreSplit()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        var x = new Values(Made.Numbers(new Random(1), 8 * 12), 8, 12);
        var target = new Values(Made.Numbers(new Random(2), 8 * 6), 8, 6);

        float[] Run(int devices, Shard way)
        {
            var adapted = new LowRankDense(8, 2);
            var experts = new Experts(4, 6);
            var network = new Together(adapted, experts);
            PlacementMap on = Placement.OneDevice;
            if (devices > 1)
            {
                var mesh = Mesh.Over(Devices.First(devices)).Axis(out var model);
                on = Placement.For<Together>(mesh, (p, _) =>
                {
                    p.Split(adapted.Under, way, model);
                    p.Split(experts, Experts.ByExpert, model);
                }).Of(network);
            }
            var adam = new Adam(0.05f);
            var learn = new Step(
                t =>
                {
                    var difference = experts.Forward(Relu(adapted.Forward(t[0]))) - t[1];
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss));
                    return [loss];
                },
                seed: 3, placement: on);
            float[] losses = [.. Enumerable.Range(0, 4).Select(_ => learn.Run(x, target)[0].Data[0])];
            if (devices > 1)
            {
                // The adapter's matrix along the split axis is in parts too.
                var follower = learn.Report(x, target).Numbers.First(n => n.Shape.SequenceEqual(way == Shard.Outputs ? [2, 8] : [12, 2]));
                Assert.Equal(way == Shard.Outputs ? [2, 8 / devices] : [12 / devices, 2], follower.Kept);
            }
            return [.. losses, .. Numbers(adapted), .. Numbers(experts)];
        }

        foreach (var way in new[] { Shard.Outputs, Shard.Inputs })
        {
            var one = Run(1, way);
            foreach (int devices in new[] { 2, 4 }.Where(n => n <= engine.Devices))
                Near.Check(one, Run(devices, way), 1e-4f, $"{way}, {devices} devices");
        }
    }

    /// <summary>A fit on a placement, with a validation set, of a network whose predicting steps keep caches.</summary>
    [PjrtFact]
    public void AFit_OfSplitHeads_GivesTheModelOfOneDevice()
    {
        var engine = new PjrtEngine();
        using var used = Engine.Use(engine);
        var random = new Random(1);
        float[][] features = [.. Enumerable.Range(0, 30).Select(_ => Made.Numbers(random, 4))];
        var rows = new InMemoryDataHandle(
            new Schema([new Column("Features", FieldType.Vector<float>(4)), new Column("Amount", FieldType.Scalar<float>())], default),
            new Dictionary<string, Array> { ["Features"] = features, ["Amount"] = features.Select(f => f[0] - 2 * f[1]).ToArray() });
        var reports = new List<PlacementReport>();

        float[] Fit(int devices)
        {
            Placement on = Placement.OneDevice;
            if (devices > 1)
            {
                int sharing = devices == 4 ? 2 : 1;
                var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
                on = Placement.For<Reader>(mesh, (p, net) =>
                {
                    p.Rows(data);
                    p.Split(net.Attention, Shard.Heads, model);
                });
            }
            var learner = ILearner.NeuralNetwork(
                "Amount", () => new Reader(8, 4),
                options: new() { Epochs = 3, Seed = 1, BatchSize = 8, Placement = on, OnPlacement = reports.Add });
            var model2 = learner.Fit(rows, rows);
            return [.. ((NetworkParameters)model2.Parameters).Weights.OrderBy(w => w.Key).SelectMany(w => w.Value)];
        }

        var one = Fit(1);
        foreach (int devices in new[] { 2, 4 }.Where(n => n <= engine.Devices))
        {
            reports.Clear();
            Near.Check(one, Fit(devices), 1e-4f, $"{devices} devices");
            Assert.Equal(devices, Assert.Single(reports).Devices.Count);
        }
    }

    [PjrtFact]
    public void APlacement_IsData_ThatIsPrintedSavedComparedAndChanged()
    {
        var mesh = Mesh.Over(Devices.All).Axes(2, 2, out var data, out var model);
        var network = NewGpt2();
        var map = SplitGpt2(mesh, data, model).Of(network);
        Assert.Contains("mesh 2x2 over all", map.ToString());
        Assert.Contains("split blocks[1].attention by heads along 1", map.ToString());
        Assert.Contains("store table in host along 0", map.ToString());

        Assert.Equal(map, PlacementMap.Parse(map.ToString()));
        string path = Path.Combine(_folder, "gpt2.placement");
        map.Save(path);
        Assert.Equal(map, PlacementMap.Load(path));
        // A loaded one fits another network of the same class and settings, and no other.
        Assert.Equal(map, PlacementMap.Load(path).Of(NewGpt2()));
        var other = Assert.Throws<ArgumentException>(() => PlacementMap.Load(path).Of(new Gpt2(Words, Length, Width, 3, Heads)));
        Assert.Contains("other settings", other.Message);

        var without = map.Without("blocks[1]");
        Assert.NotEqual(map, without);
        Assert.DoesNotContain("blocks[1]", without.ToString());
        Assert.Contains("blocks[0]", without.ToString());
        var changed = without.Change(network, (p, net) =>
        {
            p.Split(net.Blocks[1].Attention, Shard.Heads, model);
            p.Split(net.Blocks[1].Wide, Shard.Outputs, model);
            p.Split(net.Blocks[1].Back, Shard.Inputs, model);
        });
        Assert.Equal(map, changed);
        Assert.Equal(PlacementMap.Parse(Placement.OneDevice.ToString()), Placement.OneDevice);
    }

    [PjrtFact]
    public void WhatCannotBeSaid_IsRefused_WithWhatToChange()
    {
        var mesh = Mesh.Over(Devices.First(4)).Axes(2, 2, out var data, out var model);
        var network = NewGpt2();
        string Refused<T>(Action<Placing, Gpt2> place) where T : Exception
            => Assert.Throws<T>(() => Placement.For<Gpt2>(mesh, place).Of(network)).Message;

        // One weight that two layers use has one placement.
        Assert.Contains("disagree", Refused<ArgumentException>((p, net) =>
        {
            p.Rows(data);
            p.Split(net.Table, 0, model);
            p.Split(net.Table, 1, model);
        }));
        Assert.Contains("two memories", Refused<ArgumentException>((p, net) =>
        {
            p.Rows(data);
            p.Weights(net.Table).Store(Memory.Host);
            p.Weights(net).Store(model, Memory.Device);
        }));
        Assert.Contains("shares the rows", Refused<ArgumentException>((p, net) =>
        {
            p.Rows(data);
            p.Split(net.Blocks[0].Wide, Shard.Outputs, data);
        }));
        Assert.Contains("Nothing is placed along direction 1", Refused<ArgumentException>((p, _) => p.Rows(data)));
        Assert.Contains("It has: heads", Refused<ArgumentException>((p, net) =>
        {
            p.Rows(data);
            p.Split(net.Blocks[0].Attention, Shard.Outputs, model);
        }));
        Assert.Contains("not built", Refused<NotSupportedException>((p, net) =>
        {
            p.Rows(data);
            p.Split(net.Positions, Shard.Positions, model);
        }));
        Assert.Contains("not built", Refused<NotSupportedException>((p, net) => p.Recompute(net.Blocks[0])));
        Assert.Contains("not a part", Refused<ArgumentException>((p, _) => p.Split(new Dense(2), Shard.Outputs, model)));

        Mesh.Over(Devices.First(2)).Axis(out var elsewhere);
        Assert.Contains("Take directions from that mesh",
            Refused<ArgumentException>((p, net) => p.Split(net.Blocks[0].Attention, Shard.Heads, elsewhere)));

        // A step does not know which network it runs.
        Assert.Contains("placement.Of", Assert.Throws<ArgumentException>(
            () => new Step(x => x, placement: SplitGpt2(mesh, data, model))).Message);
    }

    [PjrtFact]
    public void WhatCannotRun_IsRefused_BeforeAnythingRuns()
    {
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);
        var two = Mesh.Over(Devices.First(2)).Axis(out var model);
        var ids = Ids(new Random(1), 2);

        // Looking up in a table that is split by its words would put it together for every look.
        var words = new Embedding(Words, 8);
        var byWords = Placement.For<Embedding>(two, (p, net) => p.Split(net.Table, 0, model)).Of(words);
        var whole = Assert.Throws<ArgumentException>(
            () => new Step(x => [words.Forward(x[0])], training: false, placement: byWords).Run(ids));
        Assert.Contains("needs it whole", whole.Message);

        // Text written bit by bit keeps caches, which are not built for several devices.
        var network = NewGpt2();
        var mesh = Mesh.Over(Devices.First(2)).Axis(out var heads);
        var split = Placement.For<Gpt2>(mesh, (p, net) => p.Split(net.Blocks[0].Attention, Shard.Heads, heads)).Of(network);
        var written = Assert.Throws<NotSupportedException>(
            () => new Step(x => [network.Forward(x[0])], training: false, placement: split).Run(ids));
        Assert.Contains("not built", written.Message);

        // Of 24 numbers in 8 bits, cut at multiples of 32 and of the 8 of a head, one device would have all.
        var attention = new MultiHeadAttention(3);
        var x = new Values(Made.Numbers(new Random(1), 2 * 4 * 24), 2, 4, 24);
        new Step(t => [attention.Forward(t[0])], training: false, placement: Placement.OneDevice).Run(x);
        attention.Shrink(WeightFormat.Int8);
        var byHeads = Placement.For<MultiHeadAttention>(two, (p, net) => p.Split(net, Shard.Heads, model)).Of(attention);
        var all = Assert.Throws<ArgumentException>(
            () => new Step(t => [attention.Forward(t[0])], training: false, placement: byHeads).Run(x));
        Assert.Contains("multiple of 24", all.Message);

        // An engine with one device.
        using var alone = Engine.Use(new CpuEngine());
        var none = Assert.Throws<ArgumentException>(
            () => new Step(t => [t[0] * 2f], placement: Placement.Rows(Devices.First(2))).Run(x));
        Assert.Contains("2 devices were asked for", none.Message);
        var four = Mesh.Over(Devices.All).Axes(2, 2, out var data, out var weights);
        var dense = new Dense(2);
        var meshed = Placement.For<Dense>(four, (p, net) =>
        {
            p.Rows(data);
            p.Split(net, Shard.Outputs, weights);
        }).Of(dense);
        var one = Assert.Throws<ArgumentException>(
            () => new Step(t => [dense.Forward(t[0])], placement: meshed).Report(new Values(new float[8], 4, 2)));
        Assert.Contains("Make the mesh smaller", one.Message);
    }

    [PjrtFact]
    public void TheReport_SaysWhatEachDeviceHolds_AndWhatDoesNotFit()
    {
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);
        var x = new Values(Made.Numbers(new Random(1), 16 * 4), 16, 4);
        var layer = new Dense(8);
        var mesh = Mesh.Over(Devices.First(2)).Axis(out var model);
        var split = Placement.For<Dense>(mesh, (p, net) => p.Split(net, Shard.Outputs, model)).Of(layer);
        var step = new Step(t => [layer.Forward(t[0])], training: false, placement: split);

        var report = step.Report(x);
        // Nothing was made or changed.
        Assert.False(layer.Weights.HasNumbers);
        // Half of the 4 by 8 matrix and of the 8 biases, in floats.
        Assert.Equal((4 * 4 + 4) * 4, report.WeightBytes);
        Assert.Equal(16 * 4 * 4, report.InputBytes);
        // The other half of the 16 by 8 that come out.
        Assert.Equal(16 * 4 * 4, report.MovedBytes);
        Assert.Contains(report.Numbers, n => n.Kept.SequenceEqual([4, 4]));
        Assert.True(report.Fits, report.ToString());
        // A GPU says how much memory it has, and the CPU plugin does not.
        Assert.Equal(engine.MemoryLimit(0), report.DeviceLimit);

        using var small = Engine.Use(new PjrtEngine { Limit = 100 });
        var tooMuch = step.Report(x);
        Assert.False(tooMuch.Fits);
        Assert.Contains("Does not fit", tooMuch.ToString());
        Assert.Contains("has 100", Assert.Throws<InvalidOperationException>(() => step.Run(x)).Message);
    }
}
