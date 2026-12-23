namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.Serialization.Zip;

/// <summary>The two learners that continue from an InitialModel take only one that fits.</summary>
public class ContinuedTrainingTests
{
    private static IDataHandle Data(int features)
    {
        var random = new Random(1);
        float[][] x = [.. Enumerable.Range(0, 60).Select(_ => Enumerable.Range(0, features).Select(_ => random.NextSingle()).ToArray())];
        return InMemoryDataHandle.FromColumns(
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
        "pipeline" => ILearner.Pipeline(new AveragedPerceptronLearner()).Fit(Two),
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
        using var file = new MemoryStream();
        new ZipSerializer().Save(model, SaveContent.All, new ZipFormat(), file);
        file.Position = 0;
        var loaded = new ZipSerializer().Load(new ZipFormat(), file);

        var fresh = Weights(Continuing(learner).Fit(Two));
        var continued = Weights(Continuing(learner).Fit(new LearnerInput(Two, InitialModel: model)));

        Assert.NotEqual(fresh, continued);
        Assert.Equal(continued, Weights(Continuing(learner).Fit(new LearnerInput(Two, InitialModel: loaded))));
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
    public async Task AModelOfAnotherKind_IsRefusedBeforeTheDataIsRead(string learner, string initial)
    {
        var unreadable = new CursorDataHandle(Two.Schema, _ => throw new InvalidOperationException("The data was read."));
        var input = new LearnerInput(unreadable, InitialModel: Initial(initial));

        var error = Assert.Throws<NotSupportedException>(() => Continuing(learner).Fit(input));

        Assert.StartsWith($"{Continuing(learner).GetType().Name} can only continue from a linear", error.Message);
        Assert.Contains(input.InitialModel!.Parameters.GetType().Name, error.Message);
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

        Assert.Contains($"trained on 2 features, but 'Features' has {features}", error.Message);
    }

    private static double[] Weights(IModel model)
    {
        var p = Assert.IsType<LinearModelParameters>(model.Parameters);
        return [.. p.Weights, p.Bias];
    }
}
