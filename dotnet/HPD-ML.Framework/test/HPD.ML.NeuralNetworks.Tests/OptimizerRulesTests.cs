namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

internal sealed partial class ThreeLayers : Module
{
    private readonly Dense encoder = new(3), middle = new(3), head = new(1);
    private readonly Dropout drop = new(0.1f);

    public Dense Encoder => encoder;
    public Dense Middle => middle;
    public Dense Head => head;
    public Dropout Drop => drop;

    protected override Tensor Compute(Tensor x) => x | encoder | Tanh | middle | Tanh | drop | head;
}

/// <summary>The first two inputs times one weight, and the last two times the other. Both start at 1 or 0.</summary>
internal sealed partial class TwoHalves : Module
{
    private readonly Weight first = new(Start.Zeros), second = new(Start.Zeros);

    public Weight First => first;
    public Weight Second => second;

    protected override Tensor Compute(Tensor x) => x[0..2] * first.Of(2) + x[2..4] * second.Of(2);
}

/// <summary>Different optimizers, or none, for different parts of a network.</summary>
public sealed class OptimizerRulesTests
{
    private static readonly Values[] Batch = [new([1, 2, -1, 0.5f], [2, 2]), new([1, -1], [2, 1])];

    private static Step Training(Module net, Optimizer optimizer, float? clip = null)
        => new(x =>
        {
            var error = net.Forward(x[0]) - x[1];
            var loss = Mean(error * error);
            optimizer.Update(Gradients.Of(loss), clip);
            return [loss];
        });

    private static float[] Of(Weight weight) => weight.Data!;

    private static ThreeLayers Ran(Optimizer? optimizer = null, int times = 1, float? clip = null)
    {
        var net = new ThreeLayers();
        var step = optimizer is null
            ? new Step(x => [net.Forward(x[0])])
            : Training(net, optimizer.Of(net), clip);
        for (int i = 0; i < times; i++)
            step.Run(optimizer is null ? [Batch[0]] : Batch);
        return net;
    }

    [Fact]
    public void EachPartIsChangedByItsOwn_AndFrozenOnesNot()
    {
        var rules = Optimizer.For<ThreeLayers>(new Plain(0.1f), (use, net) =>
        {
            use.With(new Adam(0.2f), net.Middle, net.Head.Bias);
            use.Frozen(net.Encoder);
        });
        var start = Ran();
        var ruled = Ran(rules, times: 3);

        Assert.Equal(Of(start.Encoder.Weights), Of(ruled.Encoder.Weights));
        Assert.Equal(Of(start.Encoder.Bias), Of(ruled.Encoder.Bias));
        Assert.NotEqual(Of(start.Middle.Weights), Of(ruled.Middle.Weights));

        // The first step of each is that of its optimizer alone.
        var once = Ran(rules);
        Assert.Equal(Of(Ran(new Adam(0.2f)).Middle.Weights), Of(once.Middle.Weights));
        Assert.Equal(Of(Ran(new Adam(0.2f)).Head.Bias), Of(once.Head.Bias));
        Assert.Equal(Of(Ran(new Plain(0.1f)).Head.Weights), Of(once.Head.Weights));
    }

    [Fact]
    public void WhatItGaveWhichWeight_CanBeRead()
    {
        var rules = Optimizer.For<ThreeLayers>(new Plain(), (use, net) =>
        {
            use.With(new Adam(0.2f), net.Middle);
            use.Frozen(net.Encoder);
        });
        var net = new ThreeLayers();
        var bound = rules.Of(net);
        Assert.Same(bound, rules.Of(net));
        Assert.Same(bound, bound.Of(net));
        Assert.NotSame(bound, rules.Of(new ThreeLayers()));
        string plain = typeof(Plain).FullName! + " with rate 1, rate 1";
        Assert.Equal(
            [
                "encoder.weights: frozen", "encoder.bias: frozen", $"middle.weights: {Usual("0.2")}",
                $"middle.bias: {Usual("0.2")}", $"head.weights: {plain}", $"head.bias: {plain}"
            ],
            bound.ToString().Split(Environment.NewLine));
        var adam = new Adam();
        Assert.Same(adam, adam.Of(net));
        Assert.Equal(Usual("0.01"), adam.ToString());
    }

    private static string Usual(string rate) => $"Adam with rate {rate}, slow 0.9, decay 0, slowSize 0.999, epsilon 1E-08";

    [Fact]
    public void ClipTotal_IsOfTheGradientsThatAreNotFrozen()
    {
        // A large gradient in a frozen weight must not make the others smaller.
        var net = new TwoHalves();
        var optimizer = Optimizer.For<TwoHalves>(new Plain(), (use, n) => use.Frozen(n.First)).Of(net);
        new Step(x =>
        {
            optimizer.Update(Gradients.Of(Sum(net.Forward(x[0]))), clipTotal: 1);
            return [];
        }).Run(new Values([1000, 1000, 3, 4], [4]));

        Assert.Equal([0, 0], Of(net.First));
        Assert.Equal(-0.6f, Of(net.Second)[0], 1e-6f);
        Assert.Equal(-0.8f, Of(net.Second)[1], 1e-6f);
    }

    [Fact]
    public void ANumberThatIsNotFiniteInAFrozenGradient_SkipsNothing_AndInAnotherEverything()
    {
        var net = new TwoHalves();
        var optimizer = Optimizer.For<TwoHalves>(new Plain(), (use, n) => use.Frozen(n.First)).Of(net);
        var step = new Step(x =>
        {
            optimizer.Update(Gradients.Of(Sum(net.Forward(x[0]))));
            return [];
        });
        step.Run(new Values([float.NaN, 1, 2, 3], [4]));
        Assert.Equal(0, step.Skipped);
        Assert.Equal([-2, -3], Of(net.Second));
        step.Run(new Values([1, 1, float.PositiveInfinity, 3], [4]));
        Assert.Equal(1, step.Skipped);
        Assert.Equal([-2, -3], Of(net.Second));
    }

    [Fact]
    public void AddingUpBatches_WorksOverAllTogether()
    {
        static TwoHalves Run(bool parts)
        {
            var net = new TwoHalves();
            var bound = Optimizer.For<TwoHalves>(new Plain(0.5f), (use, n) => use.With(new Adam(0.1f), n.Second)).Of(net);
            var step = new Step(x =>
            {
                bound.Update(Gradients.Of(Sum(net.Forward(x[0]))), clipTotal: 2, apply: x[1], rows: 1);
                return [];
            });
            if (parts)
            {
                step.Run(new Values([2, 4, 6, 8], [4]), 0f);
                step.Run(new Values([4, 2, 2, 4], [4]), 1f);
            }
            else
                step.Run(new Values([3, 3, 4, 6], [4]), 1f);
            return net;
        }
        var whole = Run(parts: false);
        var added = Run(parts: true);
        Assert.Equal(Of(whole.First), Of(added.First));
        Assert.Equal(Of(whole.Second), Of(added.Second));
        Assert.NotEqual([0f, 0f], Of(added.Second));
    }

    [Fact]
    public void OnlyUsedRows_IsSaidOnceForAll()
    {
        static float[] Table(Optimizer optimizer)
        {
            var net = new ManyWords();
            var bound = optimizer.Of(net);
            var step = new Step(x => { bound.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; });
            step.Run(new Values([1, 2, 3], [1, 3]));
            step.Run(new Values([4, 5, 6], [1, 3]));
            return net.Numbers()[0].Stored.Data![..20];
        }
        Assert.Equal(
            Table(new Adam(0.1f) { OnlyUsedRows = true }),
            Table(Optimizer.For<ManyWords>(new Adam(0.1f), (_, _) => { }, onlyUsedRows: true)));
        Assert.NotEqual(
            Table(new Adam(0.1f)), Table(Optimizer.For<ManyWords>(new Adam(0.1f), (_, _) => { }, onlyUsedRows: true)));

        Assert.Throws<ArgumentException>(() => Optimizer.For<ThreeLayers>(new Adam { OnlyUsedRows = true }, (_, _) => { }));
        var inside = Optimizer.For<ThreeLayers>(new Adam(), (use, net) => use.With(new Adam { OnlyUsedRows = true }, net.Head));
        Assert.Contains("onlyUsedRows", Assert.Throws<ArgumentException>(() => inside.Of(new ThreeLayers())).Message);
    }

    private static string Refused(Action<OptimizerRules, ThreeLayers> rules)
        => Assert.Throws<ArgumentException>(() => Optimizer.For(new Adam(), rules).Of(new ThreeLayers())).Message;

    [Fact]
    public void RulesThatDoNotFit()
    {
        var adam = new Adam(0.2f);
        Assert.Contains("matches no weight", Refused((use, net) => use.With(adam, net.Drop)));
        Assert.Contains("matches no weight", Refused((use, _) => use.With(adam, new Dense(1))));
        Assert.Contains("matches no weight", Refused((use, _) => use.Frozen(new Weight())));

        string twice = Refused((use, net) =>
        {
            use.With(adam, net.Head);
            use.With(new Muon(), net.Head.Weights);
        });
        Assert.Contains("'head.weights' is named by two rules", twice);
        Assert.Contains("a rule for one weight does not go over a rule for its layer", twice);
        Assert.Contains("two rules", Refused((use, net) =>
        {
            use.With(adam, net.Head.Bias);
            use.Frozen(net.Head);
        }));
        Assert.Contains("two rules", Refused((use, net) => use.With(adam, net.Head, net.Head)));
        Assert.Contains("two rules", Refused((use, net) => use.With(adam, net, net.Head)));

        Assert.Contains("names nothing", Refused((use, _) => use.With(adam)));
        Assert.Contains("null", Refused((use, net) => use.Frozen((Weight)null!)));
        Assert.Contains("cannot be one of", Refused((use, net) => use.With(Optimizer.For<ThreeLayers>(adam, (_, _) => { }), net.Head)));
        Assert.Throws<ArgumentException>(() => Optimizer.For<ThreeLayers>(Optimizer.For<ThreeLayers>(adam, (_, _) => { }), (_, _) => { }));
    }

    [Fact]
    public void WhereItCannotBeUsed()
    {
        var rules = Optimizer.For<ThreeLayers>(new Adam(), (_, _) => { });
        var net = new ThreeLayers();
        var unbound = Assert.Throws<InvalidOperationException>(() => Training(net, rules).Run(Batch));
        Assert.Contains("optimizer.Of(network)", unbound.Message);
        Assert.Throws<ArgumentException>(() => rules.Of(new Amounts(1)));
        Assert.Throws<ArgumentException>(() => rules.Of(net).Of(new ThreeLayers()));

        // A gradient of a weight of another network.
        var other = new ThreeLayers();
        var wrong = Assert.Throws<InvalidOperationException>(() => Training(other, rules.Of(net)).Run(Batch));
        Assert.Contains("not in the ThreeLayers", wrong.Message);

        var all = Optimizer.For<ThreeLayers>(new Adam(), (use, n) => use.Frozen(n)).Of(net);
        Assert.Contains("frozen", Assert.Throws<InvalidOperationException>(() => Training(net, all).Run(Batch)).Message);
    }

    private static IDataHandle Numbers()
        => Table.From(
            ("Features", Enumerable.Range(0, 20).Select(i => new float[] { i % 4, i % 7 }).ToArray()),
            ("Label", Enumerable.Range(0, 20).Select(i => (float)(i % 3)).ToArray()));

    private static Optimizer Rules() => Optimizer.For<ThreeLayers>(new Muon(0.02f), (use, net) =>
    {
        use.With(new Adam(0.1f), net.Head);
        use.Frozen(net.Encoder);
    });

    [Fact]
    public void TheOrdinaryFit_BindsItToItsNetwork_AlsoWithCheckpoints()
    {
        ThreeLayers Fit(int epochs, string? folder, Func<Optimizer>? optimizer = null)
        {
            ThreeLayers? made = null;
            var options = new NetworkOptions
            {
                Seed = 1, Epochs = epochs, BatchSize = 4, Optimizer = optimizer ?? Rules,
                Checkpoints = folder is null ? null : new(folder)
            };
            ILearner.NeuralNetwork("Label", () => made ??= new ThreeLayers(), options: options).Fit(Numbers());
            return made!;
        }
        var whole = Fit(6, null);
        var start = new ThreeLayers();
        new Step(x => [start.Forward(x[0])], seed: 1).Run(Batch[0]);
        Assert.Equal(Of(start.Encoder.Weights), Of(whole.Encoder.Weights));

        var folder = Directory.CreateTempSubdirectory("hpd-rules-").FullName;
        try
        {
            var first = new NetworkOptions { Seed = 1, Epochs = 6, BatchSize = 4, Optimizer = Rules, Checkpoints = new(folder) { EveryMinutes = 0 } };
            ThreeLayers? stopped = null;
            var learner = ILearner.NeuralNetwork("Label", () => stopped ??= new ThreeLayers(), options: first);
            int saved = 0;
            using (learner.Progress.Subscribe(new Stopping(() => ++saved == 7)))
                Assert.Throws<OperationCanceledException>(() => learner.Fit(Numbers()));
            var resumed = Fit(6, folder);
            Assert.Equal(
                whole.Numbers().SelectMany(n => n.Stored.Data!), resumed.Numbers().SelectMany(n => n.Stored.Data!));

            // Other rules are another run.
            var error = Assert.Throws<InvalidOperationException>(() => Fit(6, folder, () => new Muon(0.02f)));
            Assert.Contains("the Optimizer", error.Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class Stopping(Func<bool> now) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value)
        {
            if (value.Checkpoint is not null && now())
                throw new OperationCanceledException();
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    [Fact]
    public void RulesThatDoNotFit_AreRefusedByAFitBeforeARowIsRead()
    {
        var options = new NetworkOptions { Optimizer = () => Optimizer.For<ThreeLayers>(new Adam(), (use, net) => use.Frozen(net.Drop)) };
        var error = Assert.Throws<ArgumentException>(
            () => ILearner.NeuralNetwork("Label", () => new ThreeLayers(), options: options).Fit(Numbers()));
        Assert.Contains("matches no weight", error.Message);
    }

    [Fact]
    public void AdamsOtherSettings()
    {
        // One number, two steps, by hand.
        var net = new TwoHalves();
        var adam = new Adam(0.5f, slow: 0.5f, slowSize: 0.8f, epsilon: 0.1f);
        var step = new Step(x => { adam.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; });
        double at = 0, mean = 0, size = 0;
        for (int t = 1; t <= 3; t++)
        {
            step.Run(new Values([2, 2, 2, 2], [4]));
            mean = mean * 0.5 + 2 * 0.5;
            size = size * 0.8 + 4 * 0.2;
            at -= 0.5 * (mean / (1 - Math.Pow(0.5, t))) / (Math.Sqrt(size / (1 - Math.Pow(0.8, t))) + 0.1);
            Assert.Equal(at, Of(net.First)[0], 1e-6);
        }

        Assert.Equal("Adam with rate 0.5, slow 0.5, decay 0, slowSize 0.8, epsilon 0.1", adam.ToString());
        Assert.Equal(Usual("0.01"), new Adam(slowSize: 0.999f, epsilon: 1e-8f).ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(slowSize: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(slowSize: -0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(epsilon: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(epsilon: float.NaN));
    }
}
