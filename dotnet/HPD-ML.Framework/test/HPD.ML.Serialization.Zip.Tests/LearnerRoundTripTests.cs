namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using System.Runtime.CompilerServices;
using HPD.ML.NeuralNetworks;
using HPD.ML.LightGBM;
using HPD.ML.MulticlassClassification;
using HPD.ML.Recommendation;
using HPD.ML.Regression;
using HPD.ML.Text;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;
using HPD.ML.Tests.Shared;

/// <summary>
/// Every learner: fit, save, load with a new serializer, and get the same schema and the same values.
/// All of them use column names that differ from the defaults.
/// </summary>
public class LearnerRoundTripTests
{
    private static readonly IDataHandle Train = Data.Table(200, seed: 1);
    private static readonly IDataHandle Validation = Data.Table(80, seed: 2);
    private static readonly IDataHandle Test = Data.Table(120, seed: 3);

    private static readonly (string Name, Type Learner, Func<IModel> Fit, ILearner? Trains)[] Cases =
    [
        Case("LogisticRegression", new LogisticRegressionLearner("IsPositive", "Inputs")),
        Case("Sdca", new SdcaLearner("IsPositive", "Inputs", new SdcaOptions { Seed = 1 })),
        Case("AveragedPerceptron", new AveragedPerceptronLearner("IsPositive", "Inputs")),
        Case("AveragedPerceptron, calibrated", new AveragedPerceptronLearner("IsPositive", "Inputs"), Validation),
        Case("LinearSvm", new LinearSvmLearner("IsPositive", "Inputs", new LinearSvmOptions { Seed = 1 })),
        Case("LinearSvm, calibrated", new LinearSvmLearner("IsPositive", "Inputs", new LinearSvmOptions { Seed = 1 }), Validation),

        Case("OrdinaryLeastSquares", new OrdinaryLeastSquaresLearner("Target", "Inputs")),
        Case("SdcaRegression", new SdcaRegressionLearner("Target", "Inputs", new SdcaRegressionOptions { Seed = 1 })),
        Case("OnlineGradientDescent", new OnlineGradientDescentLearner("Target", "Inputs")),
        Case("PoissonRegression", new PoissonRegressionLearner("Count", "Inputs")),

        // Count is 1 to 7 here, so some classes have no rows.
        Case("MulticlassLogisticRegression", new MulticlassLogisticRegressionLearner("Count", "Inputs", new() { NumberOfClasses = 9 })),
        Case("NaiveBayes", new NaiveBayesLearner("Count", "Inputs", new() { NumberOfClasses = 9 })),

        Case("KMeans", new KMeansLearner("Inputs", new KMeansOptions { NumberOfClusters = 4, Seed = 1 })),
        Case("MiniBatchKMeans", new MiniBatchKMeansLearner("Inputs", new MiniBatchKMeansOptions { NumberOfClusters = 4, Seed = 1 })),

        Case("Dbscan", new DbscanLearner(0.9, "Inputs", new DbscanOptions { MinimumNeighbors = 4 })),
        Case("Dbscan, one number", new DbscanLearner(0.02, "X")),
        Case("Dbscan, only noise", new DbscanLearner(1e-9, "Inputs")),

        Case("IsolationForest", new IsolationForestLearner("Inputs", new IsolationForestOptions { Seed = 1 })),
        Case("IsolationForest, one number", new IsolationForestLearner("X", new IsolationForestOptions { ExpectedShare = 0.05, Seed = 1 })),

        // Colours as users and keys as items, and the other way round.
        Case("MatrixFactorization", new MatrixFactorizationLearner("Colour", "Key", "Target", new() { Seed = 1 })),
        Case("ImplicitMatrixFactorization", new ImplicitMatrixFactorizationLearner("Key", "Colour", "Count", new() { Seed = 1 })),
        Case("ImplicitMatrixFactorization, no amounts", new ImplicitMatrixFactorizationLearner("Text", "Colour", null, new() { Seed = 1 })),

        Case("SsaSpike", new SsaAnomalyLearner("X", new SsaAnomalyOptions
        {
            WindowSize = 12, ErrorFunction = ErrorFunction.AbsoluteDifference, Threshold = 0.05,
            Side = AnomalySide.PositiveOnly, Martingale = MartingaleType.Mixture, ScoreWindowSize = 30
        })),
        Case("SsaChangePoint", new SsaAnomalyLearner("X", new SsaAnomalyOptions
        {
            IsChangePoint = true, Alerting = AlertingMode.MartingaleScore, Threshold = 2, Martingale = MartingaleType.Power
        })),
        Case("SsaForecasting", new SsaForecastingLearner("X", new SsaForecastOptions { Horizon = 3, ConfidenceLevel = 0.8f })),

        Case("MinMaxNormalize", new MinMaxNormalizeLearner("X", -1f, 2f, "Scaled")),
        Case("MinMaxNormalize, in place", new MinMaxNormalizeLearner("X")),
        Case("MeanVarianceNormalize", new MeanVarianceNormalizeLearner("X", "Scaled")),
        Case("BinNormalize", new BinNormalizeLearner("X", 7, "Bin")),
        Case("MinMaxNormalize, vector", new MinMaxNormalizeLearner("Inputs")),
        Case("MeanVarianceNormalize, vector", new MeanVarianceNormalizeLearner("Inputs", "Scaled")),
        Case("BinNormalize, vector", new BinNormalizeLearner("Inputs", 7)),
        Case("Pca", new PcaLearner("Inputs", new PcaOptions { Components = 2 })),
        Case("Pca, share of the variance", new PcaLearner("Inputs", new PcaOptions { VarianceToKeep = 0.5, Whiten = true }, "Few")),
        Case("Pca, one number", new PcaLearner("X")),
        Case("OneHotEncode", new OneHotEncodeLearner("Colour", outputColumnName: "Encoded")),
        Case("OneHotEncode, unknown categories", new OneHotEncodeLearner("Colour", maxCategories: 2)),
        Case("TargetEncode", new TargetEncodeLearner("Colour", "Target", outputColumnName: "Encoded")),
        Case("TargetEncode, in place", new TargetEncodeLearner("Colour", "IsPositive")),
        Case("MissingValueReplace, mean", new MissingValueReplaceLearner("Gaps")),
        Case("MissingValueReplace, median", new MissingValueReplaceLearner("Gaps", ReplacementStrategy.Median)),
        Case("MissingValueReplace, mode", new MissingValueReplaceLearner("Gaps", ReplacementStrategy.Mode)),
        Case("Words", new WordsLearner("Text", 8, "Numbers")),
        Case("TextFeaturize", new TextFeaturizeLearner("Text", "Tokens")),
        Case("TextFeaturize, options", new TextFeaturizeLearner("Text", "Tokens", new TextFeaturizeOptions
        {
            CaseNormalize = false, RemoveStopWords = false, NgramMin = 2, NgramMax = 3, MaxFeatures = 25, Separators = [' ', 'o']
        })),
        Case("MutualInfoFeatureSelection", new MutualInfoFeatureSelectionLearner("Target", ["X", "Count", "Key"], topK: 2)),

        Case("Pipeline", new MinMaxNormalizeLearner("X")
            | new ColumnCopyTransform("X", "Y")
            | new OneHotEncodeLearner("Colour")
            | new LinearSvmLearner("IsPositive", "Inputs", new LinearSvmOptions { Seed = 1 }), Validation),

        // A step with its own say on cross-fitting is the learner it holds, also alone.
        Case("OrdinaryLeastSquares, cross-fit set", new OrdinaryLeastSquaresLearner("Target", "Inputs").CrossFit(folds: 3)),

        ("NeuralNetwork", typeof(NeuralNetworkLearner), Models.NeuralNetwork, null),
        // Training needs a native library that a test machine may not have.
        ("LightGbm regression, hand-made", typeof(LightGbmLearner), () => Models.Trees(TreeEnsembleScoringTransform.OutputMode.Regression, 1), null),
        ("LightGbm binary, hand-made", typeof(LightGbmLearner), () => Models.Trees(TreeEnsembleScoringTransform.OutputMode.BinaryClassification, 1), null),
        ("LightGbm multiclass, hand-made", typeof(LightGbmLearner), () => Models.Trees(TreeEnsembleScoringTransform.OutputMode.Multiclass, 3), null),
    ];

    private static (string, Type, Func<IModel>, ILearner?) Case(string name, ILearner learner, IDataHandle? validation = null)
        => (name, learner.GetType(), () => learner.Fit(new LearnerInput(Train, validation)), learner);

    public static TheoryData<string> CaseNames => [.. Cases.Select(c => c.Name)];

    /// <summary>The packages of LightGBM and neural networks have such tests of their own.</summary>
    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Cancelling_StopsALearnerWhileItReads_AndBetweenPasses(string name)
    {
        if (Cases.Single(c => c.Name == name).Trains is not { } learner)
            return;

        int read = 0;
        using var whileReading = new CancellationTokenSource();
        var table = Train.ToTable();
        var rows = new Counting(table, () =>
        {
            if (++read == 10)
                whileReading.Cancel();
        });
        Assert.ThrowsAny<OperationCanceledException>(() => learner.Fit(rows, ct: whileReading.Token));
        Assert.Equal(10, read);

        int passes = 0;
        using (learner.Progress.Subscribe(new Watcher(() => passes++)))
            learner.Fit(Train);
        if (passes < 2)
            return;
        int stoppedAfter = 0;
        using var whileTraining = new CancellationTokenSource();
        using (learner.Progress.Subscribe(new Watcher(() => { stoppedAfter++; whileTraining.Cancel(); })))
            Assert.ThrowsAny<OperationCanceledException>(() => learner.Fit(Train, ct: whileTraining.Token));
        Assert.Equal(1, stoppedAfter);
    }

    /// <summary>Gives a table's rows one at a time, and tells of each.</summary>
    private sealed class Counting(Table rows, Action onRow) : StreamNode
    {
        public override DataSchema Schema => rows.Schema;

        public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
            IReadOnlyList<int> columns, BatchPool pool, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            for (int row = 0; row < rows.RowCount; row++)
            {
                onRow();
                using var one = rows.Gather([row], pool);
                yield return one.Select([.. columns.Select(c => Schema[c].Name)]);
            }
        }
    }

    private sealed class Watcher(Action onNext) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => onNext();
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    /// <summary>A pipeline inside a learner of your own is one step, so its parameters are nested.</summary>
    [Fact]
    public void AWrappedPipeline_KeepsItsNestedParameters_AndContinues()
    {
        var pipeline = new MinMaxNormalizeLearner("X")
            | new Wrapping(new MeanVarianceNormalizeLearner("X") | new AveragedPerceptronLearner("IsPositive", "Inputs"));
        var model = pipeline.Fit(Train);

        var loaded = RoundTrip.SaveAndLoad(model);

        RoundTrip.AssertSame(model, loaded, Test);
        static (NormalizationParameters, MeanVarianceParameters, LinearModelParameters) Parts(IModel m)
        {
            var outer = Assert.IsType<PipelineParameters>(m.Parameters).Learners;
            var inner = Assert.IsType<PipelineParameters>(outer[1]).Learners;
            Assert.Equal((2, 2), (outer.Count, inner.Count));
            return ((NormalizationParameters)outer[0], (MeanVarianceParameters)inner[0], (LinearModelParameters)inner[1]);
        }
        var (range, statistics, linear) = Parts(model);
        var (range2, statistics2, linear2) = Parts(loaded);
        Assert.Equal((range.Min[0], range.Max[0]), (range2.Min[0], range2.Max[0]));
        Assert.Equal((statistics.Mean[0], statistics.StdDev[0]), (statistics2.Mean[0], statistics2.StdDev[0]));
        Assert.Equal(linear.Weights, linear2.Weights);
        RoundTrip.AssertSame(pipeline.Fit(Train, from: model), pipeline.Fit(Train, from: loaded), Test);
    }

    private sealed class Wrapping(ILearner inner) : ILearner
    {
        public bool LearnsFromLabels => inner.LearnsFromLabels;
        public IObservable<ProgressEvent> Progress => inner.Progress;
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inner.GetOutputSchema(inputSchema);
        public IModel Fit(LearnerInput input, CancellationToken ct = default) => inner.Fit(input, ct);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void LoadedModel_GivesTheSameOutput(string name)
    {
        var model = Cases.Single(c => c.Name == name).Fit();
        RoundTrip.AssertSame(model, RoundTrip.SaveAndLoad(model), Test);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void LoadedModel_GivesTheSameOutput_AfterAnotherStep(string name)
    {
        var fitted = Cases.Single(c => c.Name == name).Fit();
        var model = new Model(
            TransformComposer.Compose(new ColumnCopyTransform("X", "Kept"), fitted.Transform), fitted.Parameters, fitted.Contract);
        RoundTrip.AssertSame(model, RoundTrip.SaveAndLoad(model), Test);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void MaterializedOutput_IsTheLazyOutput(string name)
    {
        var output = Cases.Single(c => c.Name == name).Fit().Apply(Test);
        var copy = output.ToTable();
        RoundTrip.AssertSameSchema(output.Schema, copy.Schema);
        Assert.Equal(RoundTrip.Rows(output), RoundTrip.Rows(copy));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void PredictOne_GivesTheBatchResult_OrRefusesAStatefulModel(string name)
    {
        var model = Cases.Single(c => c.Name == name).Fit();
        var batch = RoundTrip.Rows(model.Apply(Test));
        var rows = Test.AllRows();
        for (int i = 0; i < 20; i++)
        {
            var values = Test.Schema.Fields.Select((c, at) => (c.Name, rows[i][at])).ToArray();

            if (name.StartsWith("Ssa"))
            {
                Assert.Throws<NotSupportedException>(() => model.PredictOne(values));
                continue;
            }

            var predicted = model.PredictOne(values).ToTable().Batches[0];
            Assert.Equal(batch[i], RoundTrip.Row(predicted, 0));
        }
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void PredictOne_NeedsNoLabel(string name)
    {
        if (name.StartsWith("Ssa"))
            return;
        string[] labels = ["IsPositive", "Target", "Count"];
        var model = Cases.Single(c => c.Name == name).Fit();
        var first = Test.AllRows()[0];

        // Feature selection with "Count" as a feature is the one case that reads a label column as input.
        var values = Test.Schema.Fields.Select((c, at) => (c.Name, first[at]))
            .Where(c => !labels.Contains(c.Name) || (name.StartsWith("MutualInfo") && c.Name == "Count"))
            .ToArray();

        var answer = model.PredictOne(values);
        Assert.NotEmpty(answer.Schema.Fields);
    }

    [Fact]
    public void EveryLearnerIsCovered()
        => Assert.Equal(
            CodecCoverageTests.Implementations<ILearner>().Select(t => t.Name).Order(),
            Cases.Select(c => c.Learner.Name).Distinct().Order());

    [Fact]
    public void CalibratedSvm_IsACalibratedPipeline()
    {
        var model = Cases.Single(c => c.Name == "LinearSvm, calibrated").Fit();
        var loaded = Assert.IsType<ComposedTransform>(RoundTrip.SaveAndLoad(model).Transform);
        Assert.IsType<LinearScoringTransform>(loaded.Transforms[0]);
        Assert.IsType<CalibratorTransform>(loaded.Transforms[1]);
    }
}
