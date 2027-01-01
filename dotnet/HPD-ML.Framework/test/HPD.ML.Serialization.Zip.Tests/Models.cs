namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM;
using HPD.ML.NeuralNetworks;

/// <summary>Models of the learners that need more than a line here.</summary>
internal static class Models
{
    /// <summary>Trained for a moment: only saving it is tested here.</summary>
    public static IModel NeuralNetwork() => new NeuralNetworkLearner(
        "Target", () => new SmallNetwork(2), null, new NetworkOptions { Epochs = 2 }, ["Inputs"]).Fit(new LearnerInput(Data.Table(50, seed: 1)));

    public static IModel Trees(TreeEnsembleScoringTransform.OutputMode mode, int classes)
    {
        // Node 0 splits feature 0 numerically; node 1 splits feature 1 by category; a single-leaf tree follows.
        RegressionTree Tree(double shift) => new(
            3, [0, 1], [0.4 + shift, 0], [1, ~0], [~2, ~1], [false, true], [null, [0, 40]],
            [MissingValueRoute.NaNRight, MissingValueRoute.NaNAsZero], [0.1 + shift, -0.3, 1.0 / 3]);
        var stump = new RegressionTree(1, [], [], [], [], [], [], [], [0.7]);

        var ensemble = new TreeEnsemble([Tree(0), Tree(0.1), stump, Tree(-0.1), stump, Tree(0.2)], bias: 0.05, classes);
        var parameters = new TreeEnsembleParameters(ensemble, [3, 1.5, 0]);
        return new Model(new TreeEnsembleScoringTransform(parameters, "Inputs", mode, classes), parameters,
            new DataSchema(new DataField("Inputs", DataType.Vector(DataType.Float32, 3))));
    }
}

public sealed partial class ThreeClasses : Module
{
    private readonly Dense hidden = new(16), output = new(3);
    protected override Tensor Compute(Tensor x) => x | hidden | Tensor.Relu | output;
}

public sealed partial class SmallNetwork(int size) : Module
{
    private readonly Dense hidden = new(size), output = new(1);
    protected override Tensor Compute(Tensor x) => x | hidden | Tensor.Relu | output;
}
