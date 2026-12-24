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

        public ISchema GetOutputSchema(ISchema inputSchema) =>
            new SchemaBuilder().AddColumn<double>("Score").Build();

        public IModel Fit(LearnerInput input)
        {
            // Compute mean of Label column
            double sum = 0;
            int count = 0;
            using var cursor = input.TrainData.GetCursor(["Label"]);
            while (cursor.MoveNext())
            {
                sum += cursor.Current.GetValue<double>("Label");
                count++;
            }
            double mean = count > 0 ? sum / count : 0;

            var transform = new ConstantScoreTransform(mean);
            _progress.OnCompleted();
            return new Model(transform, new EmptyParameters());
        }

        public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
            => Task.Run(() => Fit(input), ct);
    }

    private sealed class EmptyParameters : ILearnedParameters;

    private sealed class ConstantScoreTransform : ITransform
    {
        private readonly double _score;
        public ConstantScoreTransform(double score) => _score = score;
        public TransformProperties Properties => new();
        public ISchema GetOutputSchema(ISchema inputSchema) =>
            inputSchema.MergeHorizontal(
                new SchemaBuilder().AddColumn<double>("Score").Build(),
                ConflictPolicy.LastWriterWins);

        public IDataHandle Apply(IDataHandle input)
        {
            int n = (int)(input.RowCount ?? 0);
            var scores = new double[n];
            Array.Fill(scores, _score);

            // Copy label column
            var labels = new double[n];
            using var cursor = input.GetCursor(["Label"]);
            int i = 0;
            while (cursor.MoveNext() && i < n)
                labels[i++] = cursor.Current.GetValue<double>("Label");

            return InMemoryDataHandle.FromColumns(
                ("Label", labels),
                ("Score", scores));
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
        Assert.NotNull(agg.Schema.FindByName("Metric"));
        Assert.NotNull(agg.Schema.FindByName("Mean"));
        Assert.NotNull(agg.Schema.FindByName("StdDev"));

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
                i, new Model(new IdentityTransform(), new EmptyParameters()), InMemoryDataHandle.FromColumns((metric, new[] { value }))))],
            InMemoryDataHandle.FromColumns(("Metric", Array.Empty<string>())));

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
        var nothing = new SchemaBuilder().Build();
        ITransform[] all =
        [
            new BinaryClassificationMetricsTransform(), new MulticlassMetricsTransform(), new RegressionMetricsTransform(),
            new RankingMetricsTransform(), new ClusteringMetricsTransform()
        ];
        foreach (var column in all.SelectMany(t => t.GetOutputSchema(nothing).Columns))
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
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => input;
    }
}
