namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Schedules, weight decay, clipping, and updates made of several batches.</summary>
public class RecipeTests
{
    // ── Schedules ─────────────────────────────

    public static TheoryData<string, int> Schedules => new()
    {
        { "constant", 0 }, { "constant", 4 }, { "cosine", 0 }, { "cosine", 1 }, { "cosine", 4 }, { "linear", 0 }, { "linear", 4 }
    };

    private static Rate Schedule(string kind, int warmup, long? steps) => kind switch
    {
        "cosine" => Rate.Cosine(0.3f, warmup, steps),
        "linear" => Rate.Linear(0.3f, warmup, steps),
        _ => Rate.Constant(0.3f, warmup)
    };

    /// <summary>The formula, worked out here, also for steps after the last one.</summary>
    [Theory]
    [MemberData(nameof(Schedules))]
    public void EachSchedule_MatchesItsFormula_StepByStep(string kind, int warmup)
    {
        const int steps = 12;
        var rate = Schedule(kind, warmup, steps);
        var inside = new Step(x => [rate.At(x[0])]);
        for (int t = 1; t <= steps + 3; t++)
        {
            double p = Math.Min(1.0, (t - warmup) / (double)(steps - warmup));
            double expected = t < warmup ? 0.3 * t / warmup
                : kind == "cosine" ? 0.3 * (1 + Math.Cos(Math.PI * p)) / 2
                : kind == "linear" ? 0.3 * (1 - p)
                : 0.3;
            Assert.Equal(expected, rate.At(t), 1e-6);
            Assert.Equal(expected, inside.Run((float)t)[0], 1e-6);
        }
        Assert.Equal(kind == "constant" ? 0.3f : 0, rate.At(steps), 1e-7f);
        Assert.Equal(rate.At(steps), rate.At(long.MaxValue / 2), 1e-7f);
    }

    /// <summary>The step of a schedule is the number of the update, and after the last one the weights stay.</summary>
    [Fact]
    public void Adam_TakesTheRateOfEachStep()
    {
        var rate = Rate.Cosine(0.1f, warmupSteps: 2, steps: 5);
        var network = new Linear();
        var adam = new Adam(rate, slow: 0);
        var step = new Step(x => { adam.Update(Gradients.Of(Sum(network.Forward(x[0])))); return [network.Forward(x[0])]; });
        float before = 0;
        for (int t = 1; t <= 8; t++)
        {
            float after = step.Run(new Values([1], 1, 1))[0];
            // The gradient is always 1, and Adam then moves by the rate.
            Assert.Equal(rate.At(t), before - after, 1e-6f);
            before = after;
        }
    }

    [Fact]
    public void ARateThatCannotBe_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Rate.Cosine(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Rate.Linear(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => Rate.Constant(1, warmupSteps: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Rate.Cosine(1, steps: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Rate.Cosine(1).At(0));
        Assert.Contains("nothing to fall", Assert.Throws<ArgumentException>(() => Rate.Cosine(1, warmupSteps: 5, steps: 5)).Message);
        Assert.Contains("number of steps", Assert.Throws<InvalidOperationException>(() => Rate.Cosine(1).At(1)).Message);

        // A loop of your own must give the number of steps.
        var network = new Linear();
        var step = new Step(x => { new Adam(Rate.Linear(0.1f)).Update(Gradients.Of(Sum(network.Forward(x[0])))); return []; });
        Assert.Contains("number of steps", Assert.Throws<InvalidOperationException>(() => step.Run(new Values([1], 1, 1))).Message);

        // And the ordinary one knows it: 10 rows in batches of 8 are 2 updates.
        var learner = ILearner.NeuralNetwork("Amount", () => new Linear(),
            options: new() { Epochs = 3, BatchSize = 8, Rate = Rate.Cosine(0.1f, warmupSteps: 6) });
        Assert.Contains("in a run of 6 steps", Assert.Throws<ArgumentException>(() => learner.Fit(Made.Amounts(10, 1))).Message);
    }

    // ── Weight decay ─────────────────────────────

    /// <summary>AdamW worked out here by hand, with a schedule, for a table of weights and a bias.</summary>
    [Fact]
    public void AdamWithDecay_MatchesAReferenceWorkedOutByHand()
    {
        const float slow = 0.8f, decay = 0.5f;
        var rate = Rate.Linear(0.1f, warmupSteps: 2, steps: 10);
        var dense = new Dense(1);
        var adam = new Adam(rate, slow, decay);
        float[] rows = [1, -2, 3, 0.5f, -1, 2];
        var step = new Step(x =>
        {
            adam.Update(Gradients.Of(Sum(dense.Forward(x[0]))));
            return [];
        });
        var look = new Step(x => [dense.Forward(x[0])]);
        // Three weights and a bias: what the network gives for the rows of the identity and for 0.
        double[] Weights()
        {
            var given = look.Run(new Values([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], 4, 3))[0].Data;
            return [given[0] - given[3], given[1] - given[3], given[2] - given[3], given[3]];
        }

        step.Run(new Values(rows, 2, 3));
        var expected = Weights();
        // The gradients are the same at every step: the sums of the columns, and for the bias the number of rows.
        double[] gradient = [rows[0] + rows[3], rows[1] + rows[4], rows[2] + rows[5], 2];
        double[] mean = [.. gradient.Select(g => g * (1 - slow))];
        double[] size = [.. gradient.Select(g => g * g * 0.001)];
        for (int t = 2; t <= 6; t++)
        {
            step.Run(new Values(rows, 2, 3));
            double now = t < 2 ? 0.1 * t / 2 : 0.1 * (1 - (t - 2) / 8.0);
            for (int i = 0; i < 4; i++)
            {
                mean[i] = mean[i] * slow + gradient[i] * (1 - slow);
                size[i] = size[i] * 0.999 + gradient[i] * gradient[i] * 0.001;
                double change = mean[i] / (1 - Math.Pow(slow, t)) / (Math.Sqrt(size[i] / (1 - Math.Pow(0.999, t))) + 1e-8);
                // The bias, the last one, is not decayed.
                expected[i] -= now * (change + (i < 3 ? decay * expected[i] : 0));
            }
            var actual = Weights();
            for (int i = 0; i < 4; i++)
                Assert.Equal(expected[i], actual[i], 1e-5);
        }
    }

    /// <summary>With gradients of 0, only the decay moves anything.</summary>
    [Fact]
    public void Decay_LeavesBiasesAndNormalizations()
    {
        var (dense, batch, layer, conv) = (new Dense(2), new BatchNorm(), new LayerNorm(), new Conv2D(2));
        var adam = new Adam(0.1f, decay: 1);
        Tensor All(Tensor[] x) => Sum(dense.Forward(layer.Forward(batch.Forward(x[0])))) + Sum(conv.Forward(x[1]));
        var step = new Step(x => { adam.Update(Gradients.Of(All(x) * 0f)); return []; });
        var seen = new Dictionary<Stored, float[]>();
        var modules = new Module[] { dense, batch, layer, conv };
        Values rows = new([1, 2, 3, 4, 5, 7], 3, 2), image = new(new float[9], 1, 1, 3, 3);
        new Step(x => [All(x)]).Run(rows, image);
        foreach (var module in modules)
            foreach (var (_, stored) in module.Numbers().Where(n => n.Stored is Weight))
                seen[stored] = [.. stored.Data!];

        step.Run(rows, image);

        foreach (var module in modules)
            foreach (var (name, stored) in module.Numbers().Where(n => n.Stored is Weight))
                if (name is "weights")
                    Assert.Equal(seen[stored].Select(w => w * 0.9f), stored.Data!, (a, b) => MathF.Abs(a - b) < 1e-6f);
                else
                    Assert.Equal(seen[stored], stored.Data!);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Adam(decay: -1));
    }

    // ── Clipping ─────────────────────────────

    /// <summary>Plain moves every weight by its gradient, so what the weights did is the gradient that was used.</summary>
    private static float[] Moved(float[] row, float? clipTotal, Func<Gradients, Gradients>? change = null)
    {
        var network = new Linear();
        var rule = new Plain();
        var step = new Step(x =>
        {
            var gradients = Gradients.Of(Sum(network.Forward(x[0])));
            rule.Update(change is null ? gradients : change(gradients), clipTotal);
            return [];
        });
        step.Run(new Values(row, 1, row.Length));
        return [.. network.Numbers()[0].Stored.Data!.Select(w => -w)];
    }

    [Fact]
    public void ClipTotal_CutsTheSizeOfAllTogether()
    {
        Assert.Equal([0.6f, 0.8f], Moved([3, 4], 1), (a, b) => MathF.Abs(a - b) < 1e-6f);
        Assert.Equal([3f, 4f], Moved([3, 4], 5));
        Assert.Equal([3f, 4f], Moved([3, 4], 100));
        Assert.Equal([0f, 0f], Moved([0, 0], 1));
        Assert.Equal([0.6f, 0.8f], Moved([3, 4], null, g => g.ClipTotal(1)), (a, b) => MathF.Abs(a - b) < 1e-6f);
        Assert.Equal([3f, 4f], Moved([3, 4], null, g => g.ClipTotal(100)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Moved([1], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Moved([1], null, g => g.ClipTotal(float.NaN)));

        // Two weights together: sizes 3, 4 and, for the bias, 1.
        var dense = new Dense(1);
        var rule = new Plain();
        var step = new Step(x => { rule.Update(Gradients.Of(Sum(dense.Forward(x[0]))), clipTotal: 1); return [dense.Forward(x[0])]; });
        var look = new Step(x => [dense.Forward(x[0])]);
        Values row = new([3, 4], 1, 2);
        float before = look.Run(row)[0], after = step.Run(row)[0];
        Assert.Equal((9 + 16 + 1) / MathF.Sqrt(26), before - after, 1e-5f);
    }

    /// <summary>Not cut to anything: not applied.</summary>
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(1e30f)]
    public void ClippingWhatIsNotFinite_AppliesNothing(float bad)
    {
        Assert.Equal([0f, 0f], Moved([bad, 1], 1));
        Assert.Equal([0f, 0f], Moved([bad, 1], null, g => g.ClipTotal(1)));
    }

    // ── Updates of several batches ─────────────────────────────

    private static float[] Trained(NetworkOptions options, IDataHandle data, Func<Module>? network = null)
    {
        var model = ILearner.NeuralNetwork("Amount", network ?? (() => new ChurnNet(8)), options: options).Fit(data);
        return [.. ((NetworkParameters)model.Parameters).Weights.OrderBy(w => w.Key).SelectMany(w => w.Value)];
    }

    private static float Farthest(float[] a, float[] b) => a.Zip(b, (x, y) => MathF.Abs(x - y)).Max();

    /// <summary>
    /// 4 batches of 8 rows are one batch of 32, also where the last batch or the last update of an epoch is short.
    /// </summary>
    [Theory]
    [InlineData(96)]  // all full
    [InlineData(100)] // the last update is one batch of 4 rows
    [InlineData(90)]  // the last update is 8, 8, 8 and 2 rows
    [InlineData(5)]   // less than one update
    public void FourParts_AreOneBatch(int rows)
    {
        var data = Made.Amounts(rows, 1);
        var options = new NetworkOptions { Epochs = 5, Seed = 1, BatchSize = 32, ClipTotal = 0.5f, Rate = Rate.Cosine(0.02f, warmupSteps: 2) };
        var parts = options with { BatchSize = 8, BatchParts = 4 };
        Assert.InRange(Farthest(Trained(options, data), Trained(parts, data)), 0, 1e-5f);
        // And the rows matter: it is not the average of the parts alike.
        if (rows > 8)
            Assert.NotEqual(Trained(options, data), Trained(options with { BatchSize = 8 }, data));
    }

    /// <summary>A layer that looks at a batch as a whole, or draws numbers for it, sees the parts.</summary>
    [Theory]
    [InlineData("BatchNorm")]
    [InlineData("Dropout")]
    public void FourParts_AreNotOneBatch_WithLayersThatSeeTheBatch(string layer)
    {
        var data = Made.Amounts(64, 1);
        Func<Module> network = layer == "BatchNorm" ? () => new Evened() : () => new Dropping();
        var options = new NetworkOptions { Epochs = 3, Seed = 1, BatchSize = 32 };
        Assert.InRange(Farthest(Trained(options, data, network), Trained(options with { BatchSize = 8, BatchParts = 4 }, data, network)), 1e-3f, 100);
    }

    /// <summary>A loop of your own says at which batch the weights change.</summary>
    [Fact]
    public void YourOwnLoop_AddsUp_UntilYouSayApply()
    {
        var network = new Linear();
        var rule = new Plain();
        var step = new Step(x =>
        {
            rule.Update(Gradients.Of(Mean(network.Forward(x[0]))), apply: x[1], rows: x[0].Shape[0]);
            return [];
        });
        float Weight() => network.Numbers()[0].Stored.Data![0];

        step.Run(new Values([1, 1, 1], 3, 1), 0f);
        Assert.Equal(0, Weight());
        step.Run(new Values([5], 1, 1), 1f);
        Assert.Equal(-(3 * 1 + 5) / 4f, Weight());
        // Then it starts again at nothing.
        step.Run(new Values([7], 1, 1), 1f);
        Assert.Equal(-2 - 7, Weight());

        Assert.Contains("one number", Assert.Throws<ArgumentException>(
            () => new Step(x => { rule.Update(Gradients.Of(Sum(network.Forward(x[0]))), apply: x[0]); return []; }).Run(new Values([1, 2], 2, 1))).Message);
    }

    [Fact]
    public void Options_ThatCannotBe()
    {
        static void Refused(NetworkOptions options)
            => Assert.ThrowsAny<ArgumentException>(() => ILearner.NeuralNetwork("Amount", () => new Linear(), options: options));

        Refused(new() { Rate = null! });
        Refused(new() { Rate = 0 });
        Refused(new() { ClipTotal = 0 });
        Refused(new() { ClipTotal = float.NaN });
        Refused(new() { BatchParts = 0 });
        Refused(new() { ReportEverySteps = -1 });

        // A TrainStep that does not go through the trainer would be left without them.
        var learner = ILearner.NeuralNetwork("Amount", () => new ByItself(), options: new() { BatchParts = 2 });
        Assert.Contains("trainer.Update", Assert.Throws<InvalidOperationException>(() => learner.Fit(Made.Amounts(8, 1))).Message);
    }
}

internal sealed partial class Evened : Module
{
    private readonly Dense hidden = new(8), output = new(1);
    private readonly BatchNorm even = new();

    protected override Tensor Compute(Tensor x) => x | hidden | even | Tensor.Tanh | output;
}

internal sealed partial class Dropping : Module
{
    private readonly Dense hidden = new(8), output = new(1);
    private readonly Dropout forget = new(0.5f);

    protected override Tensor Compute(Tensor x) => x | hidden | forget | Tensor.Tanh | output;
}

internal sealed partial class ByItself : Module
{
    private readonly Dense output = new(1);
    private readonly Adam own = new();

    protected override Tensor Compute(Tensor x) => x | output;

    protected override Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        own.Update(Gradients.Of(loss));
        return loss;
    }
}
