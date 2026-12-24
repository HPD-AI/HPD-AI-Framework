namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Transforms;

/// <summary>A network sizes its first layer by what comes in, which a PCA may know only once it is fitted.</summary>
public class AfterPcaTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANetwork_LearnsFromTheComponents(bool isCountGiven)
    {
        var data = Made.Amounts(200, 1);
        var options = isCountGiven ? new PcaOptions { Components = 1, Whiten = true } : new PcaOptions { VarianceToKeep = 0.99, Whiten = true };
        var model = (ILearner.Pca(options: options) | ILearner.NeuralNetwork("Amount", () => new Linear(), options: new() { Seed = 1, Epochs = 3 })).Fit(data);
        Assert.All(Made.Scores(model.Apply(data)), score => Assert.True(float.IsFinite(score)));
    }
}
