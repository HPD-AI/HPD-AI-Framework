namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.LightGBM;
using HPD.ML.MulticlassClassification;
using HPD.ML.Recommendation;
using HPD.ML.Regression;
using HPD.ML.Transforms;

/// <summary>The built-in learners that train folds together give, bit for bit, what they give one fold at a time.</summary>
public sealed class ParallelFoldsTests
{
    private const int Rows = 3000;
    private const int Width = 12;

    private static IDataHandle Data()
    {
        var random = new Random(3);
        var columns = new List<(string, Array)>();
        for (int f = 0; f < Width; f++)
            columns.Add(($"F{f}", Enumerable.Range(0, Rows).Select(_ => (float)random.NextDouble()).ToArray()));
        columns.Add(("Amount", Enumerable.Range(0, Rows).Select(_ => (float)random.Next(9)).ToArray()));
        columns.Add(("Left", Enumerable.Range(0, Rows).Select(_ => random.Next(2) == 0).ToArray()));
        columns.Add(("Plan", Enumerable.Range(0, Rows).Select(_ => (uint)random.Next(3)).ToArray()));
        columns.Add(("User", Enumerable.Range(0, Rows).Select(i => i % 50).ToArray()));
        columns.Add(("Item", Enumerable.Range(0, Rows).Select(i => i / 50).ToArray()));
        return ITransform.Concatenate("Features", [.. Enumerable.Range(0, Width).Select(f => $"F{f}")]).Apply(Table.From([.. columns]));
    }

    public static TheoryData<string> Learners =>
    [
        "Logistic", "Sdca", "Svm", "Perceptron", "Ols", "Poisson", "Sgd", "SdcaRegression", "NaiveBayes", "Multiclass",
        "Factorization", "Implicit", "Trees"
    ];

    private static ILearner Make(string name) => name switch
    {
        "Logistic" => new LogisticRegressionLearner("Left"),
        "Sdca" => new SdcaLearner("Left", options: new() { Seed = 1 }),
        "Svm" => new LinearSvmLearner("Left", options: new() { Seed = 1 }),
        "Perceptron" => new AveragedPerceptronLearner("Left"),
        "Ols" => new OrdinaryLeastSquaresLearner("Amount"),
        "Poisson" => new PoissonRegressionLearner("Amount"),
        "Sgd" => new OnlineGradientDescentLearner("Amount"),
        "SdcaRegression" => new SdcaRegressionLearner("Amount", options: new() { Seed = 1 }),
        "NaiveBayes" => new NaiveBayesLearner("Plan"),
        "Multiclass" => new MulticlassLogisticRegressionLearner("Plan"),
        "Factorization" => new MatrixFactorizationLearner("User", "Item", "Amount", new() { Seed = 1 }),
        "Implicit" => new ImplicitMatrixFactorizationLearner("User", "Item", options: new() { Seed = 1 }),
        _ => new LightGbmLearner("Left", options: new() { Objective = LightGbmObjective.Binary, NumberOfThreads = 1 })
    };

    [Theory]
    [MemberData(nameof(Learners))]
    public void FoldsTogether_GiveTheSameBitsAsOneAtATime(string name)
    {
        var data = Data();
        // Only the calibrator of the SVM needs it.
        var input = new LearnerInput(data, name == "Svm" ? Data() : null);

        byte[] Output(int? atOnce)
        {
            var pipeline = (IFitTransform)(Make(name).CrossFit(atOnce: atOnce) | (ITransform)new ColumnCopyTransform("Score", "Copy"));
            var table = pipeline.FitTransform(input).TrainOutput.ToTable();
            var bytes = new List<byte>();
            foreach (var batch in table.Batches(new() { Columns = ["Copy"] }))
                using (batch)
                    bytes.AddRange(batch.Column<float>("Copy").Values.ToArray().SelectMany(BitConverter.GetBytes));
            return [.. bytes];
        }

        var expected = Output(1);

        Assert.NotEmpty(expected);
        for (int run = 0; run < 3; run++)
            Assert.Equal(expected, Output(null));
    }

    [Fact]
    public void AFeatureSelectionLearnsFromLabels_ButIsNotCrossFitted()
    {
        var selection = new MutualInfoFeatureSelectionLearner("Amount", ["F0", "F1", "F2"], topK: 1);
        var pipeline = (IFitTransform)(selection | (ITransform)ITransform.Concatenate("Chosen", "Amount"));

        Assert.True(((ILearner)selection).LearnsFromLabels);
        Assert.Equal(
            pipeline.Fit(new LearnerInput(Data())).Transform.GetOutputSchema(Data().Schema).Fields.Select(f => f.Name),
            pipeline.FitTransform(new LearnerInput(Data())).TrainOutput.Schema.Fields.Select(f => f.Name));
    }
}
