namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Weights, groups and categories through the public learner.</summary>
public class TrainingColumnTests
{
    private static readonly LightGbmOptions Regression = TrainingData.Options(LightGbmObjective.Regression, 60) with { MinDataInLeaf = 2 };
    private static readonly LightGbmOptions Ranking = TrainingData.Options(LightGbmObjective.Ranking, 60);

    private static List<float> Scores(IModel model, IDataHandle data) => TestHelper.CollectFloat(model.Apply(data), "Score");

    private static Exception FitError<T>(LightGbmOptions options, IDataHandle data, IDataHandle? validation = null) where T : Exception
        => Assert.Throws<T>(() => new LightGbmLearner(options: options).Fit(new LearnerInput(data, validation)));

    // ── Weights ──

    /// <summary>Half of the rows say 0 and half say 10, for the same feature. The weights decide who is right.</summary>
    [NativeTheory]
    [InlineData(1f, 1f, 5f)]
    [InlineData(1f, 0f, 0f)]
    [InlineData(0f, 1f, 10f)]
    [InlineData(1f, 3f, 7.5f)]
    public void Weights_DecideHowMuchARowCounts(float weightOf0, float weightOf10, float expected)
    {
        var data = InMemoryDataHandle.FromColumns(
            ("Features", Enumerable.Range(0, 200).Select(i => new float[] { i / 2 }).ToArray()),
            ("Label", Enumerable.Range(0, 200).Select(i => i % 2 * 10f).ToArray()),
            ("Importance", Enumerable.Range(0, 200).Select(i => i % 2 == 0 ? weightOf0 : weightOf10).ToArray()));

        var model = new LightGbmLearner(options: Regression with { WeightColumn = "Importance" }).Fit(data);

        // Without the weight column: it is not needed to predict.
        Assert.Equal(expected, model.PredictOne(("Features", new[] { 40f })).GetValue<float>("Score"), 0.01);
    }

    [NativeFact]
    public void Weights_CountInTheValidationMetric()
    {
        var train = TrainingData.Create(LightGbmObjective.Regression);
        var validation = TrainingData.Create(LightGbmObjective.Regression, seed: 8);
        double Metric(string? weightColumn)
        {
            var learner = new LightGbmLearner(options: TrainingData.Options(LightGbmObjective.Regression, 1) with { WeightColumn = weightColumn, LearningRate = 1e-9 });
            double metric = 0;
            learner.Progress.Subscribe(new Observer(e => metric = e.MetricValue!.Value));
            learner.Fit(new LearnerInput(train, validation));
            return metric;
        }

        Assert.NotEqual(Metric(null), Metric("Weight"));
    }

    [NativeTheory]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void AnInvalidWeight_IsNamed(float weight)
    {
        IDataHandle Data(float third) => InMemoryDataHandle.FromColumns(
            ("Features", new float[][] { [1], [2], [3] }), ("Label", new[] { 1f, 2, 3 }), ("W", new[] { 1f, 1, third }));
        var options = Regression with { WeightColumn = "W" };

        Assert.Contains("Row 2 of the weight column 'W'", FitError<InvalidOperationException>(options, Data(weight)).Message);
        Assert.Contains("Row 2 of the weight column 'W'", FitError<InvalidOperationException>(options, Data(1), Data(weight)).Message);
    }

    [NativeFact]
    public void OnlyZeroWeights_IsAnError()
        => Assert.Contains("Every weight in 'W' is 0", FitError<InvalidOperationException>(Regression with { WeightColumn = "W" },
            InMemoryDataHandle.FromColumns(("Features", new float[][] { [1], [2] }), ("Label", new[] { 1f, 2 }), ("W", new[] { 0f, 0 }))).Message);

    // ── Groups ──

    private static InMemoryDataHandle Grouped(string column, Func<int, string?> group)
    {
        var features = TrainingData.Features(300, 1);
        return InMemoryDataHandle.FromColumns(
            ("Features", features),
            ("Label", features.Select(x => TrainingData.Label(LightGbmObjective.Ranking, x)).ToArray()),
            (column, Enumerable.Range(0, 300).Select(group).ToArray()));
    }

    [NativeFact]
    public void AGroupColumnOfAnotherName_GivesTheSameModel()
    {
        var test = TrainingData.Create(LightGbmObjective.Ranking, seed: 2);
        var expected = Scores(new LightGbmLearner(options: Ranking).Fit(TrainingData.Create(LightGbmObjective.Ranking)), test);

        var model = new LightGbmLearner(options: Ranking with { GroupColumn = "Query" }).Fit(Grouped("Query", i => $"q{i / 10}"));

        Assert.Equal(expected, Scores(model, test));
    }

    [NativeFact]
    public void ScatteredOrMissingGroups_AreErrors()
    {
        var options = Ranking with { GroupColumn = "Query" };

        var scattered = FitError<InvalidOperationException>(options, Grouped("Query", i => $"q{i / 10 % 29}"));
        Assert.Contains("group q0 in 'Query'", scattered.Message);
        Assert.Contains("row 290", scattered.Message);
        Assert.Contains("Row 5 of the group column 'Query' has no value",
            FitError<InvalidOperationException>(options, Grouped("Query", i => i == 5 ? null : "q")).Message);
    }

    // ── Categories ──

    /// <summary>
    /// The label depends on the category code in no order, so one split on categories is worth many on amounts.
    /// </summary>
    [NativeFact]
    public void ACategory_IsLearnedInOneSplit()
    {
        static float Label(float[] x) => (int)x[0] * 7 % 5 < 2 ? 10 : 0;
        var data = TrainingData.Create([.. Enumerable.Range(0, 2000).Select(i => new float[] { i % 20, i % 3 })], Label);
        var options = Regression with { NumberOfIterations = 1, NumberOfLeaves = 2, LearningRate = 1, CategoricalL2Regularization = 0 };
        double Error(LightGbmOptions o) => Scores(new LightGbmLearner(options: o).Fit(data), data)
            .Zip(TestHelper.CollectFloat(data, "Label"), (s, l) => Math.Abs(s - l)).Average();

        Assert.True(Error(options) > 2);
        Assert.Equal(0, Error(options with { CategoricalFeatureIndices = [0] }), 1e-4);
    }

    [NativeFact]
    public void ManyCategories_InTwoFeatures_MatchTheNativePrediction()
    {
        var data = TrainingData.Create([.. TrainingData.Features(1000, 1).Select((x, i) => new[] { x[0], i % 6, x[2], x[3] })], x => TrainingData.Signal(x) + (int)x[1] * 5 % 6);
        var options = TrainingData.Options(LightGbmObjective.Regression) with { CategoricalFeatureIndices = [1, 3], MinDataPerCategoricalGroup = 5 };
        using var native = NativeBooster.Train(data, options);

        var ensemble = ((TreeEnsembleParameters)new LightGbmLearner(options: options).Fit(data).Parameters).Ensemble;

        var categorical = ensemble.Trees.SelectMany(t => t.SplitFeatures.Where((_, n) => t.IsCategoricalSplit[n])).Distinct().Order();
        Assert.Equal([1, 3], categorical);
        float[][] rows = TrainingData.Probes(ensemble);
        Assert.Equal(native.Predict(rows, raw: true), rows.Select(r => ensemble.Score(r)));
    }

    /// <summary>ValueToKey gives -1 to a value it does not know.</summary>
    [NativeFact]
    public void ANegativeCategory_IsMissing()
    {
        static float Label(float[] x) => x[0] is 1 or 3 ? 10 : 0;
        List<float> Scores(float missing)
        {
            float[][] rows = [.. Enumerable.Range(0, 600).Select(i => new[] { i % 6 == 5 ? missing : i % 6 })];
            var data = TrainingData.Create(rows, Label);
            var options = Regression with { CategoricalFeatureIndices = [0], MinDataPerCategoricalGroup = 1 };
            return TrainingColumnTests.Scores(new LightGbmLearner(options: options).Fit(data), data);
        }

        Assert.Equal(Scores(float.NaN), Scores(-1));
        Assert.Equal(0, Scores(-1)[5], 0.5);
        Assert.Equal(10, Scores(-1)[3], 0.5);
    }

    [NativeTheory]
    [InlineData(1.5f)]
    [InlineData(-1.5f)]
    [InlineData(16777218f)]
    [InlineData(float.PositiveInfinity)]
    public void AnInvalidCategory_IsNamed(float category)
    {
        IDataHandle Data(float value) => TrainingData.Create([[0, 1], [0, float.NaN], [0, value]], _ => 1);
        var options = Regression with { CategoricalFeatureIndices = [1] };

        Assert.Contains("Row 2 of 'Features'", FitError<InvalidOperationException>(options, Data(category)).Message);
        Assert.Contains("Row 2 of 'Features'", FitError<InvalidOperationException>(options, Data(2), Data(category)).Message);
    }

    [NativeTheory]
    [InlineData(-1)]
    [InlineData(4)]
    public void ACategoricalPositionThatDoesNotExist_IsAnError(int position)
        => Assert.Contains($"no categorical feature {position}", FitError<InvalidOperationException>(
            Regression with { CategoricalFeatureIndices = [position] }, TrainingData.Create(LightGbmObjective.Regression)).Message);

    // ── Initial model ──

    [Fact]
    public async Task AnInitialModel_IsRefused()
    {
        var data = TrainingData.Create(LightGbmObjective.Regression);
        var ensemble = new TreeEnsembleParameters(new TreeEnsemble([], 0));
        var initial = new Model(new TreeEnsembleScoringTransform(ensemble, "Features", TreeEnsembleScoringTransform.OutputMode.Regression), ensemble, Contract: null);
        var input = new LearnerInput(data, InitialModel: initial);

        Assert.Contains("InitialModel", Assert.Throws<NotSupportedException>(() => new LightGbmLearner().Fit(input)).Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => new LightGbmLearner().FitAsync(input));
    }

    [Fact]
    public void EarlyStopping_WithoutValidationData_IsRefused()
    {
        var error = FitError<InvalidOperationException>(
            Regression with { EarlyStoppingRounds = 5 }, TrainingData.Create(LightGbmObjective.Regression));

        Assert.Contains("EarlyStoppingRounds is 5", error.Message);
        Assert.Contains("ValidationData", error.Message);
    }

    [Fact]
    public void NegativeEarlyStoppingRounds_AreRefused()
    {
        var data = TrainingData.Create(LightGbmObjective.Regression);
        var error = FitError<InvalidOperationException>(Regression with { EarlyStoppingRounds = -1 }, data, data);
        Assert.Contains("EarlyStoppingRounds is -1", error.Message);
        Assert.Contains("Use 0", error.Message);
    }

    private sealed class Observer(Action<ProgressEvent> onNext) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => onNext(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
