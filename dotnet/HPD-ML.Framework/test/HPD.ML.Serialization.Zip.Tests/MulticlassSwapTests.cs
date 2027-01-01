namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;
using HPD.ML.Evaluation;
using HPD.ML.LightGBM;
using HPD.ML.LightGBM.Tests;
using HPD.ML.MulticlassClassification;
using HPD.ML.NeuralNetworks;
using HPD.ML.Transforms;

/// <summary>
/// The learners of several classes can take each other's place as a step: nothing before or after it changes. It is
/// here because this project knows every library.
/// </summary>
public class MulticlassSwapTests
{
    private static readonly string[] Sizes = ["small", "medium", "large"];

    private static IDataHandle Shirts(int rows, int seed)
    {
        var random = new Random(seed);
        var height = new float[rows];
        var weight = new int[rows];
        var size = new string[rows];
        for (int i = 0; i < rows; i++)
        {
            int c = random.Next(3);
            (height[i], weight[i], size[i]) = (155 + 15 * c + random.Next(16), 50 + 18 * c + random.Next(20), Sizes[c]);
        }
        return Table.From(("Height", height), ("Weight", weight), ("Size", size));
    }

    private static ILearner Pipeline(ILearner last)
        => ITransform.ValueToKey("Size", Sizes.Index().ToDictionary(s => s.Item, s => s.Index), "Label")
        | ILearner.MeanVarianceNormalize("Height")
        | ILearner.MeanVarianceNormalize("Weight")
        | ITransform.Concatenate("Features", "Height", "Weight")
        | last
        | ITransform.KeyToValue("PredictedLabel", Sizes, "PredictedSize");

    private static readonly ILearner[] Own =
    [
        ILearner.MulticlassLogisticRegression(options: new() { NumberOfClasses = 3 }),
        ILearner.NaiveBayes(options: new() { NumberOfClasses = 3 }),
        ILearner.NeuralNetwork("Label", () => new ThreeClasses(), classes: 3, options: new() { Seed = 1 })
    ];

    [NativeFact]
    public void EveryLearner_GivesTheSameColumns_AndWorksWithTheSameSteps()
    {
        var lightGbm = Pipeline(ILearner.LightGbmMulticlass(3));
        var test = Shirts(200, seed: 2);
        var expected = lightGbm.Fit(Shirts(400, seed: 1)).Apply(test).ToTable();

        foreach (var pipeline in new[] { lightGbm }.Concat(Own.Select(Pipeline)))
        {
            RoundTrip.AssertSameSchema(expected.Schema, pipeline.GetOutputSchema(test.Schema));
            var model = pipeline.Fit(Shirts(400, seed: 1));
            var scored = model.Apply(test).ToTable();
            RoundTrip.AssertSameSchema(expected.Schema, scored.Schema);

            var score = scored.ReadValues("Score")[0];
            Assert.IsType<float[]>(score);
            Assert.IsType<uint>(scored.ReadValues("PredictedLabel")[0]);

            var metrics = new MulticlassMetricsTransform().Apply(scored);
            double accuracy = metrics.ReadDoubles("MicroAccuracy")[0];
            Assert.InRange(accuracy, 0.9, 1);
            Assert.InRange(metrics.ReadDoubles("LogLossReduction")[0], 0.7, 1);
            var matrix = new ConfusionMatrixTransform("Size", "PredictedSize").Apply(scored);
            var trueLabels = matrix.ReadTexts("TrueLabel");
            var predicted = matrix.ReadTexts("PredictedLabel");
            var counts = matrix.ReadDoubles("Count");
            double right = trueLabels.Select((label, i) => label == predicted[i] ? counts[i] : 0).Sum();
            Assert.Equal(accuracy, right / 200.0, 1e-12);

            RoundTrip.AssertSame(model, RoundTrip.SaveAndLoad(model), test);
        }
    }

    /// <summary>ValueToKey gives int, but a file or a database may hold the classes as another type of number.</summary>
    [NativeFact]
    public void EveryLearner_TakesClassesOfAnyNumberType()
    {
        int[] classes = [.. Enumerable.Range(0, 60).Select(i => i % 3)];
        float[][] features = [.. classes.Select((c, i) => new[] { c - 1 + i % 7 * 0.01f, i % 5 * 0.1f })];
        Array[] labels = [classes, Array.ConvertAll(classes, c => (float)c), Array.ConvertAll(classes, c => (double)c),
            Array.ConvertAll(classes, c => (long)c), Array.ConvertAll(classes, c => (uint)c), Array.ConvertAll(classes, c => (byte)c)];

        foreach (var learner in Own.Append(ILearner.LightGbmMulticlass(3)))
        {
            uint[][] answers = [.. labels.Select(label =>
            {
                var data = Table.From(("Features", features), ("Label", label));
                return learner.Fit(data).Apply(data).Values<uint>("PredictedLabel").ToArray();
            })];
            Assert.Equal(classes.Select(c => (uint)c), answers[0]);
            Assert.All(answers, a => Assert.Equal(answers[0], a));
        }
    }

    /// <summary>A class without rows has a probability that is saved as exactly 0, from a bias of negative infinity.</summary>
    [Fact]
    public void WhatWasLearned_IsSavedToTheLastBit()
    {
        var data = Data.Table(200, seed: 1);
        var linear = (MulticlassLinearParameters)ILearner.MulticlassLogisticRegression("Count", "Inputs", new() { NumberOfClasses = 9 }).Fit(data).Parameters;
        var bayes = (NaiveBayesParameters)ILearner.NaiveBayes("Count", "Inputs", new() { NumberOfClasses = 9 }).Fit(data).Parameters;
        Assert.Equal((double.NegativeInfinity, 0.0), (linear.Biases[0], bayes.ClassProbabilities[0]));

        var linear2 = (MulticlassLinearParameters)RoundTrip.SaveAndLoad(new Model(new ClassScoringTransform(linear), linear, Contract: ByHand.Contract)).Parameters;
        var bayes2 = (NaiveBayesParameters)RoundTrip.SaveAndLoad(new Model(new ClassScoringTransform(bayes), bayes, Contract: ByHand.Contract)).Parameters;

        Assert.Equal(linear.Weights, linear2.Weights);
        Assert.Equal(linear.Biases, linear2.Biases);
        Assert.Equal(bayes.Means, bayes2.Means);
        Assert.Equal(bayes.Variances, bayes2.Variances);
        Assert.Equal(bayes.ClassProbabilities, bayes2.ClassProbabilities);
    }
}
