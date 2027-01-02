namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.MulticlassClassification;
using HPD.ML.Recommendation;
using HPD.ML.Regression;
using HPD.ML.Transforms;

/// <summary>Predictions of real learners that later learners read, and which of them are cross-fitted.</summary>
public sealed class CrossFitJourneyTests
{
    private const int Rows = 120;

    // Nothing here says anything about Amount, Left or Plan: a model that knows them has seen the row.
    private static IDataHandle Noise(int seed = 1)
    {
        var random = new Random(seed);
        var columns = new List<(string, Array)>();
        for (int f = 0; f < 60; f++)
            columns.Add(($"F{f}", Enumerable.Range(0, Rows).Select(_ => (float)random.NextDouble()).ToArray()));
        columns.Add(("Amount", Enumerable.Range(0, Rows).Select(_ => (float)random.NextDouble()).ToArray()));
        columns.Add(("Left", Enumerable.Range(0, Rows).Select(_ => random.Next(2) == 0).ToArray()));
        columns.Add(("Plan", Enumerable.Range(0, Rows).Select(_ => (uint)random.Next(3)).ToArray()));
        columns.Add(("Time", Enumerable.Range(0, Rows).ToArray()));
        return ITransform.Concatenate("Features", [.. Enumerable.Range(0, 60).Select(f => $"F{f}")]).Apply(Table.From([.. columns]));
    }

    private static double Correlation(float[] a, float[] b)
    {
        double meanA = a.Average(), meanB = b.Average();
        return a.Zip(b).Sum(p => (p.First - meanA) * (p.Second - meanB))
            / Math.Sqrt(a.Sum(x => (x - meanA) * (x - meanA)) * b.Sum(x => (x - meanB) * (x - meanB)));
    }

    [Fact]
    public void ARegressionThatALaterLearnerReads_NoLongerShowsItTheAnswers()
    {
        var data = Noise();
        var amount = data.ToTable().ReadSingles("Amount");
        var first = new OrdinaryLeastSquaresLearner("Amount");

        var leaked = new Capture("Score");
        (first.WithoutCrossFit() | (ILearner)leaked).Fit(data);
        var honest = new Capture("Score");
        var model = (first | (ILearner)honest).Fit(data);

        Assert.True(Correlation(leaked.Data!.ReadSingles("Score"), amount) > 0.6);
        Assert.True(Math.Abs(Correlation(honest.Data!.ReadSingles("Score"), amount)) < 0.3);
        // What predicts later is the model of all rows.
        Assert.Equal(first.Fit(data).Apply(data).ToTable().ReadSingles("Score"), model.Apply(data).ToTable().ReadSingles("Score"));
    }

    public static TheoryData<string> Predictors => ["Logistic", "Svm", "NaiveBayes", "Multiclass", "Trees"];

    [Theory]
    [MemberData(nameof(Predictors))]
    public void AClassifierThatALaterLearnerReads_IsCrossFitted(string name)
    {
        var data = Noise();
        (ILearner first, string label) = name switch
        {
            "Logistic" => (ILearner.LogisticRegression("Left"), "Left"),
            "Svm" => (new LinearSvmLearner("Left", options: new() { Seed = 1 }), "Left"),
            "NaiveBayes" => (ILearner.NaiveBayes("Plan"), "Plan"),
            "Multiclass" => (ILearner.MulticlassLogisticRegression("Plan"), "Plan"),
            _ => (new HPD.ML.LightGBM.LightGbmLearner("Left", options: new() { Objective = HPD.ML.LightGBM.LightGbmObjective.Binary }), "Left")
        };
        // Only the calibrator of the SVM wants some; trees would stop at once on noise.
        var validation = name == "Svm" ? Noise(seed: 2) : null;
        var truth = data.ToTable().ReadSingles(label);
        double Right(Capture seen)
            => seen.Data!.ReadSingles("PredictedLabel").Zip(truth).Count(p => p.First == p.Second) / (double)Rows;

        var leaked = new Capture("Score");
        (first.WithoutCrossFit() | (ILearner)leaked).Fit(data, validation: validation);
        var honest = new Capture("Score");
        (first | (ILearner)honest).Fit(data, validation: validation);

        Assert.True(Right(leaked) - Right(honest) > 0.1, $"{Right(leaked)} and {Right(honest)}");
    }

    public static TheoryData<string> Unlabelled => ["KMeans", "IsolationForest"];

    [Theory]
    [MemberData(nameof(Unlabelled))]
    public void ALearnerThatSeesNoLabel_IsNotCrossFitted(string name)
    {
        var data = Noise();
        var first = name == "KMeans"
            ? new KMeansLearner(options: new() { NumberOfClusters = 3, Seed = 1 })
            : ILearner.IsolationForest(options: new() { Seed = 1 });
        var seen = new Capture("PredictedLabel");

        var model = (first | (ILearner)seen).Fit(data);

        Assert.Equal(model.Apply(data).ToTable().ReadSingles("PredictedLabel"), seen.Data!.ReadSingles("PredictedLabel"));
    }

    [Fact]
    public void EveryLearnerSaysRightWhetherItLearnsFromLabels()
    {
        string[] fromLabels =
        [
            "AveragedPerceptronLearner", "ImplicitMatrixFactorizationLearner", "LightGbmLearner", "LinearSvmLearner",
            "LogisticRegressionLearner", "MatrixFactorizationLearner", "MulticlassLogisticRegressionLearner",
            "MutualInfoFeatureSelectionLearner", "NaiveBayesLearner", "NeuralNetworkLearner", "OnlineGradientDescentLearner",
            "OrdinaryLeastSquaresLearner", "PoissonRegressionLearner", "SdcaLearner", "SdcaRegressionLearner", "TargetEncodeLearner"
        ];
        string[] not =
        [
            "BinNormalizeLearner", "DbscanLearner", "IsolationForestLearner", "KMeansLearner", "MeanVarianceNormalizeLearner",
            "MinMaxNormalizeLearner", "MiniBatchKMeansLearner", "MissingValueReplaceLearner", "OneHotEncodeLearner",
            "PcaLearner", "SsaAnomalyLearner", "SsaForecastingLearner", "TextFeaturizeLearner", "WordsLearner"
        ];
        Type[] from =
        [
            typeof(LogisticRegressionLearner), typeof(NaiveBayesLearner), typeof(OrdinaryLeastSquaresLearner),
            typeof(MatrixFactorizationLearner), typeof(HPD.ML.LightGBM.LightGbmLearner), typeof(KMeansLearner),
            typeof(IsolationForestLearner), typeof(MinMaxNormalizeLearner), typeof(HPD.ML.Text.WordsLearner),
            typeof(HPD.ML.TimeSeries.SsaForecastingLearner), typeof(HPD.ML.NeuralNetworks.NetworkOptions)
        ];
        // Pipelines and step settings answer from what they hold, which other tests show.
        var learners = from.Select(t => t.Assembly).Distinct().SelectMany(a => a.GetTypes())
            .Where(t => t.IsClass && !t.IsAbstract && t.IsAssignableTo(typeof(ILearner))
                && t.Name is not ("PipelineLearner" or "CrossFitLearner"))
            .ToList();
        // No answer depends on the settings of a built-in learner.
        bool Answer(Type t) => ((ILearner)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t)).LearnsFromLabels;

        Assert.Equal(fromLabels.Order(), learners.Where(Answer).Select(t => t.Name).Order());
        Assert.Equal(not.Order(), learners.Where(t => !Answer(t)).Select(t => t.Name).Order());
    }

    [Fact]
    public void ARecommendersScore_IsCrossFitted()
    {
        var random = new Random(1);
        var data = Table.From(
            ("User", Enumerable.Range(0, Rows).Select(i => i % 12).ToArray()),
            ("Item", Enumerable.Range(0, Rows).Select(i => i / 12).ToArray()),
            ("Rating", Enumerable.Range(0, Rows).Select(_ => (float)random.NextDouble()).ToArray()));
        var ratings = data.ReadSingles("Rating");
        var first = new MatrixFactorizationLearner("User", "Item", "Rating", new() { Seed = 1, L2Regularization = 0.01 });

        var leaked = new Capture("Score");
        (first.WithoutCrossFit() | (ILearner)leaked).Fit(data);
        var honest = new Capture("Score");
        (first | (ILearner)honest).Fit(data);

        Assert.True(Correlation(leaked.Data!.ReadSingles("Score"), ratings) > 0.6);
        Assert.True(Correlation(honest.Data!.ReadSingles("Score"), ratings) < 0.3);
    }

    [Fact]
    public void CrossValidationInTheOrderOfTime_SplitsTheFoldsInsideAlike()
    {
        var seen = new Capture("Score");
        var learner = ILearner.OrdinaryLeastSquares("Amount") | (ILearner)seen;

        CrossValidator.Evaluate(Noise(), learner, ITransform.RegressionMetrics("Amount"), folds: 2, by: SplitBy.Time("Time"));

        // The last fold trains on the first 80 rows, and its inner folds cannot predict the first sixth of them.
        var times = seen.Data!.ReadSingles("Time");
        Assert.Equal((13f, 79f), (times[0], times[^1]));
    }

    private sealed class Capture(string column) : ILearner, IRequiresColumns
    {
        public bool LearnsFromLabels => false;
        public Table? Data { get; private set; }
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public IEnumerable<ColumnRequirement> RequiredColumns => [new(column)];
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            Data = input.TrainData.ToTable(ct: ct);
            return new Model(new ColumnCopyTransform(column, "Seen"), new Nothing(), input.TrainData.Schema);
        }
    }

    private sealed record Nothing : ILearnedParameters;
}
