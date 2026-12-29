namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Amounts are scaled for the network, and nobody else notices.</summary>
public class AmountTests
{
    private static readonly NetworkOptions Usual = new() { Seed = 1 };

    /// <summary>The same pattern around another size: 1 is 0.5 to 1.5, and 250,000 is 125,000 to 375,000.</summary>
    private static InMemoryDataHandle Around(float size, int rows, int seed)
    {
        var plain = Made.Amounts(rows, seed);
        return Table(Made.Read<float[]>(plain, "Features"), [.. Made.Read<float>(plain, "Amount").Select(a => size * (1 + a / 8))]);
    }

    private static InMemoryDataHandle Table(float[][] features, float[] amounts) => Made.Table(
        ("Features", FieldType.Vector<float>(features[0].Length), features), ("Amount", FieldType.Scalar<float>(), amounts));

    /// <summary>1 is perfect, and 0 no better than always guessing the average.</summary>
    private static double R2(float[] right, float[] guessed)
    {
        double average = right.Average(r => (double)r);
        return 1 - right.Zip(guessed).Sum(p => Math.Pow(p.First - p.Second, 2)) / right.Sum(r => Math.Pow(r - average, 2));
    }

    private static double R2(ILearner learner, float size)
    {
        var test = Around(size, 200, 2);
        return R2(Made.Read<float>(test, "Amount"), Made.Scores(learner.Fit(Around(size, 200, 1)).Apply(test)));
    }

    [Fact]
    public void HowWellItLearns_DoesNotDependOnTheSizeOfTheLabel()
    {
        double[] all = [.. new[] { 0.001f, 1, 1000, 250_000 }.Select(size => R2(Fits.Amounts(Usual), size))];
        Assert.All(all, r2 => Assert.InRange(r2, 0.95, 1));
        Assert.All(all, r2 => Assert.Equal(all[0], r2, 0.01));
    }

    [Fact]
    public void ALossOfYourOwn_IsInTheUnitsOfTheLabel()
    {
        double[] all = [.. new[] { 1f, 250_000 }.Select(size => R2(
            ILearner.NeuralNetwork("Amount", () => new SquaredByHand(), options: Usual), size))];
        Assert.All(all, r2 => Assert.InRange(r2, 0.95, 1));

        // Before the first change the network gives about 0, the average, so the error is the average distance from it.
        var data = Table([[1], [1], [1], [1]], [100, 100, 300, 300]);
        var learner = ILearner.NeuralNetwork("Amount", () => new SizeOfError(), options: new() { Epochs = 1 });
        var events = Fits.Follow(learner);
        learner.Fit(data);
        Assert.Equal(100, events.Metric("Loss")[0], 1e-3);
    }

    [Fact]
    public void ALossOfYourOwn_GetsTheLabelExactly()
    {
        var learner = ILearner.NeuralNetwork("Amount", () => new CountsZeros(), options: new() { Epochs = 1 });
        var events = Fits.Follow(learner);
        learner.Fit(Table([[1], [1], [1], [1]], [0, 0, 1, 23])); // scaled back and forth, this 0 would be -5e-7
        Assert.Equal(0.5, events.Metric("Loss")[0]);
    }

    [Fact]
    public void ATrainStep_CanCompareThePredictionWithTheTarget()
    {
        double[] all = [.. new[] { 1f, 250_000 }.Select(size => R2(
            ILearner.NeuralNetwork("Amount", () => new ComparesItself(), options: Usual), size))];
        Assert.All(all, r2 => Assert.InRange(r2, 0.95, 1));
    }

    [Fact]
    public void TheOrdinaryLoss_Is1_ForGuessingTheAverage()
    {
        var learner = ILearner.NeuralNetwork("Amount", () => new Linear(), options: new() { Epochs = 1, Optimizer = () => new Plain(0) });
        var events = Fits.Follow(learner);
        learner.Fit(Around(250_000, 100, 1));
        Assert.Equal(1, events.Metric("Loss")[0], 1e-3);
    }

    [Fact]
    public void Clip_MeansTheSame_ForEverySize()
    {
        double[] all = [.. new[] { 1f, 250_000 }.Select(size => R2(
            ILearner.NeuralNetwork("Amount", () => new Clipped(), options: Usual with { Optimizer = () => new Momentum(0.05f) }), size))];
        Assert.InRange(all[0], 0.9, 1);
        Assert.Equal(all[0], all[1], 0.01);
    }

    [Fact]
    public void SeveralAmounts_OfVeryDifferentSizes_AreAllLearned()
    {
        var (train, test) = (Around(1, 200, 1), Around(1, 200, 2));
        float[] Both(float a) => [a * 200_000, 1 - a, 0.001f * a];
        IDataHandle With(IDataHandle data) => Made.Table(
            ("Features", FieldType.Vector<float>(3), Made.Read<float[]>(data, "Features")),
            ("All", FieldType.Vector<float>(3), Made.Read<float>(data, "Amount").Select(Both).ToArray()));

        var scores = Made.Scores(ILearner.NeuralNetwork("All", () => new Amounts(3), options: Usual).Fit(With(train)).Apply(With(test))).Chunk(3).ToArray();
        float[][] right = Made.Read<float[]>(With(test), "All");
        for (int i = 0; i < 3; i++)
            Assert.InRange(R2([.. right.Select(r => r[i])], [.. scores.Select(s => s[i])]), 0.9, 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.1f)]
    [InlineData(250_000)]
    public void ALabelThatIsAlwaysTheSame_IsPredicted(float amount)
    {
        var data = Table(Made.Read<float[]>(Made.Amounts(50, 1), "Features"), [.. Enumerable.Repeat(amount, 50)]);
        Assert.All(Made.Scores(Fits.Amounts(Usual with { Epochs = 100 }).Fit(data).Apply(data)), s => Assert.Equal(amount, s, 0.1f));
    }

    [Fact]
    public void TheScaling_IsSaved()
    {
        var data = Around(250_000, 50, 1);
        var model = Fits.Amounts(Usual with { Epochs = 2 }).Fit(data);
        Assert.Equal(Made.Bits(model.Apply(data)), Made.Bits(Fits.SaveAndLoad(model).Apply(data)));
        Assert.InRange(Made.Scores(model.Apply(data)).Average(), 200_000, 300_000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Continuing_KeepsTheOldScaling(bool loaded)
    {
        var data = Around(250_000, 50, 1);
        var old = Fits.Amounts(Usual with { Epochs = 5 }).Fit(data);
        // Nothing moves, so another average and spread would be the only difference.
        var next = Fits.Amounts(Usual with { Epochs = 1, Optimizer = () => new Plain(0) })
            .Fit(Around(1000, 50, 2), from: loaded ? Fits.SaveAndLoad(old) : old);
        Assert.Equal(Made.Bits(old.Apply(data)), Made.Bits(next.Apply(data)));
    }

    // ── A loop of your own ─────────────────────────────

    private static ILearner Own(Action<Linear, TrainingData> train) => ILearner.NeuralNetwork("Amount", () => new Linear(), train: train);

    [Fact]
    public void YourOwnLoop_IsUnscaled_InTrainingAndInPrediction()
    {
        var data = Table([[1], [2]], [1000, 3000]);
        var model = Own((network, rows) =>
        {
            foreach (var epoch in rows.Epochs(1))
                Assert.Equal([1000, 3000], epoch.Batches(2).Single().Target.Data.Order());
            var rule = new Plain();
            // Every update takes the input from the weight.
            new Step(x => { rule.Update(Gradients.Of(Sum(x[0] | network))); return []; }).Run(new Values([-500], 1, 1));
        }).Fit(data);
        Assert.Equal([500, 1000], Made.Scores(model.Apply(data)));
    }

    [Fact]
    public void YourOwnLoop_CannotContinueAScaledNetwork_ButTheOtherWayRoundWorks()
    {
        var data = Table([[1], [2]], [1000, 3000]);
        var scaled = ILearner.NeuralNetwork("Amount", () => new Linear(), options: new() { Epochs = 1 }).Fit(data);
        string message = Assert.Throws<InvalidOperationException>(() => Own((_, _) => { }).Fit(data, from: scaled)).Message;
        Assert.Contains("which scales amounts", message);
        Assert.Contains("without 'train:'", message);

        var own = Own((_, _) => { }).Fit(data);
        Own((_, _) => { }).Fit(data, from: own);
        // Its weights belong to unscaled numbers, and stay there.
        var next = ILearner.NeuralNetwork("Amount", () => new Linear(), options: new() { Epochs = 1, Optimizer = () => new Plain(0) }).Fit(data, from: own);
        Assert.Equal([0, 0], Made.Scores(next.Apply(data)));
    }

    // ── What a network may end in ─────────────────────────────

    public static TheoryData<string, string, string?> WrongEnds => new()
    {
        { "Left", "Sigmoid", "added for you" },
        { "Kind", "Softmax", "added for you" },
        { "Amount", "Relu", "the average label" },
        { "Amount", "Sigmoid", "the average label" },
        { "Amount", "Softmax", "the average label" },
        { "Amount", "Exp", "the average label" },
        { "Amount", "Softplus", "the average label" },
        // These work.
        { "Left", "Relu", null },
        { "Left", "Tanh", null },
        { "Kind", "Sigmoid", null },
        { "Kind", "LogSoftmax", null },
        { "Amount", "Tanh", null },
        { "Amount", "", null }
    };

    [Theory]
    [MemberData(nameof(WrongEnds))]
    public void AnEndThatCannotWork_IsAnError(string label, string end, string? error)
    {
        var data = Made.Table(
            ("Features", FieldType.Vector<float>(2), new[] { new float[] { 1, 2 }, [3, 4] }),
            ("Left", FieldType.Scalar<bool>(), new[] { true, false }),
            ("Kind", FieldType.Scalar<int>(), new[] { 0, 1 }),
            ("Amount", FieldType.Scalar<float>(), new[] { 1f, 2 }));
        int? classes = label == "Kind" ? 2 : null;
        ILearner Learner(Action<Ending, TrainingData>? train = null)
            => ILearner.NeuralNetwork(label, () => new Ending(classes ?? 1, end), classes, new() { Epochs = 1 }, train);

        if (error is null)
            Learner().Fit(data);
        else
        {
            string message = Assert.Throws<InvalidOperationException>(() => Learner().Fit(data)).Message;
            Assert.Contains($"ends in {end}", message);
            Assert.Contains(error, message);
        }
        // A loop of your own may do what it likes.
        Learner((_, _) => { }).Fit(data);
    }

    [Fact]
    public void WithALossOfYourOwn_YesNoMayEndInSigmoid()
        => ILearner.NeuralNetwork("Left", () => new OwnSigmoid(), options: new() { Epochs = 1 }, features: "Age").Fit(Made.Customers(5, 1));

    // ── Large features ─────────────────────────────

    [Fact]
    public void FeaturesThatAreTooLarge_AreAnError_InTheOrdinaryLoop()
    {
        var data = Table([[1, 1000], [2, -45_000]], [1, 2]);
        ILearner Learner(Action<Linear, TrainingData>? train = null) => ILearner.NeuralNetwork("Amount", () => new Linear(), options: new() { Epochs = 1 }, train: train);
        string message = Assert.Throws<InvalidOperationException>(() => Learner().Fit(data)).Message;
        Assert.Contains("'Features' has -45000 in row 2 of the training data", message);
        Assert.Contains("MinMaxNormalize or MeanVarianceNormalize", message);

        // Only learning suffers from them.
        Learner((_, _) => { }).Fit(data);
        var model = Learner().Fit(Table([[1, 1000]], [1]), validation: data);
        Assert.Equal(2, Made.Scores(model.Apply(data)).Length);
    }

    [Fact]
    public void WordNumbers_MayBeLarge()
    {
        IDataHandle Words(FieldType type, Array words) => Made.Table(("Words", type, words), ("Happy", FieldType.Scalar<bool>(), new[] { true }));
        ILearner Learner() => ILearner.NeuralNetwork("Happy", () => new ManyWords(), options: new() { Epochs = 1 }, features: "Words");
        Learner().Fit(Words(new(typeof(int[])), new[] { new[] { 1, 4999 } }));
        Learner().Fit(Words(FieldType.Vector<float>(2), new[] { new[] { 1f, 4999 } }));
    }
}
