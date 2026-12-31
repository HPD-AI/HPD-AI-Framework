namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// What saves a device's memory: weights kept in the computer's memory that come to the device in turns, weights in pieces
/// that are put together for each use alone, and parts of a network that are computed again. The numbers stay those of one
/// device that keeps everything.
/// </summary>
public sealed class OffloadAndRecomputeTests
{
    private const int Width = 192, Layers = 6;

    private static Module[] Tower() => [.. Enumerable.Range(0, Layers).Select(_ => (Module)new Dense(Width))];

    /// <summary>Trains a tower of layers, and predicts with it frozen; what its buffers took at the most, and what came out.</summary>
    private static (float[] Numbers, long Training, long Predicting, int Turns) Train(Memory memory, long window)
    {
        var engine = new PjrtEngine { HostWindow = window };
        using var used = Engine.Use(engine);
        var layers = Tower();
        var network = new Together(layers);
        Tensor Forward(Tensor x) => layers.Aggregate(x, (h, layer) => Tanh(((Dense)layer).Forward(h)));
        var mesh = Mesh.Over(Devices.First(1)).Axis(out var one);
        var placement = Placement.For<Together>(mesh, (p, _) =>
        {
            p.Rows(one);
            foreach (var layer in layers)
                p.Weights(layer).Store(memory);
        }).Of(network);
        var adam = new Adam(0.01f);
        var learn = new Step(
            x =>
            {
                var difference = Forward(x[0]) - x[1];
                var loss = Mean(difference * difference);
                adam.Update(Gradients.Of(loss));
                return [loss];
            },
            seed: 3, placement: placement);
        Values x = new(Made.Numbers(new Random(1), 4 * Width), 4, Width), y = new(Made.Numbers(new Random(2), 4 * Width), 4, Width);
        var given = new List<float>();
        int turns = learn.Report(x, y).Stretches;
        // The first run also moves the numbers to where they are kept.
        learn.Run(x, y);
        var (meter, stop) = engine.Measure();
        long training, predicting;
        using (stop)
        {
            // What was there before counting began is not counted, so weights that stay on the device are added.
            for (int i = 0; i < 3; i++)
                given.Add(learn.Run(x, y)[0].Data[0]);
            training = meter.Most;
        }
        given.AddRange(layers.SelectMany(l => l.Numbers()).SelectMany(n => n.Stored.Data!));
        var look = new Step(t => [Forward(t[0])], training: false, placement: placement);
        given.AddRange(look.Run(x)[0].Data);
        (meter, stop) = engine.Measure();
        using (stop)
        {
            given.AddRange(look.Run(x)[0].Data);
            predicting = meter.Most;
        }
        return ([.. given], training, predicting, turns);
    }

    [PjrtFact]
    public void WeightsInTheComputersMemory_AreOnTheDeviceInTurnsOnly_TrainingAndPredicting()
    {
        // The matrices and biases of the tower, and Adam's two memories of each.
        const long weights = Layers * (Width * Width + Width) * sizeof(float);
        var there = Train(Memory.Device, 0);
        var away = Train(Memory.Host, 0);

        Near.Check(there.Numbers, away.Numbers, 1e-4f, "numbers");
        Assert.True(away.Turns > 2, $"{away.Turns} stretches");
        // Device buffers: without the window, every weight is there for the whole run.
        var whole = Train(Memory.Host, long.MaxValue);
        Assert.Equal(1, whole.Turns);
        Assert.True(away.Training < whole.Training / 2, $"training {away.Training} against {whole.Training} bytes; weights {weights}");
        Assert.True(away.Predicting < whole.Predicting / 2, $"predicting {away.Predicting} against {whole.Predicting} bytes");
    }

    /// <summary>Weights in 8 bits are frozen: the engine keeps them itself, where the placement says.</summary>
    [PjrtFact]
    public void FrozenWeightsInTheComputersMemory_ComeToTheDeviceInTurnsToo()
    {
        var engine = new PjrtEngine { HostWindow = 0 };
        using var used = Engine.Use(engine);
        var layers = Tower();
        var network = new Together(layers);
        Tensor Forward(Tensor x) => layers.Aggregate(x, (h, layer) => Tanh(((Dense)layer).Forward(h)));
        var x = new Values(Made.Numbers(new Random(1), 4 * Width), 4, Width);
        new Step(t => [Forward(t[0])], training: false, placement: Placement.OneDevice).Run(x);
        foreach (Dense layer in layers)
            layer.Shrink(WeightFormat.Int8);
        var mesh = Mesh.Over(Devices.First(1)).Axis(out _);
        var away = Placement.For<Together>(mesh, (p, _) =>
        {
            foreach (var layer in layers)
                p.Weights(layer).Store(Memory.Host);
        }).Of(network);
        var there = new Step(t => [Forward(t[0])], training: false, placement: Placement.OneDevice);
        var look = new Step(t => [Forward(t[0])], training: false, placement: away);

        Assert.True(look.Report(x).Stretches > 1);
        Near.Check(there.Run(x)[0].Data, look.Run(x)[0].Data, 1e-5f, "numbers");
        var (meter, stop) = engine.Measure();
        using (stop)
            look.Run(x);
        // One layer's matrix in floats and what goes between, not those of all six.
        Assert.InRange(meter.Most, 1, 3L * Width * Width * sizeof(float));
    }

    [Fact]
    public void WhatIsRecomputed_IsALineOfTheMap()
    {
        var network = new Together(Tower());
        var mesh = Mesh.Over(Devices.First(1)).Axis(out _);
        var map = Placement.For<Together>(mesh, (p, net) =>
        {
            p.Recompute(net);
            p.Recompute(net);
        }).Of(network);

        Assert.Single(map.Rules);
        Assert.Contains("recompute .", map.ToString());
        Assert.Equal(map, PlacementMap.Parse(map.ToString()));
        Assert.Empty(map.Without("").Rules);
    }

    [Fact]
    public void TheStretches_NeverHaveMoreHostWeights_ThanTheWindow()
    {
        Tensor x = new(Op.Input, [4, 8]);
        Tensor[] w = [.. Enumerable.Range(0, 5).Select(_ => new Tensor(Op.Weight, [8, 8]))];
        var h = w.Aggregate(x, (h, weight) => Tanh(MatMul(h, weight)));
        var loss = Sum(h);
        var gradients = Gradients.Core(loss, [.. w]);
        var graph = new Graph([x], [loss], w, [.. w.Select((weight, i) => new Update(i, weight - gradients[weight] * 0.1f))]);
        const long one = 8 * 8 * sizeof(float);

        var stretches = Stretch.Cut(graph, [true, true, true, true, true], 2 * one)!;

        Assert.All(stretches, s => Assert.InRange(s.Takes.Count(w.Contains), 0, 2));
        // Every step is in one of them, or is made again in several.
        Assert.All(graph.Steps.Where(t => t.Op == Op.MatMul), step => Assert.Single(stretches, s => s.Steps.Contains(step)));
        // And with room for all there is nothing to cut.
        Assert.Null(Stretch.Cut(graph, [true, true, true, true, true], 5 * one));
        Assert.Null(Stretch.Cut(graph, [false, false, false, false, false], 0));
    }

    [Fact]
    public void AWeightInPieces_IsPutTogetherForEachUse_AndNotHeldInBetween()
    {
        Tensor x = new(Op.Input, [8, 6]), w = new(Op.Weight, [6, 6]), v = new(Op.Weight, [6, 6]);
        var loss = Sum(Tanh(MatMul(Tanh(MatMul(x, w)), v)));
        var gradients = Gradients.Core(loss, [w, v]);
        var graph = new Graph([x], [loss], [w, v], [new(0, w - gradients[w]), new(1, v - gradients[v])]);

        var apart = Recomputing.Apply(graph, new HashSet<Module>(), [true, true]);
        var mesh = new Mesh(2, 1);
        var (plan, _, _) = Planner.Plan(
            apart, mesh, [Role.Rows],
            [new Home(Pieces: [new(0, 0)]).On(w, mesh, used: true), new Home(Pieces: [new(0, 0)]).On(v, mesh, used: true)]);

        // The last weight is read by the product alone on the way forward and back, and the first too: one move for the
        // forward use and one more of its own for each backward use, none of which is one value kept for both.
        var gathers = plan.Steps.Where(s => s.Op == Op.Move && s.Moving!.From[0].Holds == Holds.Split && s.Moving.To.IsWhole).ToArray();
        foreach (var weight in plan.Weights)
        {
            var of = gathers.Where(g => Leaf(g) == weight).ToArray();
            foreach (var move in of)
                Assert.All(
                    plan.Steps.Where(s => s.Inputs.Contains(move) && s.Op == Op.MatMul).Select(s => s.IsBackward).Distinct().Skip(1),
                    _ => Assert.Fail("One whole copy is read forward and backward."));
        }
        // v is read forward, and backward for the gradient of what came into it.
        Assert.Equal(2, gathers.Count(g => Leaf(g) == plan.Weights[1]));

        static Tensor Leaf(Tensor t) => t.Inputs.Length == 0 ? t : Leaf(t.Inputs[0]);
    }

    [PjrtFact]
    public void AWholeCopy_DoesNotStayBesideItsPieces()
    {
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);
        var layer = new Dense(16);
        var x = new Values(Made.Numbers(new Random(1), 8 * 8), 8, 8);
        new Step(t => [layer.Forward(t[0])], training: false, placement: Placement.OneDevice).Run(x);
        var mesh = Mesh.Over(Devices.First(2)).Axis(out var all);
        var pieces = Placement.For<Dense>(mesh, (p, net) =>
        {
            p.Rows(all);
            p.Weights(net).Store(all);
        }).Of(layer);

        new Step(t => [layer.Forward(t[0])], training: false, placement: pieces).Run(x);

        var held = (PjrtHeld)layer.Weights.Value!;
        Assert.Equal([held.Length / 2, held.Length / 2], held.Kept.Take(2));
    }

    private const int Words = 30, Length = 8, Heads = 4;

    private static (float[] Losses, float[] After) Gpt(int devices, bool recompute)
    {
        var network = new Gpt2(Words, Length, 16, 2, Heads);
        var drop = new Dropout(0.2f);
        PlacementMap on = Placement.OneDevice;
        if (devices > 1 || recompute)
        {
            int sharing = devices == 4 ? 2 : 1;
            var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
            on = Placement.For<Gpt2>(mesh, (p, net) =>
            {
                p.Rows(data);
                foreach (var block in net.Blocks)
                {
                    if (devices > 1)
                    {
                        p.Split(block.Attention, Shard.Heads, model);
                        p.Split(block.Wide, Shard.Outputs, model);
                        p.Split(block.Back, Shard.Inputs, model);
                        p.Weights(block).Store(data, Memory.Host);
                    }
                    if (recompute)
                    {
                        p.Recompute(block);
                        p.Recompute(block.Attention);
                    }
                }
            }).Of(network);
        }
        var adam = new Adam(0.01f);
        var learn = new Step(
            x =>
            {
                var difference = drop.Forward(network.Forward(x[0])) - x[1];
                var loss = Mean(difference * difference);
                adam.Update(Gradients.Of(loss));
                return [loss];
            },
            seed: 3, placement: on);
        var random = new Random(4);
        float[] losses =
        [
            .. Enumerable.Range(0, 3).Select(_ =>
            {
                var ids = new Values([.. Enumerable.Range(0, 4 * Length).Select(_ => (float)random.Next(Words))], 4, Length);
                return learn.Run(ids, new Values(Made.Numbers(random, 4 * Length * Words), 4, Length, Words))[0].Data[0];
            })
        ];
        // The bias of the keys is moved by the error of rounding alone.
        return (losses,
            [.. network.Numbers().Where(n => !n.Name.EndsWith("keyBias", StringComparison.Ordinal)).SelectMany(n => n.Stored.Data!)]);
    }

    [PjrtFact]
    public void Recomputing_GivesTheSameNumbers_AlsoOnSplitsWithWeightsInTurns()
    {
        var engine = new PjrtEngine { HostWindow = 0 };
        using var used = Engine.Use(engine);
        var kept = Gpt(1, recompute: false);
        foreach (int devices in new[] { 1, 2, 4 }.Where(n => n <= engine.Devices))
        {
            var again = Gpt(devices, recompute: true);
            Near.Check(kept.Losses, again.Losses, 1e-4f, $"{devices} devices, losses");
            Near.Check(kept.After, again.After, 1e-3f, $"{devices} devices, after training");
        }
    }

    /// <summary>What a compiler must not do: take the second computing for the first. It is told to wait in the program.</summary>
    [PjrtFact]
    public void WhatIsComputedAgain_WaitsForItsGradient_InTheProgramOfXla()
    {
        var layer = new MultiHeadAttention(2);
        var last = new Dense(3);
        using var recording = new Recording(training: true);
        var x = new Tensor(Op.Input, [2, 4, 8]);
        var loss = Sum(last.Forward(layer.Forward(x)));
        var leaves = new Module[] { layer, last }.SelectMany(l => l.Numbers()).Select(n => n.Stored.Leaf!).ToArray();
        var gradients = Gradients.Core(loss, [.. leaves]);
        var graph = new Graph([x], [loss, .. gradients.Values], leaves, []);

        var after = Recomputing.Apply(graph, new HashSet<Module>([layer], ReferenceEqualityComparer.Instance));

        Assert.Contains(after.Steps, t => t.Op == Op.Reshape && t.Inputs.Length > 1);
    }
}
