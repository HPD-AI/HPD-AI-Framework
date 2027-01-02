namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.AnomalyDetection;
using HPD.ML.LightGBM;
using HPD.ML.MulticlassClassification;
using HPD.ML.Regression;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;

/// <summary>
/// A classical learner holds its rows where they fit the memory budget, and otherwise reads them again in every pass.
/// What it learns must be the same to the last bit, so that it does not depend on the machine.
/// </summary>
public sealed class LearnerStreamingTests : IDisposable
{
    private const int Rows = 12_000, Width = 5;

    public void Dispose() => PassLimits.Current = new();

    public static TheoryData<string> Learners => [.. All.Keys];

    private static readonly Dictionary<string, (Func<ILearner> Make, string Output)> All = new()
    {
        ["ols"] = (() => new OrdinaryLeastSquaresLearner("Amount"), "Score"),
        ["poisson"] = (() => new PoissonRegressionLearner("Count", options: new() { MaxIterations = 20 }), "Score"),
        ["sdca-regression"] = (() => new SdcaRegressionLearner("Amount", options: new() { Seed = 7, NumberOfIterations = 4 }), "Score"),
        ["ogd"] = (() => new OnlineGradientDescentLearner("Amount", options: new() { NumberOfIterations = 3, LearningRate = 0.01 }), "Score"),
        ["perceptron"] = (() => new AveragedPerceptronLearner("Yes", options: new() { NumberOfIterations = 3 }), "Score"),
        ["svm"] = (() => new LinearSvmLearner("Yes", options: new() { Seed = 7, NumberOfIterations = 3 }), "Score"),
        ["logistic"] = (() => new LogisticRegressionLearner("Yes"), "Score"),
        ["sdca"] = (() => new SdcaLearner("Yes", options: new() { Seed = 7, NumberOfIterations = 4 }), "Score"),
        ["multiclass"] = (() => new MulticlassLogisticRegressionLearner("Class", options: new() { MaxIterations = 20 }), "Score"),
        ["naive-bayes"] = (() => new NaiveBayesLearner("Class"), "Score"),
        ["naive-bayes-gaps"] = (() => new NaiveBayesLearner("Sparse", options: new() { NumberOfClasses = 8 }), "Score"),
        ["kmeans"] = (() => new KMeansLearner(options: new() { Seed = 3, MaxIterations = 6 }), "Score"),
        ["kmeans-pp"] = (() => new KMeansLearner(options: new() { Seed = 3, MaxIterations = 6, Initialization = KMeansInitialization.KMeansPlusPlus }), "Score"),
        ["kmeans-random"] = (() => new KMeansLearner(options: new() { Seed = 3, MaxIterations = 6, Initialization = KMeansInitialization.Random }), "Score"),
        ["mini-batch-kmeans"] = (() => new MiniBatchKMeansLearner(options: new() { Seed = 3, MaxIterations = 20, BatchSize = 200 }), "Score"),
        ["pca"] = (() => new PcaLearner("Features", new() { Components = 3 }), "Features"),
        ["ssa-forecasting"] = (() => new SsaForecastingLearner("Amount", new() { WindowSize = 20, Horizon = 2 }), "Forecast"),
        ["fill-mean"] = (() => new MissingValueReplaceLearner("Amount"), "Amount"),
        ["fill-mode"] = (() => new MissingValueReplaceLearner("Keep", ReplacementStrategy.Mode), "Keep"),
        ["isolation-forest"] = (() => new IsolationForestLearner(options: new() { Seed = 3, NumberOfTrees = 20 }), "Score"),
        ["isolation-forest-share"] = (() => new IsolationForestLearner(options: new() { Seed = 3, ExpectedShare = 0.1 }), "Score"),
        ["dbscan"] = (() => new DbscanLearner(0.5), "PredictedLabel"),
        ["median"] = (() => new MissingValueReplaceLearner("Amount", ReplacementStrategy.Median), "Amount"),
        ["bin"] = (() => new BinNormalizeLearner("Features"), "Features"),
        ["mutual-information"] = (() => new MutualInfoFeatureSelectionLearner("Class", ["Amount", "Count"], 1), "Amount"),
        ["lightgbm"] = (() => new LightGbmLearner("Amount", options: new() { NumberOfThreads = 1, NumberOfIterations = 10 }), "Score"),
    };

    public static TheoryData<string> NeedingAllRows => [.. Everything.Keys];

    // A DBSCAN model keeps every core point, so it is the one thing left that may not fit.
    private static readonly Dictionary<string, Func<ILearner>> Everything = new()
    {
        ["dbscan"] = () => new DbscanLearner(1),
    };

    // Room for no rows. An ExpectedShare still needs room for a score of each.
    private static long NoRows(string name) => name == "isolation-forest-share" ? 100_000 : 0;

    // The learners that visit rows in a random order.
    private static bool Shuffles(string name) => name is "svm" or "sdca" or "sdca-regression";

    /// <param name="batch">The rows of each batch of the table.</param>
    private static IDataHandle Data(int batch)
    {
        var random = new Random(1);
        var x = new float[Rows * Width];
        var yes = new bool[Rows];
        var amount = new float[Rows];
        var classes = new int[Rows];
        var sparse = new int[Rows];
        var counts = new float[Rows];
        var keep = new float[Rows];
        for (int i = 0; i < Rows; i++)
        {
            double sum = 0;
            for (int j = 0; j < Width; j++)
                sum += (x[i * Width + j] = (float)(random.NextDouble() * 2 - 1)) * (j + 1);
            yes[i] = sum + random.NextDouble() > 0;
            amount[i] = (float)(sum + random.NextDouble());
            classes[i] = sum < -1 ? 0 : sum < 1 ? 1 : 2;
            sparse[i] = classes[i] * 3;
            counts[i] = random.Next(1 + (int)Math.Abs(sum));
            keep[i] = i % 11;
        }
        var table = Table.From(
            ("Features", ColumnData.From<float>(x, DataType.Vector(DataType.Float32, Width))),
            ("Yes", ColumnData.From<bool>(yes)), ("Amount", ColumnData.From<float>(amount)),
            ("Class", ColumnData.From<int>(classes)), ("Sparse", ColumnData.From<int>(sparse)),
            ("Count", ColumnData.From<float>(counts)), ("Keep", ColumnData.From<float>(keep)));
        // With a step that leaves rows out, so that a row's place is not its place in the source.
        return table.ToTable(new() { BatchRows = batch }).Where(new ColumnName<float>("Keep") > 0f);
    }

    private static float[] Predictions(string name, int batch, long? held, int window)
    {
        var (make, output) = All[name];
        PassLimits.Current = new() { HeldBytes = held, ShuffleRows = window };
        var learner = make();
        var data = Data(batch);
        var model = learner.Fit(new LearnerInput(data));
        var scored = model.Transform.Apply(data);
        return scored.ReadFeatures(output, MissingNumbers.NaN).Values;
    }

    [Theory]
    [MemberData(nameof(Learners))]
    public void ReadAgain_LearnsTheSameAsHeld(string name)
    {
        // The random order of all rows needs them all at once, so those learners read again only within a window.
        int window = Shuffles(name) ? 2_000 : 1_000_000;
        Assert.Equal(Predictions(name, 65_536, null, window), Predictions(name, 65_536, NoRows(name), window));
    }

    [Theory]
    [MemberData(nameof(Learners))]
    public void BatchesOfAnotherSize_LearnTheSame(string name)
    {
        var whole = Predictions(name, 65_536, null, 1_000_000);
        Assert.Equal(whole, Predictions(name, 999, null, 1_000_000));
        if (!Shuffles(name))
            Assert.Equal(whole, Predictions(name, 1_700, NoRows(name), 1_000_000));
    }

    [Fact]
    public void AFullShuffle_ThatDoesNotFit_SaysWhatToSet()
    {
        var error = Assert.Throws<MemoryBudgetException>(() => Predictions("svm", 65_536, 0, 1_000_000));
        Assert.Contains("BatchPool.Shared.Budget", error.Message);
    }

    [Theory]
    [MemberData(nameof(NeedingAllRows))]
    public void ALearnerThatNeedsAllRows_SaysSo_WhereTheyDoNotFit(string name)
    {
        PassLimits.Current = new() { HeldBytes = 1_000, WorkBytes = 1_000 };
        var error = Assert.Throws<MemoryBudgetException>(() => Everything[name]().Fit(new LearnerInput(Data(65_536))));
        Assert.Contains("BatchPool.Shared.Budget", error.Message);
    }
}
