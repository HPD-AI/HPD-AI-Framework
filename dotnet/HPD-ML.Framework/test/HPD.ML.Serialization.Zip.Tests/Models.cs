namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DeepLearning;
using HPD.ML.LightGBM;

/// <summary>Hand-made models of the learners that cannot train everywhere.</summary>
internal static class Models
{
    public static IModel NeuralNetwork()
    {
        var definition = new NeuralNetworkDefinition("Inputs", "Target",
        [
            new DenseLayerSpec(3, 2, ActivationKind.ReLU),
            new DenseLayerSpec(2, 1, ActivationKind.Identity)
        ]);
        var parameters = new NeuralNetworkParameters(definition,
            [[0.1f, -0.2f, 0.3f, 0.4f, 0.5f, -0.6f], [0.7f, 0.8f]],
            [[0.01f, 0.02f], [0.03f]]);
        return new Model(new NeuralNetworkScoringTransform(parameters), parameters);
    }

    public static IModel Trees(TreeEnsembleScoringTransform.OutputMode mode, int classes)
    {
        // Node 0 splits feature 0 numerically; node 1 splits feature 1 by category; a single-leaf tree follows.
        RegressionTree Tree(double shift) => new(
            3, [0, 1], [0.4 + shift, 0], [1, ~0], [~2, ~1], [false, true], [null, [0, 40]],
            [MissingValueRoute.NaNRight, MissingValueRoute.NaNAsZero], [0.1 + shift, -0.3, 1.0 / 3]);
        var stump = new RegressionTree(1, [], [], [], [], [], [], [], [0.7]);

        var ensemble = new TreeEnsemble([Tree(0), Tree(0.1), stump, Tree(-0.1), stump, Tree(0.2)], bias: 0.05, classes);
        var parameters = new TreeEnsembleParameters(ensemble, [3, 1.5, 0]);
        return new Model(new TreeEnsembleScoringTransform(parameters, "Inputs", mode, classes), parameters);
    }
}
