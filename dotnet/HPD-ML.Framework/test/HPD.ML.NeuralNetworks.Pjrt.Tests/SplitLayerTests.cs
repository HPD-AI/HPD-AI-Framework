namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// Attention split by heads and convolution split by channels: trained and predicted on several devices, they give the
/// numbers of one. Three devices and four need a plugin that offers them.
/// </summary>
public sealed class SplitLayerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-split-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static int[] Counts(IEngine engine) => [.. new[] { 2, 3, 4 }.Where(n => n <= engine.Devices)];

    /// <summary>
    /// Changes a weight by its gradients and nothing else. With Adam a gradient that is only rounding, as that of the
    /// bias of the keys or of a bias before BatchNorm, makes steps of full size, in another direction on every number of
    /// devices.
    /// </summary>
    private sealed class Momentum() : Optimizer(0.05f)
    {
        protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        {
            var direction = memory["direction"] = memory["direction"] * 0.9f + gradient;
            return weight - direction * 0.05f;
        }
    }

    /// <summary>The weights that a split by heads cuts.</summary>
    private static Stored[] ByHeads(MultiHeadAttention a)
        => [.. new Stored?[] { a.Query, a.QueryBias, a.Key, a.KeyBias, a.Value, a.ValueBias, a.Output }.OfType<Stored>()];

    /// <summary>That no device keeps all of these, which have a part for each of 2 devices or more.</summary>
    private static void KeptInParts(params Stored[] parts)
    {
        foreach (var stored in parts)
            Assert.All(((PjrtHeld)stored.Value!).Kept, kept => Assert.True(kept < stored.Leaf!.Length, $"{stored.Leaf}: {kept}"));
    }

    private static float[] Numbers(params Module[] layers) => [.. layers.SelectMany(l => l.Numbers()).SelectMany(n => n.Stored.Data!)];

    [Theory]
    // Heads that 2 and 3 devices can and cannot share evenly, and fewer heads than devices. With 4, the rows are shared
    // by 2 and the heads by 2.
    [InlineData(6, false, false, false)]
    [InlineData(4, true, false, false)]
    [InlineData(3, true, false, false)]
    [InlineData(2, false, false, false)]
    [InlineData(1, false, false, false)]
    // Weights of -1, 0 and 1.
    [InlineData(3, false, true, false)]
    [InlineData(6, true, true, false)]
    // Attention a few queries at a time.
    [InlineData(3, true, false, true)]
    public void Attention_SplitByHeads_Trains(int heads, bool causal, bool ternary, bool long_)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);
        if (long_)
            Tensor.SharesAtOnceHere = 40;
        try
        {
            (float[] Losses, float[] After) Train(int devices)
            {
                // A layer before it, so that the gradient for what goes in matters too.
                var before = new Dense(12);
                var attention = new MultiHeadAttention(heads, causal, bias: true, ternary: ternary);
                var last = new Dense(3);
                Tensor Network(Tensor x) => last.Forward(attention.Forward(before.Forward(x)));
                Optimizer made = new Momentum();
                var on = Together.Split(devices, [before, attention, last], (p, model) => p.Split(attention, Shard.Heads, model));
                var learn = new Step(
                    x =>
                    {
                        var difference = Network(x[0]) - x[1];
                        var loss = Mean(difference * difference);
                        made.Update(Gradients.Of(loss), clipTotal: 0.5f);
                        return [loss];
                    },
                    seed: 3, placement: on);
                var look = new Step(x => [Network(x[0])], training: false, placement: on);
                var random = new Random(4);
                float[] losses =
                [
                    .. Enumerable.Range(0, 5).Select(_ => (float)learn.Run(
                        new Values(Made.Numbers(random, 8 * 5 * 7), 8, 5, 7), new Values(Made.Numbers(random, 8 * 5 * 3), 8, 5, 3))[0])
                ];
                float[] outputs = look.Run(new Values(Made.Numbers(random, 7 * 5 * 7), 7, 5, 7))[0].Data;
                if (devices > 1 && heads > 1)
                    KeptInParts(ByHeads(attention));
                return (losses, [.. outputs, .. Numbers(before, attention, last)]);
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
        finally
        {
            Tensor.SharesAtOnceHere = null;
        }
    }

    [Theory]
    [InlineData(WeightFormat.Int8, 3)]
    [InlineData(WeightFormat.Int4, 6)]
    [InlineData(WeightFormat.Float, 4)]
    public void Attention_SplitByHeads_Predicts(WeightFormat format, int heads)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);
        // Three blocks of 32 numbers, which a part of a matrix in 8 or 4 bits begins with one of, as with a head.
        const int width = 96;
        var inputs = new Values(Made.Numbers(new Random(1), 3 * 5 * width), 3, 5, width);

        MultiHeadAttention Layer()
        {
            var layer = new MultiHeadAttention(heads, causal: true, bias: true);
            new Step(x => [layer.Forward(x[0])], training: false, seed: 2, placement: Placement.OneDevice).Run(inputs);
            if (format != WeightFormat.Float)
                layer.Shrink(format);
            return layer;
        }

        var expected = new Step(x => [Layer().Forward(x[0])], training: false, placement: Placement.OneDevice).Run(inputs)[0].Data;
        foreach (int devices in Counts(engine))
        {
            var layer = Layer();
            var placement = Together.Split(devices, [layer], (p, model) => p.Split(layer, Shard.Heads, model));
            var actual = new Step(x => [layer.Forward(x[0])], training: false, placement: placement).Run(inputs)[0].Data;
            Near.Check(expected, actual, 1e-4f, $"{devices} devices");

            // A file says nothing about how it was shared.
            string path = Path.Combine(_folder, $"{devices}");
            layer.Save(path);
            var loaded = Module.Load<MultiHeadAttention>(path);
            Assert.Equal(expected, new Step(x => [loaded.Forward(x[0])], training: false, placement: Placement.OneDevice).Run(inputs)[0].Data);
        }
    }

    [Theory]
    [InlineData(3, 2, "0|8|12")]
    [InlineData(6, 4, "0|4|8|10|12")]
    [InlineData(3, 4, "0|4|8|12|12")]
    public void ASplitOfAnAxisOfBlocks_FallsBetweenThem(int heads, int devices, string expected)
    {
        var weight = new Tensor(Op.Weight, [12, 12]);
        var mesh = new Mesh(1, devices);
        var cut = new Home(Split: [new(Mesh.Model, 1)]).On(weight, mesh, used: true, new(1, heads)).Stored[Mesh.Model].Cut!;
        Assert.Equal(expected, cut.ToString());
        // Along the other axis there are no blocks to keep whole.
        Assert.Equal(
            Cut.Of(12, devices).ToString(),
            new Home(Split: [new(Mesh.Model, 0)]).On(weight, mesh, used: true, new(1, heads)).Stored[Mesh.Model].Cut!.ToString());
        // A matrix in 8 bits begins where both a block of it and a head do.
        var small = new Tensor(Op.Weight, [96, 96]) { Type = ElementType.Int8 };
        var both = new Home(Split: [new(Mesh.Model, 1)]).On(small, new Mesh(1, 2), used: true, new(1, 6)).Stored[Mesh.Model].Cut!;
        Assert.Equal("0|64|96", both.ToString());
    }

    /// <summary>With heads split, no weight and nothing computed from one is put together again.</summary>
    [Fact]
    public void ThePlan_OfSplitHeads_PutsNothingTogether_ButTheSum()
    {
        Tensor x = new(Op.Input, [8, 5, 12]), query = new(Op.Weight, [12, 12]), key = new(Op.Weight, [12, 12]),
            value = new(Op.Weight, [12, 12]), output = new(Op.Weight, [12, 12]);
        Tensor Heads(Tensor w) => Permute(Reshape(MatMul(x, w), 8, 5, 3, 4), 0, 2, 1, 3);
        var seen = Attend(Heads(query), Heads(key), Heads(value));
        var loss = Sum(MatMul(Reshape(Permute(seen, 0, 2, 1, 3), 8, 5, 12), output));
        Tensor[] weights = [query, key, value, output];
        var gradients = Gradients.Core(loss, [.. weights]);
        var graph = new Graph([x], [loss], weights, [.. weights.Select((w, i) => new Update(i, w - gradients[w] * 0.1f))]);
        var mesh = new Mesh(1, 2);
        Placed[] placed =
        [
            .. weights.Select((w, i) => new Home(Split: [new(Mesh.Model, i < 3 ? 1 : 0)]).On(w, mesh, used: true, new(i < 3 ? 1 : 0, 3)))
        ];
        var (plan, _, _) = Planner.Plan(graph, mesh, [Role.Rows], placed);

        Assert.DoesNotContain(plan.Steps, s => s.Op == Op.Move && s.Moving!.From[Mesh.Model].Holds == Holds.Split);
        Assert.Equal([8, 2, 5, 4], Assert.Single(plan.Steps, s => s.Op == Op.Attend).Sizes);
    }

    [Theory]
    // By what comes out of each convolution: 6 filters, 9 in 3 groups, 9 of which each has its own channel, and 5.
    [InlineData("out", "group", "adam")]
    [InlineData("out", "batch", "own")]
    [InlineData("out", "group", "muon")]
    // By what goes in, where there is such a split: 3 channels of the picture, and 9 of the last convolution.
    [InlineData("in", "group", "adam")]
    // One after another, so that the second takes what the first left on each device.
    [InlineData("out, then in", "batch", "own")]
    [InlineData("out, then in", "group", "muon")]
    [InlineData("out", "batch", "sgd")]
    [InlineData("out, then in", "group", "sgd")]
    public void Convolutions_SplitByChannels_Train(string how, string norm, string optimizer)
    {
        if (PjrtTests.Missing() is not null)
            return;
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);

        (float[] Losses, float[] After) Train(int devices)
        {
            var first = new Conv2D(6);
            var grouped = new Conv2D(9, groups: 3);
            var depthwise = new Conv2D(9, stride: 2, groups: 9);
            var lastOne = new Conv2D(5, dilation: 2);
            var groupNorm = new GroupNorm(3);
            var batchNorm = new BatchNorm();
            var last = new Dense(3);
            Tensor Network(Tensor x)
            {
                var y = first.Forward(x);
                y = Relu(norm == "batch" ? batchNorm.Forward(y) : groupNorm.Forward(y));
                y = Tanh(grouped.Forward(MaxPool(y, 2)));
                y = Tanh(depthwise.Forward(y));
                y = AveragePool(lastOne.Forward(y), 2);
                return last.Forward(Reshape(y, x.Shape[0], -1));
            }

            Module even = norm == "batch" ? batchNorm : groupNorm;
            var on = Together.Split(devices, [first, grouped, depthwise, lastOne, even, last], (p, model) =>
            {
                if (how == "out")
                {
                    foreach (var convolution in new[] { first, grouped, depthwise, lastOne })
                        p.Split(convolution, Shard.Outputs, model);
                    p.Split(even, Shard.Channels, model);
                }
                else if (how == "in")
                {
                    p.Split(first, Shard.Inputs, model);
                    p.Split(lastOne, Shard.Inputs, model);
                }
                else
                {
                    p.Split(first, Shard.Outputs, model);
                    p.Split(lastOne, Shard.Inputs, model);
                }
            });
            Optimizer made = optimizer switch
            {
                "adam" => new Adam(0.01f),
                "muon" => new Muon(0.01f),
                "sgd" => new Sgd(0.05f, momentum: 0.9f),
                _ => new Momentum()
            };
            var learn = new Step(
                x =>
                {
                    var difference = Network(x[0]) - x[1];
                    var loss = Mean(difference * difference);
                    made.Update(Gradients.Of(loss), clipTotal: 0.5f);
                    return [loss];
                },
                seed: 3, placement: on);
            var look = new Step(x => [Network(x[0])], training: false, placement: on);
            var random = new Random(4);
            var losses = new List<float>();
            for (int run = 0; run < 5; run++)
            {
                int rows = run == 3 ? 6 : 8;
                losses.Add(learn.Run(
                    new Values(Made.Numbers(random, rows * 3 * 8 * 8), rows, 3, 8, 8), new Values(Made.Numbers(random, rows * 3), rows, 3))[0]);
            }
            float[] outputs = look.Run(new Values(Made.Numbers(random, 7 * 3 * 8 * 8), 7, 3, 8, 8))[0].Data;
            if (devices > 1)
                KeptInParts(how == "in" ? [first.Weights] : [first.Weights, first.Bias]);
            Module[] layers = [first, grouped, depthwise, lastOne, norm == "batch" ? batchNorm : groupNorm, last];
            return ([.. losses], [.. outputs, .. Numbers(layers)]);
        }

        var one = Train(1);
        Assert.NotEqual(one.Losses[0], one.Losses[^1]);
        foreach (int devices in Counts(engine))
        {
            var several = Train(devices);
            Near.Check(one.Losses, several.Losses, 1e-4f, $"{devices} devices, losses");
            Near.Check(one.After, several.After, 2e-3f, $"{devices} devices, after training");
        }
    }

    /// <summary>With groups split, each device runs its groups, and no channels move but those cut at the start.</summary>
    [Fact]
    public void ThePlan_OfSplitGroups_RunsSomeGroupsOnEach()
    {
        Tensor x = new(Op.Input, [8, 6, 4, 4]), w = new(Op.Weight, [9, 2, 3, 3]);
        var seen = Conv(x, w, padding: 1, groups: 3);
        var loss = Sum(seen * seen);
        var gradient = Gradients.Core(loss, [w])[w];
        var graph = new Graph([x], [loss], [w], [new(0, w - gradient * 0.1f)]);
        var mesh = new Mesh(1, 2);
        var (plan, _, _) = Planner.Plan(graph, mesh, [Role.Rows], [new Home(Split: [new(Mesh.Model, 0)]).On(w, mesh, used: true, new(0, 3))]);

        // 2 groups of the 3 on each device, one of them padding on the second.
        var conv = Assert.Single(plan.Steps, s => s.Op == Op.Conv);
        Assert.Equal([8, 6, 4, 4], conv.Sizes);
        Assert.Equal([8, 4, 4, 4], conv.Inputs[0].Sizes);
        Assert.Equal(2, conv.Args[3]);
        Assert.Equal(2, Assert.Single(plan.Steps, s => s.Op == Op.ConvWeight).Args[3]);
        Assert.DoesNotContain(plan.Steps, s => s.Op == Op.Move && s.Moving!.From[Mesh.Model].Holds == Holds.Split);
    }
}
