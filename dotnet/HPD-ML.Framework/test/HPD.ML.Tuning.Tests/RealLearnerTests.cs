namespace TuningTests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.LightGBM;
using HPD.ML.NeuralNetworks;
using HPD.ML.Regression;
using HPD.ML.Transforms;
using HPD.ML.Tuning;
using static HPD.ML.NeuralNetworks.Tensor;

public partial class Net(int size) : Module
{
    readonly Dense hidden = new(size), output = new(1);

    protected override Tensor Compute(Tensor x) => x | hidden | Relu | output;
}

public class RealLearnerTests
{
    private static ILearner LinearOrTrees(Trial t) => t.OneOf("Kind", "linear", "trees") == "linear"
        ? ILearner.MeanVarianceNormalize("Features")
            | ILearner.OrdinaryLeastSquares("Price", options: new() { L2Regularization = t.Number("L2", 0.001f, 1000f, log: true, start: 1f) })
        : ILearner.LightGbmRegression("Price", options: new()
        {
            LearningRate = t.Number("LearningRate", 0.01, 0.5, log: true, start: 0.1),
            NumberOfLeaves = t.Whole("Leaves", 4, 64, log: true, start: 31),
            NumberOfIterations = t.Whole("Trees", 10, 150, log: true),
            Seed = 1
        });

    private static double Rmse(IModel model, IDataHandle data) => model.Apply(data).RegressionMetrics("Price").RMSE;

    [Fact]
    public void ItFindsTheRightLearner_AndBeatsTheFirstTry()
    {
        var (train, test) = Data.Prices(1200, seed: 1).Split(0.3, seed: 1);
        TuningResult Search() => Tuning.FindBest(train, LinearOrTrees, ITransform.RegressionMetrics("Price"), "RMSE", new() { MaxTrials = 25, Seed = 1 });
        var result = Search();

        Assert.Equal("trees", result.Best.Settings["Kind"]);
        var plain = ILearner.LightGbmRegression("Price", options: new() { Seed = 1 }).Fit(train);
        Assert.InRange(Rmse(result.Model, test), 0, Rmse(plain, test));
        // An ordinary model, and the score is that of an ordinary cross-validation.
        Assert.Equal(Rmse(result.Learner.Fit(train), test), Rmse(result.Model, test));
        var folds = CrossValidator.Evaluate(train, result.Learner, ITransform.RegressionMetrics("Price"), folds: 5, seed: 1).Folds;
        Assert.Equal(result.Best.FoldScores, folds.Select(f =>
        {
            using var cursor = f.Metrics.GetCursor(["RMSE"]);
            Assert.True(cursor.MoveNext());
            return cursor.Current.GetValue<double>("RMSE");
        }));

        Assert.Equal(result.Trials.Select(t => (t.Number, t.Settings.ToString(), t.Score)), Search().Trials.Select(t => (t.Number, t.Settings.ToString(), t.Score)));
    }

    /// <summary>With prices at random there is nothing to find, so a better score would come from rows that leaked.</summary>
    [Fact]
    public void RandomPrices_AreNotPredicted()
    {
        var result = Tuning.FindBest(Data.Prices(400, seed: 2, random: true), LinearOrTrees, ITransform.RegressionMetrics("Price"), "RSquared", new() { MaxTrials = 20, Seed = 1 });
        Assert.InRange(result.Best.Score, -0.2, 0.05);
    }

    /// <summary>The function that makes a network runs while it is trained, once for every fold.</summary>
    [Fact]
    public void ANetwork_MayAskForItsSize()
    {
        var sizes = new List<int>();
        var result = Tuning.FindBest(Data.Prices(120, seed: 3), t => ILearner.NeuralNetwork("Price", () =>
        {
            int size = t.Whole("Size", 2, 40);
            sizes.Add(size);
            return new Net(size);
        }, options: new() { Epochs = 3, Seed = 1 }), ITransform.RegressionMetrics("Price"), "RMSE", new() { MaxTrials = 4, Folds = 2, Seed = 1 });

        Assert.All(result.Trials, t => Assert.Contains((int)t.Settings["Size"]!, sizes));
        Assert.Equal(result.Best.Settings["Size"], sizes[^1]);
        Assert.True(sizes.Distinct().Count() > 1);
    }
}
