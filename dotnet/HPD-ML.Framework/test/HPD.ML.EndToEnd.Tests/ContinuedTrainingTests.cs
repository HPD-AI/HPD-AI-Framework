namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>The two learners that continue from an InitialModel take only one that fits, alone and in a pipeline.</summary>
public class ContinuedTrainingTests
{
    private static IDataHandle Data(int features)
    {
        var random = new Random(1);
        float[][] x = [.. Enumerable.Range(0, 60).Select(_ => Enumerable.Range(0, features).Select(_ => random.NextSingle()).ToArray())];
        return Table.From(
            ("Features", x),
            ("Label", x.Select(r => r[0] > 0.5f).ToArray()),
            ("Amount", x.Select(r => r[0] * 2).ToArray()));
    }

    private static readonly IDataHandle Two = Data(2);

    private static ILearner Continuing(string name) => name == "Perceptron"
        ? new AveragedPerceptronLearner()
        : new OnlineGradientDescentLearner("Amount");

    private static IModel Initial(string name) => name switch
    {
        "Perceptron" => new AveragedPerceptronLearner().Fit(Two),
        "calibrated Perceptron" => new AveragedPerceptronLearner().Fit(new LearnerInput(Two, Two)),
        "LogisticRegression" => new LogisticRegressionLearner().Fit(Two),
        "GradientDescent" => new OnlineGradientDescentLearner("Amount").Fit(Two),
        "LeastSquares" => new OrdinaryLeastSquaresLearner("Amount").Fit(Two),
        "Poisson" => new PoissonRegressionLearner("Amount").Fit(Two),
        "KMeans" => new KMeansLearner(options: new() { NumberOfClusters = 2, Seed = 1 }).Fit(Two),
        "Dbscan" => ILearner.Dbscan(1).Fit(Two),
        "IsolationForest" => ILearner.IsolationForest().Fit(Two),
        "pipeline" => (new ColumnCopyTransform("Features", "Copy") | new AveragedPerceptronLearner()).Fit(Two),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    [Theory]
    [InlineData("Perceptron", "Perceptron")]
    [InlineData("Perceptron", "calibrated Perceptron")]
    [InlineData("Perceptron", "LogisticRegression")]
    [InlineData("GradientDescent", "GradientDescent")]
    [InlineData("GradientDescent", "LeastSquares")]
    public void AModelThatFits_IsContinued_AlsoAfterLoading(string learner, string initial)
    {
        var model = Initial(initial);
        var fresh = Weights(Continuing(learner).Fit(Two));
        var continued = Weights(Continuing(learner).Fit(Two, from: model));

        Assert.NotEqual(fresh, continued);
        Assert.Equal(continued, Weights(Continuing(learner).Fit(Two, from: SaveAndLoad(model))));
    }

    /// <summary>The new data has another range, so fitting the normalizer again would change what the weights mean.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APipeline_ContinuesItsLastLearner_OnTheOldScale_AlsoAfterLoading(bool calibrated)
    {
        var wider = Table.From(
            ("Age", new[] { 100f, 300f, 200f, 500f }), ("City", new[] { "Rome", "Oslo", "Lima", "Rome" }),
            ("Left", new[] { true, false, true, false }));
        var data = Table.From(
            ("Age", new[] { 0f, 10f, 20f, 50f }), ("City", new[] { "Oslo", "Rome", "Oslo", "Rome" }),
            ("Left", new[] { false, false, true, true }));
        var pipeline = ILearner.MinMaxNormalize("Age")
            | ILearner.OneHotEncode("City")
            | ITransform.Concatenate("Features", "Age", "City")
            | new AveragedPerceptronLearner("Left")
            | ColumnSelectTransform.Drop("Features");
        var old = pipeline.Fit(data, validation: calibrated ? data : null);

        var steps = ((ComposedTransform)old.Transform).Transforms;
        var before = steps[0] | steps[1] | steps[2];
        var byHand = Weights(new AveragedPerceptronLearner("Left").Fit(
            before.Apply(wider), from: new Model(steps[3], ((PipelineParameters)old.Parameters).Learners[2], Contract: null)));

        foreach (var from in new[] { old, SaveAndLoad(old) })
            foreach (var model in new[] { pipeline.Fit(wider, from: from), await pipeline.FitAsync(wider, from: from) })
            {
                Assert.Equal(byHand, LastWeights(model));
                Assert.Equal(
                    TestData.Column<float>(before.Apply(wider), "Age"), TestData.Column<float>(model.Apply(wider), "Age"));
            }
        Assert.NotEqual(byHand, LastWeights(pipeline.Fit(wider)));

        static double[] LastWeights(IModel model)
            => Weights(new Model(model.Transform, ((PipelineParameters)model.Parameters).Learners[^1], Contract: null));
    }

    /// <summary>The checks cannot see these changes, so the changed step must be the one that is used.</summary>
    [Fact]
    public void APipeline_UsesItsOwnTransforms_NotThoseOfTheOldModel()
    {
        var data = Table.From(
            ("City", new[] { "Rome", "Oslo", "Rome", "Oslo" }), ("A", new[] { 1f, 2f, 3f, 4f }), ("B", new[] { 1f, 2f, 3f, 4f }),
            ("Label", new[] { true, false, true, false }));
        static ILearner Pipeline(string dropped, int rome) => ColumnSelectTransform.Drop(dropped)
            | ITransform.ValueToKey("City", new Dictionary<string, int> { ["Rome"] = rome, ["Oslo"] = 1 })
            | new AveragedPerceptronLearner(featureColumn: "City");

        var output = Pipeline("B", rome: 7).Fit(data, from: SaveAndLoad(Pipeline("A", rome: 0).Fit(data))).Apply(data);

        Assert.NotNull(output.Schema.Find("A"));
        Assert.Null(output.Schema.Find("B"));
        Assert.Equal([7, 1, 7, 1], TestData.Column<int>(output, "City"));
    }

    [Fact]
    public async Task APipeline_WhoseLastLearnerCannotContinue_SaysSo()
    {
        var pipeline = ILearner.MinMaxNormalize("Features") | ILearner.LogisticRegression();
        var old = pipeline.Fit(Two);

        var error = Assert.Throws<NotSupportedException>(() => pipeline.Fit(Two, from: old));

        Assert.StartsWith("LogisticRegressionLearner cannot continue training from an existing model", error.Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => pipeline.FitAsync(Two, from: old));
    }

    /// <summary>The weights would otherwise be used for another input.</summary>
    [Fact]
    public void APipeline_WithAChangedColumn_IsAnError()
    {
        static ILearner Pipeline(string scaled, params string[] joined) => ILearner.MinMaxNormalize(scaled)
            | ITransform.Concatenate("All", joined) | new AveragedPerceptronLearner(featureColumn: "All");
        var old = Pipeline("Amount", "Features", "Amount").Fit(Two);

        var added = Assert.Throws<InvalidOperationException>(() => Pipeline("Amount", "Features", "Amount", "Label").Fit(Two, from: old));
        var other = Assert.Throws<InvalidOperationException>(() => Pipeline("Features", "Features", "Amount").Fit(Two, from: SaveAndLoad(old)));

        Assert.Contains("step 2 (ConcatenateTransform) reads Features, Amount, Label, but Features, Amount in the model", added.Message);
        Assert.Contains("step 1 (MinMaxNormalizeLearner) reads Features, but Amount in the model", other.Message);
    }

    [Theory]
    [InlineData("Perceptron", "GradientDescent")]
    [InlineData("Perceptron", "Poisson")]
    [InlineData("Perceptron", "KMeans")]
    [InlineData("Perceptron", "pipeline")]
    [InlineData("GradientDescent", "Perceptron")]
    [InlineData("GradientDescent", "calibrated Perceptron")]
    [InlineData("GradientDescent", "Poisson")]
    [InlineData("GradientDescent", "KMeans")]
    [InlineData("GradientDescent", "Dbscan")]
    [InlineData("GradientDescent", "IsolationForest")]
    public async Task AModelOfAnotherKind_IsRefusedBeforeTheDataIsRead(string learner, string initial)
    {
        var unreadable = new Unreadable(Two.Schema);
        var input = new LearnerInput(unreadable, InitialModel: Initial(initial));

        var error = Assert.Throws<NotSupportedException>(() => Continuing(learner).Fit(input));

        Assert.StartsWith($"{Continuing(learner).GetType().Name} can only continue from a linear", error.Message);
        Assert.Contains(input.InitialModel!.Parameters.GetType().Name, error.Message);
        Assert.EndsWith("Pass such a model, or fit without one.", error.Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => Continuing(learner).FitAsync(input));
    }

    [Theory]
    [InlineData("Perceptron", 1)]
    [InlineData("Perceptron", 3)]
    [InlineData("GradientDescent", 1)]
    [InlineData("GradientDescent", 3)]
    public void AnotherNumberOfFeatures_IsAnError(string learner, int features)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => Continuing(learner).Fit(new LearnerInput(Data(features), InitialModel: Initial(learner))));

        Assert.Contains($"trained on 2 features, but 'Features' has {features}. Prepare the data", error.Message);
    }

    /// <summary>Data that says what it holds, and fails whoever reads it.</summary>
    private sealed class Unreadable(DataSchema schema) : IDataHandle
    {
        public DataSchema Schema => schema;
        public long? RowCount => null;
        public IBatchReader Read(ReadOptions options) => throw new InvalidOperationException("The data was read.");
    }

    private static IModel SaveAndLoad(IModel model)
    {
        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        return new ZipSerializer().Load(new ZipFormat(), file);
    }

    private static double[] Weights(IModel model)
    {
        var p = Assert.IsType<LinearModelParameters>(model.Parameters);
        return [.. p.Weights, p.Bias];
    }
}
