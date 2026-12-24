namespace HPD.ML.EndToEnd.Tests;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.Evaluation;
using HPD.ML.MulticlassClassification;
using HPD.ML.Regression;
using HPD.ML.Transforms;

/// <summary>
/// Learners trained on one scalar column. Reading such a column as float[] used to return a
/// garbage reference, which killed the process.
/// </summary>
public sealed class ScalarFeatureTests : IDisposable
{
    private readonly string _csv = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".csv");

    public void Dispose() => File.Delete(_csv);

    private static double[] Values(int n) => Enumerable.Range(0, n).Select(i => i / (double)n).ToArray();

    /// <summary>X in [0, 1), Above = X >= 0.5, Line = 3·X + 1, with X stored as the given type.</summary>
    private IDataHandle Data(string source)
    {
        var x = Values(200);
        var above = x.Select(v => v >= 0.5).ToArray();
        var line = x.Select(v => 3 * v + 1).ToArray();
        switch (source)
        {
            case "float":
                return InMemoryDataHandle.FromColumns(
                    ("X", x.Select(v => (float)v).ToArray()), ("Above", above), ("Line", line));
            case "double":
                return InMemoryDataHandle.FromColumns(("X", x), ("Above", above), ("Line", line));
            case "csv":
                File.WriteAllLines(_csv, x.Select((v, i) => string.Create(CultureInfo.InvariantCulture,
                    $"{v:F3},{above[i]},{line[i]}")).Prepend("X,Above,Line"));
                var data = CsvDataHandle.Create(_csv);
                Assert.Equal(typeof(double), data.Schema.FindByName("X")!.Type.ClrType);
                return data;
            default:
                throw new ArgumentOutOfRangeException(nameof(source));
        }
    }

    public static TheoryData<string, string> BinaryCases() => Cross("LogisticRegression", "Sdca", "LinearSvm", "AveragedPerceptron");
    public static TheoryData<string, string> MulticlassCases() => Cross("MulticlassLogisticRegression", "NaiveBayes");
    public static TheoryData<string, string> RegressionCases() => Cross("OrdinaryLeastSquares", "Sdca", "OnlineGradientDescent", "Poisson");
    public static TheoryData<string, string> ClusteringCases() => Cross("KMeans", "MiniBatchKMeans");

    public static TheoryData<string, string> AnomalyCases() => Cross("IsolationForest");

    private static TheoryData<string, string> Cross(params string[] learners)
    {
        var cases = new TheoryData<string, string>();
        foreach (var learner in learners)
            foreach (var source in new[] { "float", "double", "csv" })
                cases.Add(learner, source);
        return cases;
    }

    [Theory]
    [MemberData(nameof(BinaryCases))]
    public void BinaryLearner_TrainsAndScores(string learner, string source)
    {
        var data = Data(source);
        ILearner trainer = learner switch
        {
            "LogisticRegression" => ILearner.LogisticRegression("Above", "X", new() { L2Regularization = 0f }),
            "Sdca" => new SdcaLearner("Above", "X"),
            "LinearSvm" => new LinearSvmLearner("Above", "X"),
            _ => new AveragedPerceptronLearner("Above", "X"),
        };

        var scored = trainer.Fit(new LearnerInput(data)).Transform.Apply(data);

        var predicted = TestData.Column<bool>(scored, "PredictedLabel");
        var actual = TestData.Column<bool>(scored, "Above");
        double accuracy = predicted.Zip(actual).Count(p => p.First == p.Second) / (double)actual.Count;
        Assert.True(accuracy >= 0.85, $"Accuracy was {accuracy:P0}.");
    }

    [Theory]
    [MemberData(nameof(MulticlassCases))]
    public void MulticlassLearner_TrainsAndScores(string learner, string source)
    {
        var data = Data(source);
        ILearner trainer = learner == "NaiveBayes"
            ? ILearner.NaiveBayes("Above", "X")
            : ILearner.MulticlassLogisticRegression("Above", "X", new() { L2Regularization = 0f });

        var scored = trainer.Fit(new LearnerInput(data)).Transform.Apply(data);

        double accuracy = MetricOf(new MulticlassMetricsTransform("Above").Apply(scored), "MicroAccuracy");
        Assert.True(accuracy >= 0.97, $"Accuracy was {accuracy:P0}.");
    }

    [Theory]
    [MemberData(nameof(RegressionCases))]
    public void RegressionLearner_TrainsAndScores(string learner, string source)
    {
        var data = Data(source);
        ILearner trainer = learner switch
        {
            "OrdinaryLeastSquares" => new OrdinaryLeastSquaresLearner("Line", "X", new() { L2Regularization = 0f }),
            "Sdca" => new SdcaRegressionLearner("Line", "X", new() { Seed = 1 }),
            "OnlineGradientDescent" => new OnlineGradientDescentLearner("Line", "X", new() { NumberOfIterations = 20 }),
            _ => new PoissonRegressionLearner("Line", "X", new() { L2Regularization = 0f }),
        };

        var scored = trainer.Fit(new LearnerInput(data)).Transform.Apply(data);

        double rSquared = MetricOf(new RegressionMetricsTransform("Line").Apply(scored), "RSquared");
        Assert.True(rSquared >= 0.85, $"R² was {rSquared:F3}.");
    }

    [Theory]
    [MemberData(nameof(ClusteringCases))]
    public void ClusteringLearner_TrainsAndScores(string learner, string source)
    {
        var data = Data(source);
        ILearner trainer = learner == "KMeans"
            ? new KMeansLearner("X", new() { NumberOfClusters = 2, Seed = 1 })
            : new MiniBatchKMeansLearner("X", new() { NumberOfClusters = 2, Seed = 1 });

        var scored = trainer.Fit(new LearnerInput(data)).Transform.Apply(data);

        // Two clusters over an even spread split it into a lower and an upper part.
        var clusters = TestData.Column<uint>(scored, "PredictedLabel");
        Assert.Equal(2, clusters.Distinct().Count());
        Assert.Equal(1, clusters.Zip(clusters.Skip(1)).Count(p => p.First != p.Second));
    }

    [Theory]
    [InlineData("float")]
    [InlineData("double")]
    [InlineData("csv")]
    public void Dbscan_TrainsAndScores(string source)
    {
        var model = ILearner.Dbscan(0.012, "X").Fit(new LearnerInput(Data(source)));

        // The values are 0.005 apart, and the last dense place is at 0.985. A number of another type is read as well.
        var test = InMemoryDataHandle.FromColumns(("X", new[] { 0.5, 0.9965, 0.998, -30.0 }));
        Assert.Equal([1u, 1u, 0u, 0u], TestData.Column<uint>(model.Transform.Apply(test), "PredictedLabel"));
    }

    [Theory]
    [MemberData(nameof(AnomalyCases))]
    public void AnomalyLearner_TrainsAndScores(string learner, string source)
    {
        Assert.Equal("IsolationForest", learner);
        var model = ILearner.IsolationForest("X", new() { Seed = 1 }).Fit(new LearnerInput(Data(source)));

        // The values are spread evenly over [0, 1), and a number of another type is read as well.
        var test = InMemoryDataHandle.FromColumns(("X", new[] { 0.5, 30.0, -30.0 }));
        Assert.Equal([false, true, true], TestData.Column<bool>(model.Transform.Apply(test), "PredictedLabel"));
    }

    [Fact]
    public void MinMaxNormalize_OnADoubleColumn_ReadsItsValues()
    {
        var data = InMemoryDataHandle.FromColumns(("X", new[] { 10.0, 20.0, 30.0 }));

        var scaled = ILearner.MinMaxNormalize("X").Fit(new LearnerInput(data)).Transform.Apply(data);

        Assert.Equal([0f, 0.5f, 1f], TestData.Column<float>(scaled, "X"));
    }

    [Fact]
    public void MinMaxNormalize_OnATextColumn_FailsClearly()
    {
        var data = InMemoryDataHandle.FromColumns(("Name", new[] { "a", "b" }));
        var error = Assert.Throws<InvalidCastException>(
            () => ILearner.MinMaxNormalize("Name").Fit(new LearnerInput(data)));

        Assert.Contains("Name", error.Message);
        Assert.Contains("String", error.Message);
    }

    private static double MetricOf(IDataHandle metrics, string name)
        => TestData.Column<double>(metrics, name).Single();
}
