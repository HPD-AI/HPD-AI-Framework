namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class CrossValidatorTests
{
    /// <summary>A trivial learner that always predicts the mean label.</summary>
    private sealed class MeanLearner : ILearner
    {
        public bool LearnsFromLabels => true;
        private readonly ProgressSubject _progress = new();
        public IObservable<ProgressEvent> Progress => _progress;

        public DataSchema GetOutputSchema(DataSchema inputSchema) =>
            new(new DataField("Score", DataType.Float64));

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            // Compute mean of Label column
            var labels = input.TrainData.ReadDoubles("Label");
            double mean = labels.Length > 0 ? labels.Average() : 0;

            var transform = new ConstantScoreTransform(mean);
            _progress.OnCompleted();
            return new Model(transform, new EmptyParameters(), Contract: null);
        }
    }

    private sealed class EmptyParameters : ILearnedParameters;

    private sealed class ConstantScoreTransform : ITransform
    {
        private readonly double _score;
        public ConstantScoreTransform(double score) => _score = score;
        public TransformProperties Properties => new();
        public DataSchema GetOutputSchema(DataSchema inputSchema) =>
            inputSchema.With(new DataField("Score", DataType.Float64));

        public IDataHandle Apply(IDataHandle input)
        {
            var labels = input.ReadDoubles("Label");
            var scores = new double[labels.Length];
            Array.Fill(scores, _score);

            return Table.From(("Label", labels), ("Score", scores));
        }
    }

    private static IDataHandle MakeRegressionData(int n, int seed = 42)
    {
        var rng = new Random(seed);
        var labels = new double[n];
        for (int i = 0; i < n; i++)
            labels[i] = rng.NextDouble() * 10;
        var scores = new double[n]; // dummy, not used by learner
        return TestHelper.RegressionData(labels, scores);
    }

    [Fact]
    public void Evaluate_ReturnsFoldCountResults()
    {
        var data = MakeRegressionData(30);
        var result = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        Assert.Equal(3, result.Folds.Count);
    }

    [Fact]
    public void Evaluate_EachFoldHasModelAndMetrics()
    {
        var data = MakeRegressionData(30);
        var result = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        Assert.All(result.Folds, fold =>
        {
            Assert.NotNull(fold.Model);
            Assert.NotNull(fold.Metrics);
            Assert.NotNull(fold.Model.Transform);
        });
    }

    [Fact]
    public void Evaluate_AggregateHasMetricMeanStdDev()
    {
        var data = MakeRegressionData(30);
        var result = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        var agg = result.AggregateMetrics;
        Assert.NotNull(agg.Schema.Find("Metric"));
        Assert.NotNull(agg.Schema.Find("Mean"));
        Assert.NotNull(agg.Schema.Find("StdDev"));

        int rows = TestHelper.CountRows(agg);
        Assert.True(rows > 0, "Should have at least one aggregate metric row");
    }

    [Fact]
    public void Evaluate_WithStepsBeforeTheLearner_AppliesThemToTrainAndTest()
    {
        var data = MakeRegressionData(30);

        var result = CrossValidator.Evaluate(
            data, new IdentityTransform() | (ILearner)new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        Assert.Equal(3, result.Folds.Count);
    }

    /// <summary>
    /// The labels are noise and every row has a key of its own, so no model can do better than the mean. An encoding of
    /// the keys that has seen all rows knows every label, and looks perfect. Given as a learner it is fitted inside each
    /// fold, and shows what it is worth.
    /// </summary>
    [Fact]
    public void WhatIsLearnedBeforeTheLearner_IsFittedInsideEachFold()
    {
        var random = new Random(1);
        var data = Table.From(
            ("Key", Enumerable.Range(0, 200).Select(i => (long)i).ToArray()),
            ("Label", Enumerable.Range(0, 200).Select(_ => random.NextDouble()).ToArray()));

        double Error(ILearner learner) => TestHelper.CollectDouble(
            CrossValidator.Evaluate(data, learner, new RegressionMetricsTransform(), folds: 4, seed: 3).AggregateMetrics, "Mean")[1];

        // What the ready transform of the old featurePipeline could do: it saw the test rows.
        var fittedOnAll = new KeyMeans().Fit(new LearnerInput(data)).Transform;
        double leaked = Error(fittedOnAll | (ILearner)new Copy());
        double honest = Error(new KeyMeans().WithoutCrossFit() | (ILearner)new Copy());

        Assert.Equal(0, leaked, 1e-9);
        Assert.True(honest > 0.05, $"{honest}");
    }

    /// <summary>The mean label of each key, as the score.</summary>
    private sealed class KeyMeans : ILearner
    {
        public bool LearnsFromLabels => true;
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Score", DataType.Float64));

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            var keys = input.TrainData.ReadDoubles("Key");
            var labels = input.TrainData.ReadDoubles("Label");
            var means = keys.Zip(labels).GroupBy(p => p.First).ToDictionary(g => g.Key, g => g.Average(p => p.Second));
            return new Model(new Encode(means, labels.Average()), new EmptyParameters(), Contract: null);
        }

        private sealed class Encode(Dictionary<double, double> means, double mean) : ITransform
        {
            public TransformProperties Properties => new();
            public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Score", DataType.Float64));

            public IDataHandle Apply(IDataHandle input) => Table.From(
                ("Key", input.ReadDoubles("Key")),
                ("Label", input.ReadDoubles("Label")),
                ("Score", input.ReadDoubles("Key").Select(k => means.GetValueOrDefault(k, mean)).ToArray()));
        }
    }

    /// <summary>Learns nothing: the score that is there is the answer.</summary>
    private sealed class Copy : ILearner
    {
        public bool LearnsFromLabels => false;
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input, CancellationToken ct = default)
            => new Model(new IdentityTransform(), new EmptyParameters(), Contract: null);
    }

    [Fact]
    public void BestModel_ReturnsHighestScoringFold()
    {
        var data = MakeRegressionData(50);
        var result = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        var best = result.ModelOfBestTestFold("RSquared");
        Assert.NotNull(best);
    }

    /// <summary>One fold for each value, with models that can be told apart.</summary>
    private static CrossValidationResult Folds(string metric, params double[] values)
        => new([.. values.Select((value, i) => new CrossValidationFold(
                i, new Model(new IdentityTransform(), new EmptyParameters(), Contract: null), Table.From((metric, new[] { value }))))],
            Table.From(("Metric", Array.Empty<string>())));

    [Theory]
    [InlineData("RMSE", 1)]
    [InlineData("LogLoss", 1)]
    [InlineData("DaviesBouldinIndex", 1)]
    [InlineData("Accuracy", 2)]
    [InlineData("NDCG@3", 2)]
    public void BestModel_KnowsWhichWayAMetricIsBetter(string metric, int expected)
    {
        var result = Folds(metric, 0.5, 0.2, 0.9, 0.2, 0.9);
        Assert.Same(result.Folds[expected].Model, result.ModelOfBestTestFold(metric));
    }

    [Fact]
    public void BestModel_GoalCanBeSaid()
    {
        var result = Folds("Cost", 5, 2, 9);
        Assert.Same(result.Folds[1].Model, result.ModelOfBestTestFold("Cost", MetricGoal.Minimize));
        Assert.Same(result.Folds[2].Model, result.ModelOfBestTestFold("Cost", MetricGoal.Maximize));
        Assert.Contains("MetricGoal.Minimize", Assert.Throws<ArgumentException>(() => result.ModelOfBestTestFold("Cost")).Message);
    }

    [Fact]
    public void BestModel_LeavesOutFoldsWithNaN()
    {
        var result = Folds("LogLoss", double.NaN, double.PositiveInfinity, 3, double.NaN);
        Assert.Same(result.Folds[2].Model, result.ModelOfBestTestFold("LogLoss"));
        Assert.Same(result.Folds[1].Model, FirstTwo(result).ModelOfBestTestFold("LogLoss"));
        Assert.Contains("NaN in every fold", Assert.Throws<InvalidOperationException>(
            () => Folds("LogLoss", double.NaN, double.NaN).ModelOfBestTestFold("LogLoss")).Message);

        static CrossValidationResult FirstTwo(CrossValidationResult all) => all with { Folds = [all.Folds[0], all.Folds[1]] };
    }

    [Fact]
    public void BestModel_NameThatIsNotThere_IsAnErrorThatListsTheNames()
    {
        var result = CrossValidator.Evaluate(
            MakeRegressionData(50), new MeanLearner(), new RegressionMetricsTransform(), folds: 3, seed: 42);

        var error = Assert.Throws<ArgumentException>(() => result.ModelOfBestTestFold("Accuracy"));
        Assert.Contains("no metric 'Accuracy'", error.Message);
        Assert.Contains("RMSE", error.Message);
    }

    [Fact]
    public void EveryMetricOfTheLibrary_HasAGoal()
    {
        var nothing = new DataSchema([]);
        ITransform[] all =
        [
            new BinaryClassificationMetricsTransform(), new MulticlassMetricsTransform(), new RegressionMetricsTransform(),
            new RankingMetricsTransform(), new ClusteringMetricsTransform()
        ];
        foreach (var column in all.SelectMany(t => t.GetOutputSchema(nothing).Fields))
            Assert.True(MetricGoals.Find(column.Name) is not null, $"{column.Name} has no goal in MetricGoals.");
    }

    [Fact]
    public void Evaluate_DeterministicWithSeed()
    {
        var data = MakeRegressionData(30);

        var r1 = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        var r2 = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        // Aggregate means should be identical
        var means1 = TestHelper.CollectDouble(r1.AggregateMetrics, "Mean");
        var means2 = TestHelper.CollectDouble(r2.AggregateMetrics, "Mean");

        Assert.Equal(means1.Count, means2.Count);
        for (int i = 0; i < means1.Count; i++)
            Assert.Equal(means1[i], means2[i], 1e-10);
    }

    private sealed class IdentityTransform : ITransform
    {
        public TransformProperties Properties => new();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => input;
    }
}
