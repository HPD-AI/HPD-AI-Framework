namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>LightGbmLearner with the real library.</summary>
public class NativeTrainingTests
{
    private static readonly IDataHandle Test = TrainingData.Create(LightGbmObjective.Regression, rows: 300, seed: 2);

    private static IModel Fit(LightGbmObjective objective, int iterations = 100)
        => new LightGbmLearner(options: TrainingData.Options(objective, iterations))
            .Fit(new LearnerInput(TrainingData.Create(objective, rows: 3000)));

    private static float[] Labels(LightGbmObjective objective)
        => [.. TestHelper.CollectFloatArray(Test, "Features").Select(x => TrainingData.Label(objective, x))];

    [NativeTheory]
    [InlineData(LightGbmObjective.Regression)]
    [InlineData(LightGbmObjective.RegressionMae)]
    [InlineData(LightGbmObjective.Huber)]
    [InlineData(LightGbmObjective.Poisson)]
    [InlineData(LightGbmObjective.Tweedie)]
    public void RegressionObjectives_PredictTheLabel(LightGbmObjective objective)
    {
        var scores = TestHelper.CollectFloat(Fit(objective).Transform.Apply(Test), "Score");
        var labels = Labels(objective);
        float mean = labels.Average();
        double error = labels.Zip(scores, (l, s) => Math.Abs(l - s)).Sum();
        double baseline = labels.Sum(l => Math.Abs(l - mean));
        Assert.True(error < 0.5 * baseline, $"Absolute error {error}, against {baseline} for the mean.");
    }

    [NativeFact]
    public void Binary_Learns()
    {
        var predicted = TestHelper.CollectBool(Fit(LightGbmObjective.Binary).Transform.Apply(Test), "PredictedLabel");
        double accuracy = Labels(LightGbmObjective.Binary).Zip(predicted, (l, p) => l == 1 == p ? 1.0 : 0).Average();
        Assert.True(accuracy > 0.85, $"Accuracy {accuracy}");
    }

    [NativeFact]
    public void Multiclass_Learns()
    {
        var predicted = TestHelper.CollectUint(Fit(LightGbmObjective.Multiclass).Transform.Apply(Test), "PredictedLabel");
        double accuracy = Labels(LightGbmObjective.Multiclass).Zip(predicted, (l, p) => l == p ? 1.0 : 0).Average();
        Assert.True(accuracy > 0.75, $"Accuracy {accuracy}");
    }

    [NativeFact]
    public void Ranking_OrdersTheRowsOfAGroup()
    {
        var scores = TestHelper.CollectFloat(Fit(LightGbmObjective.Ranking).Transform.Apply(Test), "Score");
        var labels = Labels(LightGbmObjective.Ranking);
        int right = 0, pairs = 0;
        for (int i = 0; i < labels.Length; i++)
            for (int j = i / 10 * 10; j < i / 10 * 10 + 10; j++)
                if (labels[i] > labels[j])
                {
                    pairs++;
                    if (scores[i] > scores[j]) right++;
                }
        Assert.True(right > 0.8 * pairs, $"{right} of {pairs} pairs in order");
    }

    [NativeFact]
    public void FeatureImportance_IsHighestForTheFeatureThatMatters()
    {
        var data = TrainingData.Create(TrainingData.Features(300, 1), x => x[2]);
        var model = new LightGbmLearner(options: TrainingData.Options(LightGbmObjective.Regression)).Fit(new LearnerInput(data));
        var importance = Assert.IsType<TreeEnsembleParameters>(model.Parameters).FeatureImportance!;
        Assert.Equal(4, importance.Length);
        Assert.Equal(2, Array.IndexOf(importance, importance.Max()));
    }

    [NativeFact]
    public void ScalarFeatureColumn_Trains()
    {
        var data = InMemoryDataHandle.FromColumns(
            ("X", Enumerable.Range(0, 100).Select(i => (double)i).ToArray()),
            ("Y", Enumerable.Range(0, 100).Select(i => i >= 50).ToArray()));
        var model = new LightGbmLearner("Y", "X", TrainingData.Options(LightGbmObjective.Binary)).Fit(new LearnerInput(data));
        // LightGBM puts neighbouring values in one bin, so the rows beside the boundary may be wrong.
        int wrong = TestHelper.CollectBool(data, "Y")
            .Zip(TestHelper.CollectBool(model.Transform.Apply(data), "PredictedLabel"), (y, p) => y != p).Count(w => w);
        Assert.True(wrong <= 2, $"{wrong} rows wrong");
    }

    [NativeTheory]
    [InlineData(1)]
    [InlineData(4)]
    public void SameSeed_SameModel_AnotherSeed_AnotherModel(int threads)
    {
        var data = TrainingData.Create(LightGbmObjective.Regression, rows: 2000);
        List<float> Scores(int seed) => TestHelper.CollectFloat(new LightGbmLearner(
            options: TrainingData.Options(LightGbmObjective.Regression) with
            {
                Seed = seed, BaggingFraction = 0.5, BaggingFrequency = 1, NumberOfThreads = threads
            }).Fit(new LearnerInput(data)).Transform.Apply(Test), "Score");

        var first = Scores(1);
        for (int i = 0; i < 5; i++)
            Assert.Equal(first, Scores(1));
        Assert.NotEqual(first, Scores(2));
    }

    /// <summary>
    /// Validation labels that contradict what training learns after a few rounds. The model must be the
    /// one of the best round, not the one of the round at which training stopped.
    /// </summary>
    [NativeTheory]
    [InlineData(LightGbmObjective.Regression, BoostingType.Gbdt)]
    [InlineData(LightGbmObjective.Regression, BoostingType.Dart)]
    [InlineData(LightGbmObjective.Regression, BoostingType.Goss)]
    [InlineData(LightGbmObjective.Regression, BoostingType.RandomForest)]
    [InlineData(LightGbmObjective.Binary, BoostingType.Gbdt)]
    [InlineData(LightGbmObjective.Multiclass, BoostingType.Gbdt)]
    [InlineData(LightGbmObjective.Poisson, BoostingType.Gbdt)]
    [InlineData(LightGbmObjective.Ranking, BoostingType.Gbdt)]
    public void EarlyStopping_KeepsTheBestRound_ByDefaultAfter10Worse(LightGbmObjective objective, BoostingType boosting)
        => AssertKeepsTheBestRound(objective, boosting, rounds: null, patience: 10);

    [NativeFact]
    public void EarlyStoppingRounds_DecideHowLongToWait()
        => AssertKeepsTheBestRound(LightGbmObjective.Regression, BoostingType.Gbdt, rounds: 4, patience: 4);

    private static void AssertKeepsTheBestRound(LightGbmObjective objective, BoostingType boosting, int? rounds, int patience)
    {
        var random = new Random(3);
        var noisy = TrainingData.Create(TrainingData.Features(200, 1), x => TrainingData.Label(objective, random.Next(2) == 0 ? x : [2 * random.NextSingle(), 5, 0.5f, 3]));
        var validation = TrainingData.Create(objective, rows: 100, seed: 8);
        var options = TrainingData.Options(objective, 300) with
        {
            EarlyStoppingRounds = rounds, LearningRate = 0.3, MinDataInLeaf = 2, Boosting = boosting,
            BaggingFraction = boosting == BoostingType.RandomForest ? 0.5 : 1,
            BaggingFrequency = boosting == BoostingType.RandomForest ? 1 : 0
        };
        var learner = new LightGbmLearner(options: options);
        var metrics = new List<double>();
        learner.Progress.Subscribe(new Observer(e => metrics.Add(e.MetricValue!.Value)));

        var model = learner.Fit(new LearnerInput(noisy, validation));

        double bestMetric = objective == LightGbmObjective.Ranking ? metrics.Max() : metrics.Min();
        int best = metrics.IndexOf(bestMetric) + 1;
        Assert.Equal(best + patience, metrics.Count);

        // The booster after exactly `best` rounds, never having seen the validation data.
        using var expected = NativeBooster.Train(noisy, options with { NumberOfIterations = best });
        var rows = TestHelper.CollectFloatArray(Test, "Features").ToArray();
        var ensemble = Assert.IsType<TreeEnsembleParameters>(model.Parameters).Ensemble;
        Assert.Equal(best, ensemble.Trees.Count / ensemble.NumberOfClasses);
        Assert.Equal(expected.Predict(rows, raw: true), rows.Select(r => ensemble.Score(r)));
    }

    [NativeFact]
    public void Validation_WithoutEarlyStopping_KeepsEveryRound()
    {
        // Labels that have nothing to do with the features, so that early stopping would end this at once.
        var model = Learner(rounds: 0).Fit(TrainingData.Create(LightGbmObjective.Regression), validation: Unrelated);
        Assert.Equal(30, Assert.IsType<TreeEnsembleParameters>(model.Parameters).Ensemble.Trees.Count);

        var stopped = Learner(rounds: null).Fit(TrainingData.Create(LightGbmObjective.Regression), validation: Unrelated);
        Assert.InRange(Assert.IsType<TreeEnsembleParameters>(stopped.Parameters).Ensemble.Trees.Count, 1, 19);

        static LightGbmLearner Learner(int? rounds)
            => new(options: TrainingData.Options(LightGbmObjective.Regression, 30) with { EarlyStoppingRounds = rounds });
    }

    [NativeFact]
    public void TheBestRound_IsKept_AlsoWhenNothingStoppedEarly()
    {
        var metrics = new List<double>();
        var learner = new LightGbmLearner(options: TrainingData.Options(LightGbmObjective.Regression, 30) with { EarlyStoppingRounds = 100 });
        learner.Progress.Subscribe(new Observer(e => metrics.Add(e.MetricValue!.Value)));

        var model = learner.Fit(TrainingData.Create(LightGbmObjective.Regression), validation: Unrelated);

        Assert.Equal(30, metrics.Count);
        int best = metrics.IndexOf(metrics.Min()) + 1;
        Assert.InRange(best, 1, 29);
        Assert.Equal(best, Assert.IsType<TreeEnsembleParameters>(model.Parameters).Ensemble.Trees.Count);
    }

    private static IDataHandle Unrelated
    {
        get
        {
            var random = new Random(5);
            return TrainingData.Create(TrainingData.Features(100, 8), _ => 10 * random.NextSingle());
        }
    }

    [NativeFact]
    public void Progress_ReportsEveryRoundAndCompletes()
    {
        var learner = new LightGbmLearner(options: TrainingData.Options(LightGbmObjective.Regression, 5));
        var events = new List<ProgressEvent>();
        var observer = new Observer(events.Add);
        learner.Progress.Subscribe(observer);
        learner.Fit(new LearnerInput(TrainingData.Create(LightGbmObjective.Regression)));

        Assert.Equal([0, 1, 2, 3, 4], events.Select(e => e.Epoch!.Value));
        Assert.Equal(events.OrderByDescending(e => e.MetricValue), events);
        Assert.True(observer.Completed);
    }

    [NativeFact]
    public async Task FitAsync_StopsWhenCancelled()
    {
        using var source = new CancellationTokenSource();
        var learner = new LightGbmLearner(options: TrainingData.Options(LightGbmObjective.Regression, 200));
        int rounds = 0;
        learner.Progress.Subscribe(new Observer(_ => { if (++rounds == 3) source.Cancel(); }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => learner.FitAsync(new LearnerInput(TrainingData.Create(LightGbmObjective.Regression)), source.Token));
        Assert.Equal(3, rounds);
    }

    public static TheoryData<string, string, LightGbmOptions> InvalidOptions() => new()
    {
        { "negative learning rate", "learning_rate", new() { LearningRate = -1 } },
        { "learning rate that is not a number", "learning_rate", new() { LearningRate = double.NaN } },
        { "one leaf", "num_leaves", new() { NumberOfLeaves = 1 } },
        { "feature fraction above 1", "feature_fraction", new() { FeatureFraction = 1.5 } },
        { "one bin", "max_bin", new() { MaxBin = 1 } },
        { "Tweedie power", "tweedie_variance_power", new() { Objective = LightGbmObjective.Tweedie, TweedieVariancePower = 3 } },
        { "random forest without sampling", "bagging_freq", new() { Boosting = BoostingType.RandomForest } },
        { "no class count", "Number of classes should be specified", new() { Objective = LightGbmObjective.Multiclass } },
        { "label beyond the class count", "Label must be in [0, 2)", new() { Objective = LightGbmObjective.Multiclass, NumberOfClasses = 2 } },
        { "negative counts", "at least one target label is negative", new() { Objective = LightGbmObjective.Poisson } },
    };

    /// <summary>The message is LightGBM's own. Reading it must not free the buffer LightGBM keeps it in.</summary>
    [NativeTheory]
    [MemberData(nameof(InvalidOptions))]
    public void InvalidOptionsOrLabels_Throw(string name, string expected, LightGbmOptions options)
    {
        Assert.NotEmpty(name);
        var data = TrainingData.Create(TrainingData.Features(100, 1), x => MathF.Round(3 * x[0]) is var y && options.Objective == LightGbmObjective.Multiclass ? Math.Abs(y) : y);
        for (int i = 0; i < 3; i++)
        {
            var error = Assert.Throws<InvalidOperationException>(() => new LightGbmLearner(options: options).Fit(new LearnerInput(data)));
            Assert.StartsWith("LightGBM error: ", error.Message);
            Assert.Contains(expected, error.Message);
        }
    }

    /// <summary>LightGBM itself takes 1.5 as class 1, and learns nothing from one class without a word.</summary>
    [NativeTheory]
    [InlineData(1.5f, "Row 7 of the label 'Label' is 1.5, but a class is a whole number from 0.")]
    [InlineData(float.NaN, "Row 7 of the label 'Label' is NaN, but a class is a whole number from 0.")]
    public void ClassesThatAreNoWholeNumbers_Throw(float label, string expected)
    {
        var features = TrainingData.Features(100, 1);
        var wrong = TrainingData.Create(features, x => x == features[7] ? label : TrainingData.Label(LightGbmObjective.Multiclass, x));
        var right = TrainingData.Create(LightGbmObjective.Multiclass);
        var learner = ILearner.LightGbmMulticlass(3);

        Assert.StartsWith(expected, Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(wrong))).Message);
        Assert.StartsWith(expected, Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(right, wrong))).Message);
    }

    [NativeFact]
    public void OnlyOneClass_Throws_ButNotInValidation()
    {
        var one = TrainingData.Create(TrainingData.Features(100, 1), _ => 2);
        var learner = ILearner.LightGbmMulticlass(3);

        Assert.StartsWith("Every row of the label 'Label' has class 2.",
            Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(one))).Message);
        learner.Fit(new LearnerInput(TrainingData.Create(LightGbmObjective.Multiclass), one));
    }

    /// <summary>LightGBM itself takes 0.5 and 2 as yes, and -1 and NaN as no.</summary>
    [NativeTheory]
    [InlineData(0.5f, "0.5")]
    [InlineData(2f, "2")]
    [InlineData(-1f, "-1")]
    [InlineData(float.NaN, "NaN")]
    public void YesNoLabelsOtherThan0And1_Throw(float label, string shown)
    {
        string expected = $"Row 7 of the label 'Label' is {shown}, but a yes/no label is true or false, or 1 or 0.";
        var features = TrainingData.Features(100, 1);
        var wrong = TrainingData.Create(features, x => x == features[7] ? label : TrainingData.Label(LightGbmObjective.Binary, x));
        var learner = ILearner.LightGbmBinaryClassification();

        Assert.StartsWith(expected, Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(wrong))).Message);
        Assert.StartsWith(expected, Assert.Throws<InvalidOperationException>(
            () => learner.Fit(new LearnerInput(TrainingData.Create(LightGbmObjective.Binary), wrong))).Message);
    }

    [NativeTheory]
    [InlineData(1, "yes")]
    [InlineData(0, "no")]
    public void OnlyYesOrOnlyNo_Throws_ButNotInValidation(float label, string shown)
    {
        var one = TrainingData.Create(TrainingData.Features(100, 1), _ => label);
        var learner = ILearner.LightGbmBinaryClassification();

        Assert.StartsWith($"Every row of the label 'Label' is {shown}.",
            Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(one))).Message);
        learner.Fit(new LearnerInput(TrainingData.Create(LightGbmObjective.Binary), one));
    }

    [NativeFact]
    public void NoRows_Throws()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => new LightGbmLearner().Fit(new LearnerInput(TrainingData.Create([], _ => 0))));
        Assert.Contains("no rows", error.Message);
    }

    [NativeTheory]
    [InlineData(1)]
    [InlineData(3)]
    public void RowsOfDifferentLengths_Throw(int length)
    {
        float[][] features = [.. Enumerable.Range(0, 50).Select(i => new float[] { i, 2 * i })];
        features[7] = new float[length];
        var error = Assert.Throws<InvalidOperationException>(
            () => new LightGbmLearner().Fit(new LearnerInput(TrainingData.Create(features, x => x[0]))));
        Assert.Contains($"Row 7 of 'Features' has {length} values, but the first row has 2", error.Message);
    }

    /// <summary>LightGBM itself accepts this, and reads beyond the end of the validation rows.</summary>
    [NativeFact]
    public void ValidationWithAnotherWidth_Throws()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new LightGbmLearner().Fit(new LearnerInput(
            TrainingData.Create(LightGbmObjective.Regression),
            TrainingData.Create([.. Enumerable.Range(0, 50).Select(i => new float[] { i })], x => x[0]))));
        Assert.Contains("1 values per row in the validation data, but 4 in the training data", error.Message);
    }

    [NativeFact]
    public void ParallelTraining_IsIndependent()
    {
        var data = TrainingData.Create(LightGbmObjective.Regression);
        var options = TrainingData.Options(LightGbmObjective.Regression);
        List<float> Scores() => TestHelper.CollectFloat(
            new LightGbmLearner(options: options).Fit(new LearnerInput(data, data)).Transform.Apply(Test), "Score");

        var expected = Scores();
        Parallel.For(0, 50, new() { MaxDegreeOfParallelism = 4 }, i =>
        {
            Assert.Equal(expected, Scores());
            var error = Assert.Throws<InvalidOperationException>(
                () => new LightGbmLearner(options: options with { MaxBin = -i }).Fit(new LearnerInput(data)));
            Assert.Contains("max_bin", error.Message);
        });
    }

    private sealed class Observer(Action<ProgressEvent> onNext) : IObserver<ProgressEvent>
    {
        public bool Completed { get; private set; }
        public void OnNext(ProgressEvent value) => onNext(value);
        public void OnCompleted() => Completed = true;
        public void OnError(Exception error) { }
    }
}
