namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>Many columns that move together, squeezed into a few, and then every kind of learner.</summary>
public class PcaPipelineTests
{
    /// <summary>Thirty numbers per row that all follow from two hidden ones, with some noise, in very different units.</summary>
    private static IDataHandle Data(int rows, int seed)
    {
        var random = new Random(seed);
        var features = new float[rows][];
        var (labels, amounts) = (new bool[rows], new float[rows]);
        for (int r = 0; r < rows; r++)
        {
            double a = random.NextDouble() - 0.5, b = random.NextDouble() - 0.5;
            features[r] = [.. Enumerable.Range(0, 30).Select(i => (float)(
                Math.Pow(10, i % 4) * (5 + Math.Cos(i) * a + Math.Sin(i) * b + 0.02 * random.NextDouble())))];
            labels[r] = a + b > 0;
            amounts[r] = (float)(3 + 2 * a - b);
        }
        return InMemoryDataHandle.FromColumns(("Features", features), ("Label", labels), ("Amount", amounts));
    }

    private static ILearner Squeeze(PcaOptions? options = null)
        => ILearner.MeanVarianceNormalize("Features") | ILearner.Pca(options: options);

    private static ILearner Last(string name) => name switch
    {
        "LogisticRegression" => ILearner.LogisticRegression(),
        "Sdca" => new SdcaLearner(options: new() { Seed = 1 }),
        "Svm" => new LinearSvmLearner(options: new() { Seed = 1 }),
        "Perceptron" => new AveragedPerceptronLearner(),
        "LeastSquares" => new OrdinaryLeastSquaresLearner("Amount"),
        "SdcaRegression" => new SdcaRegressionLearner("Amount", options: new() { Seed = 1 }),
        "GradientDescent" => new OnlineGradientDescentLearner("Amount", options: new() { NumberOfIterations = 20 }),
        "Poisson" => new PoissonRegressionLearner("Amount"),
        "KMeans" => new KMeansLearner(options: new() { NumberOfClusters = 3, Seed = 1 }),
        "MiniBatchKMeans" => new MiniBatchKMeansLearner(options: new() { NumberOfClusters = 3, Seed = 1 }),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    public static TheoryData<string> Learners =>
    [
        "LogisticRegression", "Sdca", "Svm", "Perceptron", "LeastSquares", "SdcaRegression", "GradientDescent", "Poisson",
        "KMeans", "MiniBatchKMeans"
    ];

    [Theory]
    [MemberData(nameof(Learners))]
    public async Task EveryLearner_LearnsFromTheComponents(string name)
    {
        IDataHandle train = Data(400, seed: 1), test = Data(200, seed: 2);
        // These two take steps of a fixed size, so they need numbers near 1. The first component of 30 columns is larger.
        var pipeline = Squeeze(new() { Whiten = name is "GradientDescent" or "Sdca" }) | Last(name);
        var model = pipeline.Fit(train);
        var scored = model.Apply(test);

        // The two hidden numbers are found, whatever the units of the columns are.
        Assert.Equal(2, TestData.Column<float[]>(scored, "Features")[0].Length);
        switch (name)
        {
            case "LogisticRegression" or "Sdca" or "Svm" or "Perceptron":
                Assert.InRange(TestData.Accuracy(scored), 0.95, 1);
                break;
            case "KMeans" or "MiniBatchKMeans":
                Assert.Equal(3, TestData.Column<uint>(scored, "PredictedLabel").Distinct().Count());
                break;
            default:
                Assert.InRange(TestData.Column<double>(new RegressionMetricsTransform("Amount").Apply(scored), "RSquared").Single(), 0.9, 1);
                break;
        }

        // The same from an asynchronous fit, after saving and loading, and for one row at a time.
        string output = name.Contains("KMeans") ? "PredictedLabel" : "Score";
        var expected = TestData.Column<object>(scored, output);
        Assert.Equal(expected, TestData.Column<object>((await pipeline.FitAsync(train)).Apply(test), output));

        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), file);
        Assert.Equal(expected, TestData.Column<object>(loaded.Apply(test), output));

        var rows = TestData.Column<float[]>(test, "Features");
        for (int i = 0; i < 10; i++)
            Assert.Equal(expected[i], loaded.PredictOne(("Features", rows[i])).GetValue<object>(output));
    }

    [Fact]
    public void CrossValidation_FindsTheComponentsOfEachFoldAlone()
    {
        var pipeline = Squeeze(new() { Components = 2 }) | ILearner.LogisticRegression();
        var folds = CrossValidator.Evaluate(Data(300, seed: 3), pipeline, ITransform.BinaryClassificationMetrics(), folds: 3, seed: 1).Folds;

        Assert.All(folds, f => Assert.InRange(TestData.Column<double>(f.Metrics, "Accuracy").Single(), 0.95, 1));
        Assert.Equal(3, folds.Select(f => ((PcaParameters)((PipelineParameters)f.Model.Parameters).Learners[1]).Components[0][0]).Distinct().Count());
    }

    [Fact]
    public void SeparateColumns_WorkAfterConcatenate()
    {
        var x = Enumerable.Range(0, 50).Select(i => (float)i).ToArray();
        var data = InMemoryDataHandle.FromColumns(
            ("A", x), ("B", x.Select(v => 2 * v + v % 3).ToArray()), ("C", x.Select(v => (int)v % 5).ToArray()), ("Label", x.Select(v => v > 20).ToArray()));
        ILearner Pipeline(int components) => ITransform.Concatenate("Features", "A", "B", "C")
            | ILearner.Pca(options: new() { Components = components }) | ILearner.LogisticRegression();

        Assert.InRange(TestData.Accuracy(Pipeline(2).Fit(data).Apply(data)), 0.95, 1);

        // The length is known here, so too many components are found before anything is trained.
        var error = Assert.Throws<InvalidOperationException>(() => Pipeline(4).GetOutputSchema(data.Schema));
        Assert.Contains("step 2 (PcaLearner)", error.Message);
        Assert.Contains("only 3 values", error.Message);
    }

    /// <summary>The example in the README of the package.</summary>
    [Fact]
    public void TheReadmeExample_Works()
    {
        var people = InMemoryDataHandle.FromColumns(
            ("Features", new float[][]
            {
                [160, 68, 74, 37], [165, 70, 77, 40], [170, 72, 79, 38], [174, 74, 81, 41],
                [178, 75, 83, 40], [183, 78, 85, 44], [187, 80, 88, 42], [192, 82, 90, 45]
            }),
            ("Label", new[] { false, false, false, false, true, true, true, true }));

        var model = (ILearner.MeanVarianceNormalize("Features")
            | ILearner.Pca("Features", new() { Components = 2 })
            | ILearner.LogisticRegression())
            .Fit(people);

        Assert.True(model.PredictOne(("Features", new float[] { 180, 77, 84, 43 })).GetValue<bool>("PredictedLabel"));
        var pca = (PcaParameters)((PipelineParameters)model.Parameters).Learners[1];
        Assert.InRange(pca.ExplainedVarianceRatio[0], 0.9, 1);
    }
}
