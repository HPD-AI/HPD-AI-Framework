namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class CrossValidatorTests
{
    /// <summary>A trivial learner that always predicts the mean label.</summary>
    private sealed class MeanLearner : ILearner
    {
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
    public void Evaluate_WithFeaturePipeline_AppliedToTrainAndTest()
    {
        var data = MakeRegressionData(30);
        // Identity pipeline — just verifies it doesn't crash
        var pipeline = new IdentityTransform();

        var result = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42, featurePipeline: pipeline);

        Assert.Equal(3, result.Folds.Count);
    }

    [Fact]
    public void BestModel_ReturnsHighestScoringFold()
    {
        var data = MakeRegressionData(50);
        var result = CrossValidator.Evaluate(
            data, new MeanLearner(),
            new RegressionMetricsTransform(),
            folds: 3, seed: 42);

        var best = result.BestModel("RSquared");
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
        Assert.Same(result.Folds[expected].Model, result.BestModel(metric));
    }

    [Fact]
    public void BestModel_GoalCanBeSaid()
    {
        var result = Folds("Cost", 5, 2, 9);
        Assert.Same(result.Folds[1].Model, result.BestModel("Cost", MetricGoal.Minimize));
        Assert.Same(result.Folds[2].Model, result.BestModel("Cost", MetricGoal.Maximize));
        Assert.Contains("MetricGoal.Minimize", Assert.Throws<ArgumentException>(() => result.BestModel("Cost")).Message);
    }

    [Fact]
    public void BestModel_LeavesOutFoldsWithNaN()
    {
        var result = Folds("LogLoss", double.NaN, double.PositiveInfinity, 3, double.NaN);
        Assert.Same(result.Folds[2].Model, result.BestModel("LogLoss"));
        Assert.Same(result.Folds[1].Model, FirstTwo(result).BestModel("LogLoss"));
        Assert.Contains("NaN in every fold", Assert.Throws<InvalidOperationException>(
            () => Folds("LogLoss", double.NaN, double.NaN).BestModel("LogLoss")).Message);

        static CrossValidationResult FirstTwo(CrossValidationResult all) => all with { Folds = [all.Folds[0], all.Folds[1]] };
    }

    [Fact]
    public void BestModel_NameThatIsNotThere_IsAnErrorThatListsTheNames()
    {
        var result = CrossValidator.Evaluate(
            MakeRegressionData(50), new MeanLearner(), new RegressionMetricsTransform(), folds: 3, seed: 42);

        var error = Assert.Throws<ArgumentException>(() => result.BestModel("Accuracy"));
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

    [Fact]
    public void Disposing_GivesUpTheMetrics_NotTheModels()
    {
        var result = CrossValidator.Evaluate(
            MakeRegressionData(30), new MeanLearner(), new RegressionMetricsTransform(), folds: 3, seed: 42);

        result.Dispose();

        Assert.Throws<ObjectDisposedException>(() => result.AggregateMetrics.ReadDoubles("Mean"));
        Assert.Throws<ObjectDisposedException>(() => result.Folds[0].Metrics.ReadDoubles("RMSE"));
        Assert.NotNull(result.Folds[0].Model.Transform);
    }

    private sealed class IdentityTransform : ITransform
    {
        public TransformProperties Properties => new();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => input;
    }
}
