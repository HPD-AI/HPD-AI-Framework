namespace HPD.ML.Serialization.Zip.Tests;

using System.Collections.Frozen;
using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.Regression;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;

/// <summary>Transforms on their own, with every option away from its default.</summary>
public class TransformRoundTripTests
{
    private static readonly IDataHandle Table = Data.Table(120, seed: 3);
    private static readonly Dictionary<string, int> Colours = new() { ["blue"] = 0, ["red"] = 2, ["green"] = 1 };
    private static readonly LinearModelParameters Linear = new([0.5, -1.25, 1.0 / 3], 0.1);
    private static readonly PcaParameters Components = new([0.1, -2, 1.0 / 3], [[0.6, 0, 0.8], [0.8, 0, -0.6]], [1.0 / 7, 0.01], [0.9, 0.06]);
    private static readonly SsaModelParameters Ssa = SsaParameters();

    private static readonly (string Name, ITransform Transform)[] Cases =
    [
        ("Rename", new ColumnRenameTransform(new Dictionary<string, string> { ["X"] = "A", ["Key"] = "B" })),
        ("Copy", new ColumnCopyTransform("Colour", "Copy")),
        ("Keep", ColumnSelectTransform.Keep("X", "Inputs")),
        ("Drop", ColumnSelectTransform.Drop("X", "Inputs")),

        ("Concatenate", new ConcatenateTransform("Joined", ["Key", "Inputs", "X"])),
        ("OneHotEncode", new OneHotEncodeTransform("Colour", Colours, "Encoded")),
        ("ValueToKey", new ValueToKeyTransform("Colour", Colours, "Id")),
        ("TargetEncode", new TargetEncodeTransform("Colour", Colours, [0.1f, 0.5f, float.NaN], 0.25f, 0.75f, "Encoded")),
        ("TargetEncode, in place", new TargetEncodeTransform("Colour", Colours, [0.1f, 0.5f, 1f], 0.25f, 0.75f)),
        ("ValueToKey, in place", new ValueToKeyTransform("Colour", Colours)),
        ("KeyToValue", new KeyToValueTransform("Key", ["zero", "one", "two"], "Name")),
        ("KeyToValue, in place", new KeyToValueTransform("Key", ["zero", "one", "two"])),
        ("MinMax", new MinMaxNormalizeTransform("X", [-3f], [7f], -1f, 2f, "Out")),
        ("MinMax, infinite range", new MinMaxNormalizeTransform("X", [float.NegativeInfinity], [float.NaN])),
        ("MeanVariance", new MeanVarianceNormalizeTransform("X", [0.1], [1.0 / 3], "Out")),
        ("MeanVariance, NaN", new MeanVarianceNormalizeTransform("X", [0], [double.NaN])),
        ("Bin", new BinNormalizeTransform("X", [[-5f, 0.1f, 5f]], "Out")),
        ("Pca", new PcaTransform("Inputs", Components, whiten: true, "Few")),
        ("Pca, in place", new PcaTransform("Inputs", Components)),
        ("ReplaceMissing", new MissingValueReplaceTransform("Gaps", ReplacementValue.Constant(-0.1f))),
        ("IndicateMissing", new MissingValueIndicateTransform("Gaps", "WasMissing")),
        ("IndicateMissing, default name", new MissingValueIndicateTransform("Gaps")),
        ("DropMissing", new MissingValueDropTransform("X", "Gaps")),
        ("Hash", new HashTransform("Colour", 9, 77, "Hash")),
        ("Convert", new TypeConvertTransform("Key", typeof(double))),
        ("MutualInfo", new MutualInfoFeatureSelectionTransform("IsPositive", ["X", "Text"])),

        ("LinearScoring", new LinearScoringTransform(Linear, "Inputs", 0.8)),
        ("Calibrator", new ComposedTransform([
            new LinearScoringTransform(Linear, "Inputs"),
            new ColumnCopyTransform("Score", "Raw"),
            new CalibratorTransform(-1.7, 0.3, "Score", 0.35)])),
        ("RegressionScoring", new RegressionScoringTransform(Linear, "Inputs")),
        ("RegressionScoring, exp", new RegressionScoringTransform(Linear, "Inputs", applyExp: true)),

        ("SsaSpike", new SsaSpikeDetector(Ssa, "X", ErrorFunction.SquaredDifference, AlertingMode.RawScore, 5, AnomalySide.NegativeOnly, MartingaleType.Power, 20)),
        ("SsaChangePoint", new SsaChangePointDetector(Ssa, "X", ErrorFunction.SignedProportion, AlertingMode.MartingaleScore, 1.5, AnomalySide.PositiveOnly, MartingaleType.Mixture, 20)),
        ("SsaForecaster", new SsaForecaster(Ssa, "X", 4, 0.99f)),
        ("IidSpike", new IidSpikeDetector("X", AlertingMode.MartingaleScore, 1.5, AnomalySide.PositiveOnly, MartingaleType.Mixture, 15)),
        ("IidChangePoint", new IidChangePointDetector("X", AlertingMode.MartingaleScore, 1.5, AnomalySide.NegativeOnly, MartingaleType.Mixture, 15)),
        ("SpectralResidual", new SpectralResidualDetector("X", 30, 2, 6, 0.7)),

        ("Adapter, SSA anomaly", new ScanTransformAdapter<SsaAnomalyState>(new SsaSpikeDetector(Ssa, "X"))),
        ("Adapter, SSA forecast", new ScanTransformAdapter<SsaForecastState>(new SsaForecaster(Ssa, "X"))),
        ("Adapter, IID", new ScanTransformAdapter<IidAnomalyState>(new IidSpikeDetector("X"))),
        ("Adapter, spectral", new ScanTransformAdapter<SpectralResidualState>(new SpectralResidualDetector("X", 16))),
    ];

    private static SsaModelParameters SsaParameters()
        => (SsaModelParameters)new SsaForecastingLearner("X").Fit(new LearnerInput(Data.Table(200, seed: 1))).Parameters;

    public static TheoryData<string> CaseNames => [.. Cases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void LoadedTransform_GivesTheSameOutput(string name)
    {
        var transform = Cases.Single(c => c.Name == name).Transform;
        RoundTrip.AssertSame(transform, RoundTrip.SaveAndLoad(transform), Table);
    }

    [Fact]
    public void SpectralResidual_KeepsItsThreshold() // the scores of the table rarely fall near it
        => Assert.Equal(0.7, Assert.IsType<SpectralResidualDetector>(
            RoundTrip.SaveAndLoad(new SpectralResidualDetector("X", threshold: 0.7))).Threshold);

    // ── Values of an open type ───────────────────────────────────

    public static TheoryData<object> Replacements =>
    [
        true, 'x', (sbyte)-3, (byte)200, (short)-300, (ushort)60000, -5, 4000000000u, long.MinValue, ulong.MaxValue,
        float.NaN, 0.1, 1.10m, "unknown", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local)
    ];

    [Theory]
    [MemberData(nameof(Replacements))]
    public void ReplacementValue_KeepsItsTypeAndValue(object value)
    {
        var loaded = Assert.IsType<MissingValueReplaceTransform>(RoundTrip.SaveAndLoad(
            new MissingValueReplaceTransform("A", ReplacementValue.Constant(value)))).Replacement.Value;
        Assert.IsType(value.GetType(), loaded);
        Assert.Equal(value, loaded);
        if (value is DateTime time)
            Assert.Equal(time.Kind, ((DateTime)loaded).Kind);
    }

    [Fact]
    public void ReplacementValue_OfAnotherType_IsRefused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RoundTrip.SaveAndLoad(
            new MissingValueReplaceTransform("A", ReplacementValue.Constant(DayOfWeek.Friday))));
        Assert.Contains("System.DayOfWeek", ex.Message);
    }

    [Theory]
    [InlineData(typeof(bool))]
    [InlineData(typeof(uint))]
    [InlineData(typeof(float))]
    [InlineData(typeof(decimal))]
    [InlineData(typeof(string))]
    [InlineData(typeof(object))]
    public void ConvertTarget_RoundTrips(Type type)
        => Assert.Equal(type, Assert.IsType<TypeConvertTransform>(
            RoundTrip.SaveAndLoad(new TypeConvertTransform("A", type))).TargetType);

    [Fact]
    public void ConvertTarget_OfAnotherType_IsRefused()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => RoundTrip.SaveAndLoad(new TypeConvertTransform("A", typeof(Guid))));
        Assert.Contains("System.Guid", ex.Message);
    }

    [Fact]
    public void MapWithItsOwnComparer_IsRefused()
    {
        // Restored with ordinal keys it would map "RED" to -1 instead of 0.
        var pairs = new Dictionary<string, int> { ["red"] = 0 };
        foreach (IReadOnlyDictionary<string, int> map in new IReadOnlyDictionary<string, int>[]
                 {
                     new Dictionary<string, int>(pairs, StringComparer.OrdinalIgnoreCase),
                     pairs.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
                 })
        {
            var ex = Assert.Throws<InvalidOperationException>(
                () => RoundTrip.SaveAndLoad(new ValueToKeyTransform("Colour", map)));
            Assert.Contains("compares its keys", ex.Message);
        }

        var ordinal = new ValueToKeyTransform("Colour", pairs.ToFrozenDictionary(StringComparer.Ordinal));
        RoundTrip.AssertSame(ordinal, RoundTrip.SaveAndLoad(ordinal), Table);
    }

    // ── Learned parameters keep everything, not only what scoring reads ──

    [Fact]
    public void LinearParameters_KeepNamesAndStatistics()
    {
        var parameters = new LinearModelParameters([1, 2], 3)
        {
            FeatureNames = ["a", "b"],
            Statistics = [new WeightStatistics(1, 0.5, 2, 0.04), new WeightStatistics(2, double.NaN, double.PositiveInfinity, 0)]
        };
        var loaded = Assert.IsType<LinearModelParameters>(
            RoundTrip.SaveAndLoad(new Model(new LinearScoringTransform(parameters), parameters,
                new DataSchema(new DataField("Features", DataType.Vector(DataType.Float32, 2))))).Parameters);
        Assert.Equal(parameters.Weights, loaded.Weights);
        Assert.Equal(parameters.Bias, loaded.Bias);
        Assert.Equal(parameters.FeatureNames, loaded.FeatureNames);
        Assert.Equal(parameters.Statistics, loaded.Statistics);
    }

    [Fact]
    public void SsaParameters_KeepEverything()
    {
        var parameters = new SsaModelParameters(3, 40, 2, [0.1, 0.2], [1, 2, 3, 4, 5, 6], [9, 8], [0.5, 0.25], 1.5);
        var loaded = Assert.IsType<SsaModelParameters>(
            RoundTrip.SaveAndLoad(new Model(new SsaForecaster(parameters), parameters, new DataSchema(new DataField("Value", DataType.Float32)))).Parameters);
        Assert.Equal((3, 40, 2), (loaded.WindowSize, loaded.SeriesLength, loaded.Rank));
        Assert.Equal(parameters.AutoRegressiveCoefficients, loaded.AutoRegressiveCoefficients);
        Assert.Equal(parameters.Eigenvectors, loaded.Eigenvectors);
        Assert.Equal(parameters.SingularValues, loaded.SingularValues);
        Assert.Equal(parameters.InitialStateVector, loaded.InitialStateVector);
    }

    [Fact]
    public void TextOptions_KeepEverything()
    {
        var options = new TextFeaturizeOptions
        {
            CaseNormalize = false, RemoveStopWords = false, NgramMin = 2, NgramMax = 5, MaxFeatures = 7, Separators = ['x', '\uD83D']
        };
        var loaded = Assert.IsType<TextFeaturizeTransform>(
            RoundTrip.SaveAndLoad(new TextFeaturizeTransform("A", "B", Colours, [1, 2, 3], options))).Options;
        Assert.Equal(options.Separators, loaded.Separators);
        Assert.Equal(options, loaded with { Separators = options.Separators });
    }

    [Fact]
    public void TreeEnsembleParameters_KeepFeatureImportance()
    {
        var model = Models.Trees(LightGBM.TreeEnsembleScoringTransform.OutputMode.Regression, 1);
        var loaded = Assert.IsType<LightGBM.TreeEnsembleParameters>(RoundTrip.SaveAndLoad(model).Parameters);
        Assert.Equal([3, 1.5, 0], loaded.FeatureImportance!);
        Assert.Equal(6, loaded.Ensemble.Trees.Count);
        Assert.Equal([0, 40], loaded.Ensemble.Trees[0].CategoricalValues[1]!.Order());
    }

    [Fact]
    public void PreparationParameters_RoundTrip()
    {
        T Parameters<T>(T value) where T : ILearnedParameters
            => Assert.IsType<T>(RoundTrip.SaveAndLoad(new Model(new ColumnCopyTransform("a", "b"), value, new DataSchema(new DataField("a", DataType.Float32)))).Parameters);

        var range = Parameters(new NormalizationParameters([0.1f, 2f], [0.7f, 3f]));
        Assert.Equal([0.1f, 2f], range.Min);
        Assert.Equal([0.7f, 3f], range.Max);
        var statistics = Parameters(new MeanVarianceParameters([0.1, 2], [0.7, 3]));
        Assert.Equal([0.1, 2], statistics.Mean);
        Assert.Equal([0.7, 3], statistics.StdDev);
        Assert.Equal(new MissingValueParameters(0.1f), Parameters(new MissingValueParameters(0.1f)));
        Assert.Equal<float[]>([[0.1f, 2f], []], Parameters(new BinParameters([[0.1f, 2f], []])).Edges);
        Assert.Equal(Colours, Parameters(new OneHotParameters(Colours)).KeyMapping);
        var encoding = Parameters(new TargetEncodeParameters(Colours, [0.1f, 0.2f, 0.3f], 0.5f));
        Assert.Equal(Colours, encoding.Keys);
        Assert.Equal([0.1f, 0.2f, 0.3f], encoding.Values);
        Assert.Equal(0.5f, encoding.Mean);
        Assert.Equal(0.1, Parameters(new MutualInfoParameters(new Dictionary<string, double> { ["x"] = 0.1 })).FeatureScores["x"]);
        var components = Parameters(Components);
        Assert.Equal(Components.Mean, components.Mean);
        Assert.Equal<double[]>(Components.Components, components.Components);
        Assert.Equal(Components.ExplainedVariance, components.ExplainedVariance);
        Assert.Equal(Components.ExplainedVarianceRatio, components.ExplainedVarianceRatio);
        var text = Parameters(new TextFeaturizeParameters(Colours, [0.1, 0.2, 0.3]));
        Assert.Equal(Colours, text.FeatureIndex);
        Assert.Equal([0.1, 0.2, 0.3], text.IdfWeights);
    }
}
