namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.Images;
using HPD.ML.LightGBM;
using HPD.ML.MulticlassClassification;
using HPD.ML.NeuralNetworks;
using HPD.ML.Recommendation;
using HPD.ML.Regression;
using HPD.ML.Text;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;

/// <summary>
/// Every built-in step tells a pipeline which columns it reads, so that a wrong column fails before
/// training. It is here because this project knows every library.
/// </summary>
public class RequiredColumnsTests
{
    private static readonly IDataHandle Train = Data.Table(50, seed: 1);

    [Fact]
    public void EveryBuiltInStep_DeclaresItsColumns()
    {
        var undeclared = CodecCoverageTests.Implementations<ITransform>()
            .Concat(CodecCoverageTests.Implementations<ILearner>())
            .Where(t => !t.IsAssignableTo(typeof(IRequiresColumns)))
            .Where(t => t.Namespace != "HPD.ML.Evaluation") // measures a model; not a pipeline step
            .Select(t => t.Name);

        // The first two are checked step by step; the last one runs the user's own schema function.
        Assert.Equal(["ComposedTransform", "LambdaTransform", "PipelineLearner"], undeclared.Order());
    }

    /// <summary>A step, and for each column it needs, a type that it cannot read (or null if it reads any type).</summary>
    internal static readonly (object Step, (string Column, string? WrongColumn)[] Needs)[] Cases =
    [
        (new LogisticRegressionLearner("IsPositive", "Inputs"), [("Inputs", "Text"), ("IsPositive", "Text")]),
        (new SdcaLearner("IsPositive", "Inputs"), [("Inputs", "Text"), ("IsPositive", "Text")]),
        (new AveragedPerceptronLearner("IsPositive", "Inputs"), [("Inputs", "Text"), ("IsPositive", "Inputs")]),
        (new LinearSvmLearner("IsPositive", "Inputs"), [("Inputs", "Text"), ("IsPositive", "Text")]),
        (new OrdinaryLeastSquaresLearner("Target", "Inputs"), [("Inputs", "Text"), ("Target", "Text")]),
        (new SdcaRegressionLearner("Target", "Inputs"), [("Inputs", "Text"), ("Target", "Text")]),
        (new OnlineGradientDescentLearner("Target", "Inputs"), [("Inputs", "Text"), ("Target", "Text")]),
        (new PoissonRegressionLearner("Count", "Inputs"), [("Inputs", "Text"), ("Count", "Text")]),
        (new MulticlassLogisticRegressionLearner("Count", "Inputs"), [("Inputs", "Text"), ("Count", "Text")]),
        (new NaiveBayesLearner("Count", "Inputs"), [("Inputs", "Text"), ("Count", "Text")]),
        (new KMeansLearner("Inputs"), [("Inputs", "Text")]),
        (new MiniBatchKMeansLearner("Inputs"), [("Inputs", "Text")]),
        (new DbscanLearner(1, "Inputs"), [("Inputs", "Text")]),
        (new IsolationForestLearner("Inputs"), [("Inputs", "Text")]),
        (new MatrixFactorizationLearner("Colour", "Key", "Target"), [("Colour", "X"), ("Key", "X"), ("Target", "Text")]),
        (new ImplicitMatrixFactorizationLearner("Colour", "Key"), [("Colour", "Inputs"), ("Key", "IsPositive")]),
        (new ImplicitMatrixFactorizationLearner("Colour", "Key", "Count"), [("Colour", "X"), ("Key", "X"), ("Count", "Text")]),
        (new LightGbmLearner("Target", "Inputs"), [("Inputs", "Text"), ("Target", "Text")]),
        (new LightGbmLearner("Target", "Inputs", new LightGbmOptions { Objective = LightGbmObjective.Ranking }),
            [("Inputs", "Text"), ("Target", "Text"), ("GroupId", null)]),
        (new LightGbmLearner("Target", "Inputs", new LightGbmOptions { Objective = LightGbmObjective.Ranking, GroupColumn = "Key", WeightColumn = "X" }),
            [("Inputs", "Text"), ("Target", "Text"), ("Key", null), ("X", "Text")]),
        (new NeuralNetworkLearner("Target", () => new SmallNetwork(2), null, new(), ["Inputs"]), [("Inputs", null), ("Target", null)]),
        (new SsaAnomalyLearner("X"), [("X", "Text")]),
        (new SsaForecastingLearner("X"), [("X", "Text")]),
        (new ScanTransformAdapter<IidAnomalyState>(new IidSpikeDetector("X")), [("X", "Text")]),
        (new SpectralResidualDetector("X"), [("X", "Inputs")]),
        (new MinMaxNormalizeLearner("X"), [("X", "Text")]),
        (new MeanVarianceNormalizeLearner("X"), [("X", "Text")]),
        (new BinNormalizeLearner("X"), [("X", "Text")]),
        (new PcaLearner("Inputs"), [("Inputs", "Text")]),
        (new OneHotEncodeLearner("Colour"), [("Colour", null)]),
        (new MissingValueReplaceLearner("Gaps"), [("Gaps", "Text")]),
        (new TextFeaturizeLearner("Text"), [("Text", "X")]),
        (new MutualInfoFeatureSelectionLearner("Target", ["X", "Key"], topK: 1), [("X", "Text"), ("Key", "Text"), ("Target", "Text")]),
        (new MissingValueDropTransform("Gaps", "Text"), [("Gaps", null), ("Text", null)]),
        (new MissingValueIndicateTransform("Gaps"), [("Gaps", null)]),
        (new ConcatenateTransform("Joined", ["X", "Inputs"]), [("X", "Text"), ("Inputs", "Text")]),
        (new HashTransform("Text"), [("Text", null)]),
        (new TypeConvertTransform("Key", typeof(float)), [("Key", null)]),
        (new KeyToValueTransform("Key", ["a"]), [("Key", "Text")]),
        (ITransform.LoadImage("Text", 4, 4), [("Text", "X")]),
        (ILearner.Words("Text", max: 10), [("Text", "X")]),
        (ColumnSelectTransform.Keep("X", "Key"), [("X", null), ("Key", null)]),
    ];

    public static TheoryData<int, string, string?> Needs
    {
        get
        {
            var cases = new TheoryData<int, string, string?>();
            for (int i = 0; i < Cases.Length; i++)
                foreach (var (column, wrong) in Cases[i].Needs)
                    cases.Add(i, column, wrong);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Needs))]
    public void AWrongColumn_FailsBeforeTheFirstStepIsFitted(int index, string column, string? wrongColumn)
    {
        var (step, needs) = Cases[index];
        var data = InMemoryDataHandle.FromColumns(("GroupId", new int[50]));
        data = new InMemoryDataHandle(
            (Schema)data.Schema.MergeHorizontal(Train.Schema, ConflictPolicy.ErrorOnConflict), []);

        var before = new Watched();
        ILearner Pipeline(ITransform? change) => (change, step) switch
        {
            (null, ILearner l) => before | l,
            (null, _) => before | (ITransform)step,
            (_, ILearner l) => before | change | l,
            _ => before | change | (ITransform)step,
        };

        Pipeline(null).GetOutputSchema(data.Schema); // the unchanged table is fine

        void AssertFails(ITransform change)
        {
            var error = Assert.Throws<InvalidOperationException>(() => Pipeline(change).Fit(data));
            Assert.Contains("step 3", error.Message);
            Assert.Contains(step.GetType().Name.Split('`')[0], error.Message);
            Assert.Contains($"'{column}'", error.Message);
            Assert.False(before.WasFitted);
        }

        AssertFails(ColumnSelectTransform.Drop(column));
        if (wrongColumn is not null)
            AssertFails(new Retype(column, data.Schema.FindByName(wrongColumn)!.Type));
        Assert.Contains(needs, n => n.Column == column);
    }

    /// <summary>Which features are selected is known only after fitting, so a step may name any candidate.</summary>
    [Fact]
    public void AStepAfterFeatureSelection_MayUseAnyCandidate()
    {
        var x = Enumerable.Range(0, 60).Select(i => (float)i).ToArray();
        var data = InMemoryDataHandle.FromColumns(
            ("Noise", x.Select(v => v % 2).ToArray()), ("Signal", x), ("Y", x.Select(v => v * 2).ToArray()));
        var selection = new MutualInfoFeatureSelectionLearner("Y", ["Noise", "Signal"], topK: 1);

        var model = (selection | new MinMaxNormalizeLearner("Signal")).Fit(data);
        Assert.Equal(1f, model.PredictOne(("Noise", 0f), ("Signal", 59f)).GetValue<float>("Signal"));

        // The unselected one fails at its step, still by name.
        var error = Assert.Throws<InvalidOperationException>(
            () => (selection | new MinMaxNormalizeLearner("Noise")).Fit(data));
        Assert.Contains("step 2 (MinMaxNormalizeLearner)", error.Message);
        Assert.Contains("'Noise'", error.Message);
    }

    private sealed class Watched : ILearner
    {
        public bool WasFitted { get; private set; }
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input)
        {
            WasFitted = true;
            throw new InvalidOperationException("Fitted.");
        }
        public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default) => Task.FromResult(Fit(input));
    }

    private sealed class Retype(string name, IFieldType type) : ITransform
    {
        public TransformProperties Properties => new();
        public ISchema GetOutputSchema(ISchema s) => new Schema([.. s.Columns.Select(c => c.Name == name ? new Column(name, type) : c)]);
        public IDataHandle Apply(IDataHandle input) => input;
    }
}
