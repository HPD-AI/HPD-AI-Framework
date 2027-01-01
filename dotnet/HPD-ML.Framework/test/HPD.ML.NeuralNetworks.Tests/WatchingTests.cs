namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Numbers during an epoch, and steps that are not applied.</summary>
public class WatchingTests
{
    private static Dictionary<string, uint[]> Bits(Module network)
        => network.Numbers().ToDictionary(n => n.Name, n => n.Stored.Data!.Select(BitConverter.SingleToUInt32Bits).ToArray());

    private static Values Rows(int seed, float spoil = 1)
    {
        float[] numbers = Made.Numbers(new Random(seed), 12);
        if (spoil != 1)
            numbers[5] = spoil;
        return new(numbers, 4, 3);
    }

    private static Values Target(int seed) => new(Made.Numbers(new Random(seed + 100), 4), 4, 1);

    /// <summary>Weights, running averages and what Adam remembers: a run that saw a bad batch ends like one that never did.</summary>
    [Theory]
    [InlineData(float.PositiveInfinity, false)]
    [InlineData(float.NaN, false)]
    [InlineData(float.NegativeInfinity, true)]
    public void ABatchThatIsNotFinite_LeavesEverythingAsItWas(float spoil, bool clip)
    {
        (Evened Network, Step Step) Build()
        {
            var network = new Evened();
            var adam = new Adam(Rate.Cosine(0.05f, warmupSteps: 3, steps: 10), decay: 0.1f);
            var step = new Step(x =>
            {
                var loss = Losses.Amount(network.Forward(x[0]), x[1]);
                adam.Update(Gradients.Of(loss), clip ? 0.5f : null);
                return [loss];
            });
            return (network, step);
        }

        var (seen, watching) = Build();
        var (spared, clean) = Build();
        for (int i = 0; i < 6; i++)
        {
            if (i is 0 or 3)
            {
                var before = i == 0 ? null : Bits(seen);
                float loss = watching.Run(Rows(50, spoil), Target(50))[0];
                Assert.False(float.IsFinite(loss));
                if (before is not null)
                    Assert.Equal(before, Bits(seen));
            }
            watching.Run(Rows(i), Target(i));
            clean.Run(Rows(i), Target(i));
            Assert.Equal(Bits(spared), Bits(seen));
        }
        Assert.Equal(2, watching.Skipped);
        Assert.Equal(0, clean.Skipped);
    }

    /// <summary>With several batches for an update, one bad batch drops that update, and the next one starts fresh.</summary>
    [Fact]
    public void ABadPart_DropsItsUpdate()
    {
        (Evened, Step) Build()
        {
            var network = new Evened();
            var adam = new Adam();
            return (network, new Step(x =>
            {
                adam.Update(Gradients.Of(Losses.Amount(network.Forward(x[0]), x[1])), apply: x[2], rows: 4);
                return [];
            }));
        }

        var (seen, watching) = Build();
        watching.Run(Rows(0), Target(0), 0f);
        watching.Run(Rows(1), Target(1), 1f);
        var weights = Weights(seen);
        watching.Run(Rows(2, float.PositiveInfinity), Target(2), 0f);
        watching.Run(Rows(3), Target(3), 0f);
        Assert.Equal(0, watching.Skipped);
        watching.Run(Rows(4), Target(4), 1f);
        Assert.Equal(1, watching.Skipped);
        Assert.Equal(weights, Weights(seen));
        watching.Run(Rows(5), Target(5), 1f);
        Assert.NotEqual(weights, Weights(seen));
        Assert.All(seen.Numbers(), n => Assert.All(n.Stored.Data!, x => Assert.True(float.IsFinite(x))));

        static uint[][] Weights(Module network)
            => [.. network.Numbers().Where(n => n.Stored is Weight).Select(n => n.Stored.Data!.Select(BitConverter.SingleToUInt32Bits).ToArray())];
    }

    [Fact]
    public void AStepOfYourOwn_StopsAfterTenInARow()
    {
        var network = new Linear();
        var adam = new Adam();
        var step = new Step(x => { adam.Update(Gradients.Of(Sum(network.Forward(x[0])))); return []; });
        Values good = new([1], 1, 1), bad = new([float.NaN], 1, 1);
        for (int i = 0; i < 9; i++)
            step.Run(bad);
        step.Run(good); // and it counts again from 0
        for (int i = 0; i < 9; i++)
            step.Run(bad);
        var error = Assert.Throws<InvalidOperationException>(() => step.Run(bad));
        Assert.Contains("10 updates in a row", error.Message);
        Assert.Equal(19, step.Skipped);
    }

    /// <summary>
    /// The first feature is 7 in the rows that say so, which <see cref="Burns"/> makes infinite. A fit refuses an
    /// infinite feature before it trains, so in the ordinary loop it is the network that must make one.
    /// </summary>
    internal static IDataHandle Spoiled(int rows, Func<int, bool> spoiled)
    {
        var clean = Made.Amounts(rows, 1);
        float[][] features = [.. Made.Read<float[]>(clean, "Features").Select((f, i) => spoiled(i) ? [7f, f[1], f[2]] : f)];
        return Made.Table(
            ("Features", DataType.Vector(DataType.Float32, 3), features), ("Amount", DataType.Float32, Made.Read<float>(clean, "Amount")));
    }

    [Fact]
    public void TheEvents_CarryTheNumbers()
    {
        var rate = Rate.Linear(0.05f, warmupSteps: 3);
        var learner = ILearner.NeuralNetwork("Amount", () => new ChurnNet(4),
            options: new() { Epochs = 3, Seed = 1, BatchSize = 8, Rate = rate, ReportEverySteps = 2 });
        var events = Fits.Follow(learner);
        learner.Fit(Made.Amounts(48, 1));

        // 6 batches an epoch.
        long[] steps = [2, 4, 6, 8, 10, 12, 14, 16, 18];
        foreach (string name in new[] { "StepLoss", "GradientSize", "Rate", "RowsPerSecond" })
            Assert.Equal(steps, events.Where(e => e.MetricName == name).Select(e => e.Step!.Value));
        Assert.Equal(steps.Select(s => (double)Rate.Linear(0.05f, 3, 18).At(s)), events.Metric("Rate"), (a, b) => Math.Abs(a - b) < 1e-7);
        Assert.All(events.Metric("GradientSize"), g => Assert.InRange(g, 1e-6, 1000));
        Assert.All(events.Metric("StepLoss"), loss => Assert.InRange(loss, 0, 100));
        Assert.All(events.Metric("RowsPerSecond"), r => Assert.InRange(r, 1, 1e9));
        Assert.Equal([0, 0, 0, 1, 1, 1, 2, 2, 2], events.Where(e => e.MetricName == "Rate").Select(e => e.Epoch!.Value));
        Assert.All(events.Where(e => e.MetricName == "Loss"), e => Assert.Null(e.Step));

        var silent = ILearner.NeuralNetwork("Amount", () => new ChurnNet(4), options: new() { Epochs = 3, Seed = 1, ReportEverySteps = 0 });
        events = Fits.Follow(silent);
        silent.Fit(Made.Amounts(48, 1));
        Assert.All(events, e => Assert.Null(e.Step));
    }

    [Fact]
    public void InAFit_BadStepsAreReported_AndLeftOutOfTheLoss()
    {
        var learner = ILearner.NeuralNetwork("Amount", () => new Burns(),
            options: new() { Epochs = 2, Seed = 1, BatchSize = 1, ReportEverySteps = 0 });
        var events = Fits.Follow(learner);
        var model = learner.Fit(Spoiled(20, i => i is 3 or 4));

        Assert.Equal([1, 2, 3, 4], events.Metric("SkippedStep"));
        Assert.All(events.Metric("Loss"), loss => Assert.InRange(loss, 0, 100));
        Assert.All(((NetworkParameters)model.Parameters).Weights.Values, w => Assert.All(w, x => Assert.True(float.IsFinite(x))));
    }

    [Fact]
    public void InAFit_TenInARowStopIt_AndSayWhy()
    {
        var learner = ILearner.NeuralNetwork("Amount", () => new Burns(), options: new() { Epochs = 5, Seed = 1, BatchSize = 8 });
        var events = Fits.Follow(learner);
        var error = Assert.Throws<InvalidOperationException>(() => learner.Fit(Spoiled(32, _ => true)));
        Assert.Contains("at step 10, in epoch 3", error.Message);
        Assert.Contains("not finite", error.Message);
        Assert.Equal(10, events.Metric("SkippedStep").Length);
    }

    /// <summary>Reported, and the step is applied all the same.</summary>
    [Fact]
    public void ALossFarAboveTheRecentOnes_IsReported()
    {
        var network = new Linear();
        var adam = new Adam(0.001f);
        var learner = ILearner.NeuralNetwork("Amount", () => network, options: new() { ReportEverySteps = 0 }, train: (_, data) =>
        {
            var step = new Step(x =>
            {
                var loss = Losses.Amount(network.Forward(x[0]), x[1]);
                adam.Update(Gradients.Of(loss));
                return [loss];
            });
            var random = new Random(1);
            foreach (var epoch in data.Epochs(1))
                for (int i = 0; i < 40; i++)
                    step.Run(new Values([1, 1, 1], 1, 3), new Values([i == 30 ? 100f : 1 + random.NextSingle() * 0.1f], 1, 1));
        });
        var events = Fits.Follow(learner);
        learner.Fit(Made.Amounts(8, 1));

        var spike = Assert.Single(events, e => e.MetricName == "LossSpike");
        Assert.Equal(31, spike.Step);
        Assert.InRange(spike.MetricValue!.Value, 1000, 20000);
        Assert.DoesNotContain(events, e => e.MetricName == "SkippedStep");
    }
}

/// <summary>A first feature above 5 makes it give infinity, and so gradients that are not finite.</summary>
internal sealed partial class Burns : Module
{
    private readonly Linear linear = new();

    protected override Tensor Compute(Tensor x) => (x | linear) + Where(x[.., ..1] > 5f, float.PositiveInfinity, 0f);
}
