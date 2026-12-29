namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.Serialization.Zip;
using HPD.ML.Transforms;

/// <summary>
/// The ordinary user journey across packages: train, score, evaluate, compose, save and load.
/// Each test covers one stage. Tests about a later stage train without a penalty, so that
/// the learner's default options are judged only by the first test.
/// </summary>
public class BinaryClassificationJourneyTests
{
    private static readonly LogisticRegressionOptions NoPenalty = new() { L2Regularization = 0f };

    [Fact]
    public void DefaultLogisticRegression_LearnsSimpleRule()
    {
        var model = ILearner.LogisticRegression().Fit(new LearnerInput(TestData.Numeric(400, seed: 1)));

        var scored = model.Transform.Apply(TestData.Numeric(100, seed: 2));

        double accuracy = TestData.Accuracy(scored);
        Assert.True(accuracy >= 0.95, $"Held-out accuracy was {accuracy:P0}, expected at least 95%.");
    }

    [Fact]
    public void DefaultMetrics_AgreeWithPredictedLabel()
    {
        // Noisy training labels keep the learned slope moderate, so many held-out rows are
        // predicted positive with a raw Score below 0.5. Clean, separable data has almost none.
        var train = TestData.Numeric(400, seed: 1, labelNoise: 0.2);
        var model = ILearner.LogisticRegression(options: NoPenalty).Fit(new LearnerInput(train));
        var scored = model.Transform.Apply(TestData.Numeric(400, seed: 2));

        int telling = TestData.Column<float>(scored, "Score").Count(s => s is > 0f and < 0.5f);
        Assert.True(telling >= 10, $"Test data problem: only {telling} rows tell Score and Probability apart.");

        var metrics = ITransform.BinaryClassificationMetrics().Apply(scored);

        Assert.InRange(TestData.Column<double>(metrics, "AUC").Single(), 0.98, 1.0);
        Assert.Equal(TestData.Accuracy(scored), TestData.Column<double>(metrics, "Accuracy").Single(), precision: 10);
    }

    [Fact]
    public void MinMaxNormalizePipeline_WorksOnUnseenData()
    {
        var train = TestData.Numeric(400, seed: 1, scale: 100f);
        var normalizer = ILearner.MinMaxNormalize("Features").Fit(new LearnerInput(train));
        var classifier = ILearner.LogisticRegression(options: NoPenalty)
            .Fit(new LearnerInput(normalizer.Transform.Apply(train)));
        var pipeline = TransformComposer.Compose(normalizer.Transform, classifier.Transform);

        double accuracy = TestData.Accuracy(pipeline.Apply(TestData.Numeric(100, seed: 2, scale: 100f)));

        Assert.True(accuracy >= 0.95, $"Held-out accuracy was {accuracy:P0}, expected at least 95%.");
    }

    [Fact]
    public void OneHotPipeline_WorksOnUnseenData()
    {
        var pipeline = FitOneHotPipeline();

        double accuracy = TestData.Accuracy(pipeline.Transform.Apply(TestData.Categorical(100, seed: 2)));

        Assert.Equal(1.0, accuracy);
    }

    [Fact]
    public void SaveAndLoad_Model_GivesSamePredictions()
    {
        var model = ILearner.LogisticRegression(options: NoPenalty)
            .Fit(new LearnerInput(TestData.Numeric(400, seed: 1)));

        AssertSamePredictions(model, SaveAndLoad(model), TestData.Numeric(100, seed: 2));
    }

    [Fact]
    public void SaveAndLoad_ComposedPipeline_GivesSamePredictions()
    {
        var pipeline = FitOneHotPipeline();

        AssertSamePredictions(pipeline, SaveAndLoad(pipeline), TestData.Categorical(100, seed: 2));
    }

    private static Model FitOneHotPipeline()
    {
        var train = TestData.Categorical(400, seed: 1);
        var encoder = ILearner.OneHotEncode("Colour", outputColumn: "Features").Fit(new LearnerInput(train));
        var classifier = ILearner.LogisticRegression(options: NoPenalty)
            .Fit(new LearnerInput(encoder.Transform.Apply(train)));
        return new Model(
            TransformComposer.Compose(encoder.Transform, classifier.Transform),
            classifier.Parameters, train.Schema);
    }

    private static IModel SaveAndLoad(IModel model)
    {
        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        return new ZipSerializer().Load(new ZipFormat(), file);
    }

    private static void AssertSamePredictions(IModel original, IModel loaded, IDataHandle data)
    {
        var expected = original.Transform.Apply(data);
        var actual = loaded.Transform.Apply(data);

        Assert.Equal(TestData.Column<float>(expected, "Score"), TestData.Column<float>(actual, "Score"));
        Assert.Equal(TestData.Column<float>(expected, "Probability"), TestData.Column<float>(actual, "Probability"));
        Assert.Equal(TestData.Column<bool>(expected, "PredictedLabel"), TestData.Column<bool>(actual, "PredictedLabel"));
    }
}
