namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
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
        return InMemoryDataHandle.FromColumns(("Height", height), ("Weight", weight), ("Size", size));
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
        var expected = lightGbm.Fit(Shirts(400, seed: 1)).Apply(test).Materialize();

        foreach (var pipeline in new[] { lightGbm }.Concat(Own.Select(Pipeline)))
        {
            RoundTrip.AssertSameSchema(expected.Schema, pipeline.GetOutputSchema(test.Schema));
            var model = pipeline.Fit(Shirts(400, seed: 1));
            var scored = model.Apply(test).Materialize();
            RoundTrip.AssertSameSchema(expected.Schema, scored.Schema);

            using (var cursor = scored.GetCursor(["Score", "PredictedLabel"]))
            {
                Assert.True(cursor.MoveNext());
                Assert.IsType<float[]>(cursor.Current.GetValue<object>("Score"));
                Assert.IsType<uint>(cursor.Current.GetValue<object>("PredictedLabel"));
            }

            using var metrics = new MulticlassMetricsTransform().Apply(scored).GetCursor(["MicroAccuracy", "LogLossReduction"]);
            Assert.True(metrics.MoveNext());
            Assert.InRange(metrics.Current.GetValue<double>("MicroAccuracy"), 0.9, 1);
            Assert.InRange(metrics.Current.GetValue<double>("LogLossReduction"), 0.7, 1);
            using var matrix = new ConfusionMatrixTransform("Size", "PredictedSize").Apply(scored).GetCursor(["TrueLabel", "PredictedLabel", "Count"]);
            int right = 0;
            while (matrix.MoveNext())
                if (matrix.Current.GetValue<string>("TrueLabel") == matrix.Current.GetValue<string>("PredictedLabel"))
                    right += matrix.Current.GetValue<int>("Count");
            Assert.Equal(metrics.Current.GetValue<double>("MicroAccuracy"), right / 200.0, 1e-12);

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
                var data = InMemoryDataHandle.FromColumns(("Features", features), ("Label", label));
                using var cursor = learner.Fit(data).Apply(data).GetCursor(["PredictedLabel"]);
                var given = new List<uint>();
                while (cursor.MoveNext())
                    given.Add(cursor.Current.GetValue<uint>("PredictedLabel"));
                return given.ToArray();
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
