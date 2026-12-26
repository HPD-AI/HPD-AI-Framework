namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class EarlyStoppingTests
{
    // The training rows ask for a weight of 1 and the validation rows for 0.5. The weight is 1 - 0.9^epochs, so the
    // validation loss is lowest after 7 epochs, and then rises. The label has the average 0 and the spread 1, so that
    // scaling changes nothing.
    private static readonly IDataHandle Train = Line(1);
    private static readonly IDataHandle Check = Line(0.5f);
    private const int Best = 7;

    private static IDataHandle Line(float weight) => Made.Table(
        ("Features", FieldType.Vector<float>(1), new[] { new[] { 1f }, new[] { -1f } }),
        ("Amount", FieldType.Scalar<float>(), new[] { weight, -weight }));

    private static ILearner Learner(NetworkOptions options) => ILearner.NeuralNetwork(
        "Amount", () => new Linear(), options: options with { Optimizer = () => new Plain(0.05f) });

    private static double WeightAfter(int epochs) => 1 - Math.Pow(0.9, epochs);

    private static float WeightOf(IModel model) => ((NetworkParameters)model.Parameters).Weights["weights"][0];

    [Theory]
    [InlineData(null, 60, Best + 10)]
    [InlineData(3, 60, Best + 3)]
    [InlineData(1, 60, Best + 1)]
    [InlineData(null, 9, 9)] // never stopped early
    [InlineData(null, 5, 5)] // still getting better at the end
    public void WithValidationData_ItStops_AndKeepsTheBestEpoch(int? rounds, int epochs, int run)
    {
        var learner = Learner(new() { EarlyStoppingRounds = rounds, Epochs = epochs });
        var events = Fits.Follow(learner);
        var model = learner.Fit(Train, validation: Check);

        Assert.Equal(WeightAfter(Math.Min(Best, epochs)), WeightOf(model), 1e-4);
        Assert.Equal(run, events.Metric("Loss").Length);
        Assert.Equal(run, events.Metric("ValidationLoss").Length);
        Assert.Equal(Enumerable.Range(1, run).Select(e => Math.Pow(WeightAfter(e) - 0.5, 2)), events.Metric("ValidationLoss"), (a, b) => Math.Abs(a - b) < 1e-4);
        Assert.Equal(Enumerable.Range(0, run).SelectMany(e => new int?[] { e, e }), events.Select(e => e.Epoch));
    }

    [Fact]
    public void With0Rounds_AllEpochsRun_AndTheLastWeightsStay()
    {
        var learner = Learner(new() { EarlyStoppingRounds = 0, Epochs = 40 });
        var events = Fits.Follow(learner);
        Assert.Equal(WeightAfter(40), WeightOf(learner.Fit(Train, validation: Check)), 1e-4);
        Assert.Equal(40, events.Metric("ValidationLoss").Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void WithoutValidationData_AllEpochsRun_AndTheLastWeightsStay(int? rounds)
    {
        var learner = Learner(new() { EarlyStoppingRounds = rounds, Epochs = 40 });
        var events = Fits.Follow(learner);
        Assert.Equal(WeightAfter(40), WeightOf(learner.Fit(Train)), 1e-4);
        Assert.Empty(events.Metric("ValidationLoss"));
    }

    [Fact]
    public void RoundsThatCannotWork_AreErrors()
    {
        Assert.Contains("no validation data", Assert.Throws<InvalidOperationException>(
            () => Learner(new() { EarlyStoppingRounds = 5 }).Fit(Train)).Message);
        Assert.Contains("Use 0 to never stop", Assert.Throws<ArgumentOutOfRangeException>(
            () => Learner(new() { EarlyStoppingRounds = -1 })).Message);
        var empty = Made.Table(("Features", FieldType.Vector<float>(1), Array.Empty<float[]>()), ("Amount", FieldType.Scalar<float>(), Array.Empty<float>()));
        Assert.Contains("The validation data has no rows", Assert.Throws<InvalidOperationException>(() => Learner(new()).Fit(Train, validation: empty)).Message);
    }

    /// <summary>Dropout and BatchNorm tell training from predicting, and 70 rows leave a smaller last batch.</summary>
    [Fact]
    public void TheValidationLoss_IsThatOfTheModel_WhenPredicting()
    {
        var check = Made.Photos(70, 2);
        var learner = Fits.Photos(new() { Epochs = 2, EarlyStoppingRounds = 0, Seed = 1 });
        var events = Fits.Follow(learner);
        var model = learner.Fit(Made.Photos(100, 1), validation: check);

        double loss = Made.Scores(model.Apply(check)).Chunk(3).Zip(Made.Read<int>(check, "Kind")).Average(p => -Math.Log(p.First[p.Second]));
        Assert.Equal(loss, events.Metric("ValidationLoss")[^1], 1e-4);
    }

    [Fact]
    public void TheValidationLoss_IsTheNetworksOwn()
    {
        var check = Made.Table(
            ("Features", FieldType.Vector<float>(1), new[] { new[] { 1f }, new[] { 1f }, new[] { 1f } }),
            ("Amount", FieldType.Scalar<float>(), new[] { 5f, 5f, -4f }));
        var learner = ILearner.NeuralNetwork("Amount", () => new SizeOfError(),
            options: new() { Epochs = 1, BatchSize = 2, Optimizer = () => new Plain(0) });
        var events = Fits.Follow(learner);
        learner.Fit(Train, validation: check);
        Assert.Equal(14 / 3.0, Assert.Single(events.Metric("ValidationLoss")), 1e-5);
    }

    /// <summary>Weights and states: the running averages of BatchNorm move in every epoch.</summary>
    [Fact]
    public void TheBestEpoch_IsKeptExactly_WithItsStates()
    {
        // The kinds of other photos: what training learns soon makes this worse.
        IDataHandle train = Made.Photos(60, 1);
        var check = Made.Table(
            ("Photo", FieldType.Vector<float>(1, 12, 12), Made.Read<float[]>(Made.Photos(40, 2), "Photo")),
            ("Kind", FieldType.Scalar<int>(), Made.Read<int>(Made.Photos(40, 3), "Kind")));
        var learner = Fits.Photos(new() { Epochs = 12, EarlyStoppingRounds = 2, Seed = 3, LearningRate = 0.03f });
        var events = Fits.Follow(learner);
        var kept = (NetworkParameters)learner.Fit(train, validation: check).Parameters;

        double[] losses = events.Metric("ValidationLoss");
        int best = Array.IndexOf(losses, losses.Min());
        Assert.True(best < losses.Length - 1, "This says nothing if the last epoch is the best one.");

        var again = (NetworkParameters)Fits.Photos(new() { Epochs = best + 1, Seed = 3, LearningRate = 0.03f }).Fit(train).Parameters;
        Assert.Contains("even.mean", again.Weights.Keys);
        Assert.Equal(again.Weights, kept.Weights);
    }

    [Fact]
    public void ValidationRows_DoNotChangeWhatIsLearned()
    {
        var train = Made.Customers(80, 1);
        var strange = Made.Table(
            ("Age", FieldType.Scalar<float>(), new[] { 5000f }), ("City", FieldType.Scalar<string>(), new[] { "Oslo" }), ("Left", FieldType.Scalar<bool>(), new[] { true }));
        IModel Fit(IDataHandle? check) => Fits.Customers(ILearner.NeuralNetwork("Left", () => new CustomerNet.ChurnNet(8),
            options: new() { Epochs = 3, Seed = 1, EarlyStoppingRounds = 0 })).Fit(train, validation: check);

        Assert.Equal(Made.Bits(Fit(null).Apply(train)), Made.Bits(Fit(strange).Apply(train)));
    }

    // ── Continuing ─────────────────────────────

    [Theory]
    [InlineData(null, true)]
    [InlineData(2, true)]
    [InlineData(0, false)]
    public void TheWeightsItStartsFrom_MayStayTheBest(int? rounds, bool stay)
    {
        // It already fits the validation rows, and the training rows lead away from there.
        var old = Learner(new() { Epochs = 200 }).Fit(Check);
        var learner = Learner(new() { Epochs = 5, EarlyStoppingRounds = rounds });
        var events = Fits.Follow(learner);
        var next = learner.Fit(Train, validation: Check, from: old);

        Assert.Equal(stay, WeightOf(next) == WeightOf(old));
        Assert.Equal(rounds == 2 ? 2 : 5, events.Metric("ValidationLoss").Length);
    }

    [Fact]
    public void YourOwnLoop_CanLetTheOldWeightsTakePart()
    {
        var old = OwnLoop((_, learn, _) => learn.Run(new Values([1, -1], 2, 1), new Values([1, -1], 2, 1))).Fit(Train);
        var next = OwnLoop((data, learn, check) =>
        {
            float Loss() => check.Run(data.Validation(2).Single()["Features"], data.Validation(2).Single().Target)[0];
            foreach (var epoch in data.Epochs(1))
            {
                Assert.False(epoch.KeepBest(Loss()));
                learn.Run(new Values([1, -1], 2, 1), new Values([-5, 5], 2, 1));
                epoch.KeepBest(Loss());
            }
        }).Fit(Train, validation: Check, from: old);
        Assert.Equal(WeightOf(old), WeightOf(next));
    }

    // ── In a loop of your own ─────────────────────────────

    private static ILearner OwnLoop(Action<TrainingData, Step, Step> loop, NetworkOptions? options = null) => ILearner.NeuralNetwork(
        "Amount", () => new Linear(), options: options, train: (network, data) =>
        {
            var rule = new Plain(0.05f);
            Step Of(bool training) => new(x =>
            {
                var loss = Losses.Amount(network.Forward(x[0]), x[1]);
                if (training)
                    rule.Update(Gradients.Of(loss));
                return [loss];
            }, training);
            loop(data, Of(true), Of(false));
        });

    [Theory]
    [InlineData(null, Best + 10, Best)]
    [InlineData(2, Best + 2, Best)]
    [InlineData(0, 30, 30)]
    public void YourOwnLoop_StopsAndKeepsTheBest_InTheSameWay(int? rounds, int run, int kept)
    {
        int epochs = 0;
        var learner = OwnLoop((data, learn, check) =>
        {
            Assert.True(data.HasValidation);
            foreach (var epoch in data.Epochs(30))
            {
                epochs++;
                float loss = 0, validation = 0;
                foreach (var batch in epoch.Batches(2))
                    loss = learn.Run(batch["Features"], batch.Target)[0];
                foreach (var batch in data.Validation(2))
                    validation = check.Run(batch["Features"], batch.Target)[0];
                epoch.Report(loss, validation);
                if (epoch.KeepBest(validation))
                    break;
            }
        }, new() { EarlyStoppingRounds = rounds });
        var events = Fits.Follow(learner);

        Assert.Equal(WeightAfter(kept), WeightOf(learner.Fit(Train, validation: Check)), 1e-4);
        Assert.Equal(run, epochs);
        Assert.Equal(run, events.Metric("ValidationLoss").Length);
    }

    [Fact]
    public void ABetterLoss_StartsTheCountAgain()
    {
        // The same loss again is not better.
        double[] losses = [5, 6, 4, 7, 3, 3, 8];
        var stop = new List<bool>();
        OwnLoop((data, _, _) =>
        {
            foreach (var epoch in data.Epochs(1))
                stop.AddRange(losses.Select(epoch.KeepBest));
        }, new() { EarlyStoppingRounds = 2 }).Fit(Train, validation: Check);
        Assert.Equal([false, false, false, false, false, false, true], stop);
    }

    private static void InEpoch(TrainingData data, Action<Epoch> use)
    {
        foreach (var epoch in data.Epochs(1))
            use(epoch);
    }

    [Fact]
    public void YourOwnLoop_WithoutValidationData_IsTold()
    {
        foreach (var use in new Action<TrainingData>[] { d => d.Validation(2), d => InEpoch(d, e => e.KeepBest(1)) })
            Assert.Contains("needs validation data", Assert.Throws<InvalidOperationException>(
                () => OwnLoop((data, _, _) => use(data)).Fit(Train)).Message);
        Assert.Contains("no longer a number", Assert.Throws<InvalidOperationException>(
            () => OwnLoop((data, _, _) => InEpoch(data, e => e.KeepBest(double.NaN))).Fit(Train, validation: Check)).Message);
        OwnLoop((data, _, _) => Assert.False(data.HasValidation)).Fit(Train);
    }

    [Fact]
    public void Batches_GiveEveryRowOnce_AlsoTwoAtATime()
    {
        var rows = Made.Amounts(11, 1);
        float[] all = Made.Read<float>(rows, "Amount");
        ILearner.NeuralNetwork("Amount", () => new Linear(), train: (_, data) =>
        {
            Assert.Equal(11, data.Rows);
            var epoch = data.Epochs(1).GetEnumerator();
            Assert.True(epoch.MoveNext());
            var both = epoch.Current.Batches(4).Zip(epoch.Current.Batches(4)).ToList();
            Assert.Equal([4, 4, 3], both.Select(b => b.First.Rows));
            float[] first = [.. both.SelectMany(b => b.First.Target.Data)], second = [.. both.SelectMany(b => b.Second.Target.Data)];
            Assert.Equal(all.Order(), first.Order());
            Assert.Equal(all.Order(), second.Order());
            Assert.NotEqual(first, second);
            Assert.Equal(all, data.Validation(4).SelectMany(b => b.Target.Data));
            Assert.Throws<ArgumentOutOfRangeException>(() => epoch.Current.Batches(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => data.Epochs(0));
            var over = epoch.Current;
            Assert.False(epoch.MoveNext());
            Assert.Contains("is over", Assert.Throws<InvalidOperationException>(() => over.Batches(4)).Message);
            Assert.Contains("only: Features", Assert.Throws<ArgumentException>(() => both[0].First["Age"]).Message);
        }).Fit(rows, validation: rows);
    }
}
