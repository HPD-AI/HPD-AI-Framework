namespace HPD.ML.EndToEnd.Tests;

using System.Globalization;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.BinaryClassification;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.LightGBM;
using HPD.ML.LightGBM.Tests;
using HPD.ML.MulticlassClassification;
using HPD.ML.Recommendation;
using HPD.ML.Regression;
using HPD.ML.Text;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;

/// <summary>
/// What every classical learner predicts on fixed data, held to LearnerBaselines.txt, so that a change of how data is
/// held or read does not change what is learned unnoticed. Data is built and read in <see cref="BaselineData"/> only.
/// To write the file again, on purpose: HPD_WRITE_BASELINES=1 dotnet test -f net10.0 --filter LearnerBaseline
/// </summary>
public sealed class LearnerBaselineTests
{
    private const double Tolerance = 1e-5;
    private const string FileName = "LearnerBaselines.txt";

    /// <param name="Learner">The class that the case is the baseline of.</param>
    private sealed record Case(string Name, Type Learner, Func<(string Column, string Values)[]> Run);

    // Before Cases, which reads it.
    private static readonly string[] Binary = ["Score", "Probability", "PredictedLabel"];

    private static readonly Case[] Cases =
    [
        // Regression
        Fit<OrdinaryLeastSquaresLearner>("ols", BaselineData.Regression, Filled | new OrdinaryLeastSquaresLearner(), "Score"),
        Fit<PoissonRegressionLearner>("poisson", BaselineData.Counts, Filled | new PoissonRegressionLearner(), "Score"),
        Fit<SdcaRegressionLearner>("sdca-regression", BaselineData.Regression,
            Filled | new SdcaRegressionLearner(options: new() { Seed = 7, NumberOfIterations = 50 }), "Score"),
        Fit<OnlineGradientDescentLearner>("ogd", BaselineData.Regression,
            Filled | new OnlineGradientDescentLearner(options: new() { NumberOfIterations = 5, LearningRate = 0.02 }), "Score"),
        Continue<OnlineGradientDescentLearner>("ogd-continued", BaselineData.Regression,
            Filled | new OnlineGradientDescentLearner(options: new() { LearningRate = 0.02 }), "Score"),

        // Binary. The averaged perceptron and the linear SVM also train on rows with gaps.
        Fit<AveragedPerceptronLearner>("averaged-perceptron", BaselineData.Binary, CountFilled | new AveragedPerceptronLearner(), Binary),
        Continue<AveragedPerceptronLearner>("averaged-perceptron-continued", BaselineData.Binary,
            CountFilled | new AveragedPerceptronLearner(options: new() { NumberOfIterations = 3 }), Binary),
        Fit<LinearSvmLearner>("linear-svm", BaselineData.Binary,
            CountFilled | new LinearSvmLearner(options: new() { Seed = 7 }), Binary),
        // Validation rows calibrate the probability, which rows with gaps would make NaN.
        Fit<LinearSvmLearner>("linear-svm-calibrated", BaselineData.Binary,
            Filled | new LinearSvmLearner(options: new() { Seed = 7 }), Binary, validation: true),
        Fit<LogisticRegressionLearner>("logistic-regression", BaselineData.Binary, Filled | new LogisticRegressionLearner(), Binary),
        Fit<SdcaLearner>("sdca-binary", BaselineData.Binary, Filled | new SdcaLearner(options: new() { Seed = 7 }), Binary),

        // Multiclass
        Fit<MulticlassLogisticRegressionLearner>("multiclass-logistic-regression", BaselineData.Multiclass,
            AllFilled | new MulticlassLogisticRegressionLearner(), "Score", "PredictedLabel"),
        Fit<NaiveBayesLearner>("naive-bayes", BaselineData.Multiclass, AllFilled | new NaiveBayesLearner(), "Score", "PredictedLabel"),

        // Clustering
        Fit<KMeansLearner>("kmeans", BaselineData.Regression,
            Filled | new KMeansLearner(options: new() { NumberOfClusters = 3, Seed = 7 }), "PredictedLabel", "Score"),
        Fit<KMeansLearner>("kmeans-random-start", BaselineData.Regression,
            Filled | new KMeansLearner(options: new() { NumberOfClusters = 3, Seed = 7, Initialization = KMeansInitialization.Random }),
            "PredictedLabel", "Score"),
        Fit<MiniBatchKMeansLearner>("mini-batch-kmeans", BaselineData.Regression,
            Filled | new MiniBatchKMeansLearner(options: new() { NumberOfClusters = 3, Seed = 7, BatchSize = 16, MaxIterations = 20 }),
            "PredictedLabel", "Score"),
        Fit<DbscanLearner>("dbscan", BaselineData.Regression,
            AllFilled | new DbscanLearner(0.9, options: new() { MinimumNeighbors = 4 }), "PredictedLabel"),

        // Anomaly detection
        Fit<IsolationForestLearner>("isolation-forest", BaselineData.Regression,
            AllFilled | new IsolationForestLearner(options: new() { Seed = 7, NumberOfTrees = 20, RowsPerTree = 32, ExpectedShare = 0.1 }),
            "Score", "PredictedLabel"),

        // LightGBM, which takes gaps as they are. One thread, or sums can differ between machines.
        Fit<LightGbmLearner>("lightgbm-regression", BaselineData.Regression,
            CountFilled | Gbm(LightGbmObjective.Regression), "Score"),
        Fit<LightGbmLearner>("lightgbm-binary", BaselineData.Binary,
            CountFilled | Gbm(LightGbmObjective.Binary), Binary, validation: true),
        Fit<LightGbmLearner>("lightgbm-multiclass", BaselineData.Multiclass,
            CountFilled | Gbm(LightGbmObjective.Multiclass), "Score", "PredictedLabel"),
        Fit<LightGbmLearner>("lightgbm-ranking", BaselineData.Ranking,
            CountFilled | Gbm(LightGbmObjective.Ranking), "Score"),

        // Recommendation. Ids and ratings with gaps are refused by Fit, so only the rows asked about have them.
        new("matrix-factorization", typeof(MatrixFactorizationLearner), () => Recommend(
            new MatrixFactorizationLearner("User", "Item", "Stars", new() { Seed = 7, Factors = 3 }), validation: false)),
        new("matrix-factorization-validated", typeof(MatrixFactorizationLearner), () => Recommend(
            new MatrixFactorizationLearner("User", "Item", "Stars", new() { Seed = 7, Factors = 3, L2Regularization = 0.05 }), validation: true)),
        new("implicit-matrix-factorization", typeof(ImplicitMatrixFactorizationLearner), () => Recommend(
            new ImplicitMatrixFactorizationLearner("User", "Item", "Stars", new() { Seed = 7, Factors = 3 }), validation: false)),

        // Time series. Fit gives no usable model from a series with gaps, so only the series asked about has them.
        Series<SsaForecastingLearner>("ssa-forecasting",
            new SsaForecastingLearner(options: new() { Horizon = 3 }), "Forecast", "LowerBound", "UpperBound"),
        Series<SsaAnomalyLearner>("ssa-spike",
            new SsaAnomalyLearner(), "Alert", "RawScore", "PValue", "MartingaleScore"),
        Series<SsaAnomalyLearner>("ssa-change-point",
            new SsaAnomalyLearner(options: new() { IsChangePoint = true, Martingale = MartingaleType.Power }),
            "Alert", "RawScore", "PValue", "MartingaleScore"),

        // Transforms that learn
        Fit<MinMaxNormalizeLearner>("min-max", BaselineData.Regression, new MinMaxNormalizeLearner("Weight"), "Weight"),
        Fit<MinMaxNormalizeLearner>("min-max-vector", BaselineData.Regression, CountFilled | new MinMaxNormalizeLearner("Features"), "Features"),
        Fit<MeanVarianceNormalizeLearner>("mean-variance", BaselineData.Regression, new MeanVarianceNormalizeLearner("Weight"), "Weight"),
        Fit<MeanVarianceNormalizeLearner>("mean-variance-vector", BaselineData.Regression,
            CountFilled | new MeanVarianceNormalizeLearner("Features"), "Features"),
        Fit<BinNormalizeLearner>("bin", BaselineData.Regression, new BinNormalizeLearner("Weight", 5), "Weight"),
        Fit<BinNormalizeLearner>("bin-vector", BaselineData.Regression, CountFilled | new BinNormalizeLearner("Features", 4), "Features"),
        Fit<PcaLearner>("pca", BaselineData.Regression, AllFilled | new PcaLearner(options: new() { Components = 2 }), "Features"),
        Fit<PcaLearner>("pca-whitened", BaselineData.Regression,
            AllFilled | new PcaLearner(options: new() { Components = 3, Whiten = true }), "Features"),
        Fit<OneHotEncodeLearner>("one-hot-whole-number", BaselineData.Regression, new OneHotEncodeLearner("Count"), "Count"),
        Fit<OneHotEncodeLearner>("one-hot-text", BaselineData.Texts, new OneHotEncodeLearner("Colour"), "Colour"),
        Fit<TargetEncodeLearner>("target-encode", BaselineData.Regression, new TargetEncodeLearner("Count", "Label"), "Count"),
        Fit<MissingValueReplaceLearner>("replace-missing-mean", BaselineData.Regression, new MissingValueReplaceLearner("Count"), "Count"),
        Fit<MissingValueReplaceLearner>("replace-missing-median", BaselineData.Regression,
            new MissingValueReplaceLearner("Weight", ReplacementStrategy.Median), "Weight"),
        Fit<MissingValueReplaceLearner>("replace-missing-mode", BaselineData.Regression,
            new MissingValueReplaceLearner("Count", ReplacementStrategy.Mode), "Count"),
        Fit<MutualInfoFeatureSelectionLearner>("mutual-info", BaselineData.Binary,
            Filled | new MutualInfoFeatureSelectionLearner("Label", ["Size", "Weight", "Count", "Noise"], topK: 2, numBins: 4), []),
        Fit<TextFeaturizeLearner>("text-featurize", BaselineData.Texts, new TextFeaturizeLearner("Text", "Terms"), "Terms"),
        Fit<WordsLearner>("words", BaselineData.Texts, new WordsLearner("Text", 6, "Ids"), "Ids"),
    ];

    /// <summary>For learners that take no gaps: fills them, and puts the numbers together.</summary>
    private static ILearner Filled => new MissingValueReplaceLearner("Weight") | CountFilled;

    /// <summary>For learners that also refuse a gap in the rows asked about.</summary>
    private static ILearner AllFilled => new MissingValueReplaceLearner("Size") | Filled;

    /// <summary>
    /// For learners that take a gap in a float. A whole number with gaps cannot be put together with others, and filling
    /// it leaves its type as it was, so it is converted too.
    /// </summary>
    private static ILearner CountFilled => new MissingValueReplaceLearner("Count", ReplacementStrategy.Median)
        | ITransform.ConvertType("Count", typeof(float))
        | ITransform.Concatenate("Features", "Size", "Weight", "Count");

    private static LightGbmLearner Gbm(LightGbmObjective objective) => new(options: new()
    {
        Objective = objective,
        NumberOfClasses = objective == LightGbmObjective.Multiclass ? 3 : null,
        NumberOfIterations = 10,
        NumberOfLeaves = 7,
        MinDataInLeaf = 5,
        MinDataPerCategoricalGroup = 5,
        NumberOfThreads = 1,
        Seed = 7,
    });

    private static Case Fit<T>(string name, Func<int, bool, IDataHandle> data, ILearner learner, string output) =>
        Fit<T>(name, data, learner, [output]);

    private static Case Fit<T>(
        string name, Func<int, bool, IDataHandle> data, ILearner learner, string first, params string[] more) =>
        Fit<T>(name, data, learner, [first, .. more]);

    private static Case Fit<T>(
        string name, Func<int, bool, IDataHandle> data, ILearner learner, string[] outputs, bool validation = false) =>
        new(name, typeof(T), () =>
        {
            var model = learner.Fit(new LearnerInput(data(1, false), validation ? data(2, false) : null));
            var scored = model.Transform.Apply(data(3, true));
            // A case without outputs is about which columns are left.
            return outputs.Length == 0
                ? [("columns", string.Join(' ', scored.Schema.Fields.Select(c => c.Name)))]
                : BaselineData.Read(scored, outputs);
        });

    private static Case Continue<T>(string name, Func<int, bool, IDataHandle> data, ILearner learner, params string[] outputs) =>
        new(name, typeof(T), () =>
        {
            var first = learner.Fit(new LearnerInput(data(1, false)));
            var model = learner.Fit(new LearnerInput(data(2, false), InitialModel: first));
            return BaselineData.Read(model.Transform.Apply(data(3, true)), outputs);
        });

    private static Case Series<T>(string name, ILearner learner, params string[] outputs) =>
        new(name, typeof(T), () =>
        {
            var model = learner.Fit(new LearnerInput(BaselineData.Series(60, gaps: false)));
            (string, string)[] whole = BaselineData.Read(model.Transform.Apply(BaselineData.Series(40, gaps: false)), outputs);
            var gaps = BaselineData.Read(model.Transform.Apply(BaselineData.Series(24, gaps: true)), outputs);
            return [.. whole, .. gaps.Select(c => (c.Column + "-with-gaps", c.Values))];
        });

    private static (string, string)[] Recommend(ILearner learner, bool validation)
    {
        var model = learner.Fit(new LearnerInput(BaselineData.Ratings(1), validation ? BaselineData.Ratings(2) : null));
        var scored = BaselineData.Read(model.Transform.Apply(BaselineData.Pairs()), ["Score", "Known"]);
        return
        [
            .. scored,
            ("recommend", BaselineData.Items(model.Recommend(1, count: 5, includeSeen: true))),
            ("similar", BaselineData.Items(model.Similar("item2", count: 5))),
        ];
    }

    public static TheoryData<string> Names => [.. Cases.Where(c => c.Learner != typeof(LightGbmLearner)).Select(c => c.Name)];

    public static TheoryData<string> LightGbmNames => [.. Cases.Where(c => c.Learner == typeof(LightGbmLearner)).Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public void Predicts_AsRecorded(string name) => Check(name);

    [NativeTheory]
    [MemberData(nameof(LightGbmNames))]
    public void LightGbm_PredictsAsRecorded(string name) => Check(name);

    [Fact]
    public void EveryLearner_HasABaseline()
    {
        // Neural networks are not classical; a pipeline has no parameters of its own.
        var libraries = Cases.Select(c => c.Learner.Assembly).Distinct();
        var learners = libraries.SelectMany(a => a.GetExportedTypes())
            .Where(t => t is { IsAbstract: false } && t.IsAssignableTo(typeof(ILearner)));
        Assert.Empty(learners.Except(Cases.Select(c => c.Learner)).Select(t => t.Name));

        Assert.Equal(
            Cases.Select(c => c.Name).Order(StringComparer.Ordinal),
            Recorded().Keys.Select(k => k.Case).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Baselines_AreWritten_OnlyWhenAskedFor()
    {
        if (Environment.GetEnvironmentVariable("HPD_WRITE_BASELINES") != "1")
            return;
        var lines = Cases.SelectMany(c => c.Run().Select(o => $"{c.Name}\t{o.Column}\t{o.Values}"));
        File.WriteAllText(Path.Combine(SourceFolder(), FileName), string.Join('\n', lines) + "\n");
        Assert.Fail($"{FileName} was written again. Run without HPD_WRITE_BASELINES.");
    }

    private static string SourceFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static Dictionary<(string Case, string Column), string> Recorded() =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, FileName))
            .Select(line => line.Split('\t'))
            .ToDictionary(p => (p[0], p[1]), p => p[2]);

    private static void Check(string name)
    {
        var recorded = Recorded();
        var actual = Cases.Single(c => c.Name == name).Run();

        Assert.Equal(recorded.Keys.Where(k => k.Case == name).Select(k => k.Column).Order(), actual.Select(a => a.Column).Order());
        foreach (var (column, values) in actual)
        {
            string[] expectedRows = recorded[(name, column)].Split(' '), rows = values.Split(' ');
            Assert.Equal(expectedRows.Length, rows.Length);
            for (int row = 0; row < rows.Length; row++)
            {
                string[] expected = expectedRows[row].Split(';'), got = rows[row].Split(';');
                Assert.True(
                    expected.Length == got.Length && expected.Zip(got).All(p => Same(p.First, p.Second)),
                    $"{name}, {column}, value {row}: recorded {expectedRows[row]}, now {rows[row]}.");
            }
        }
    }

    private static bool Same(string expected, string actual) =>
        expected == actual
        || (double.TryParse(expected, CultureInfo.InvariantCulture, out double a)
            && double.TryParse(actual, CultureInfo.InvariantCulture, out double b)
            && Math.Abs(a - b) <= Tolerance * Math.Max(1, Math.Abs(a)));
}

/// <summary>
/// All data of the baselines, and how it is read back: the only place that knows how data is held. Values are drawn from
/// <see cref="Random"/> with fixed seeds, in a fixed order.
/// </summary>
internal static class BaselineData
{
    private const int TrainRows = 64, AskedRows = 16;

    /// <summary>
    /// Size and Noise are whole; Weight has empty values; Count is a whole number with gaps. The rows asked about have
    /// gaps in Size too.
    /// </summary>
    private static IDataHandle Numbers<T>(
        int seed, bool asked, Func<double, double, int, Random, T> label, params (string, Array)[] more)
    {
        int rows = asked ? AskedRows : TrainRows;
        var random = new Random(seed);
        float[] size = new float[rows], weight = new float[rows], noise = new float[rows];
        var count = new int?[rows];
        var labels = new T[rows];
        for (int i = 0; i < rows; i++)
        {
            double a = random.NextDouble(), b = 5 * random.NextDouble();
            int c = random.Next(5);
            size[i] = asked && i % 7 == 5 ? float.NaN : (float)a;
            weight[i] = i % 9 == 4 ? float.NaN : (float)b;
            count[i] = i % 8 == 2 ? null : c;
            noise[i] = (float)random.NextDouble();
            labels[i] = label(a, b, c, random);
        }
        return Table.From([("Size", size), ("Weight", weight), ("Count", count), ("Noise", noise), ("Label", labels), .. more]);
    }

    public static IDataHandle Regression(int seed, bool asked) => Numbers(seed, asked,
        (a, b, c, r) => (float)(4 * a - b + 0.5 * c + 0.2 * r.NextDouble()));

    public static IDataHandle Counts(int seed, bool asked) => Numbers(seed, asked,
        (a, b, c, r) => (float)Math.Floor(Math.Exp(a + 0.2 * c - 0.1 * b) + r.NextDouble()));

    public static IDataHandle Binary(int seed, bool asked) => Numbers(seed, asked,
        (a, b, c, r) => 4 * a - b + 0.5 * c + 2 * r.NextDouble() > 1.5);

    public static IDataHandle Multiclass(int seed, bool asked) => Numbers(seed, asked,
        (a, b, c, r) => (uint)Math.Clamp((int)((4 * a - b + 0.5 * c + r.NextDouble() + 3) / 2.5), 0, 2));

    /// <summary>Groups of eight rows, with a relevance of 0 to 3.</summary>
    public static IDataHandle Ranking(int seed, bool asked) => Numbers(seed, asked,
        (a, b, c, r) => (float)Math.Clamp((int)(2 * a + 0.4 * c + r.NextDouble()), 0, 3),
        ("GroupId", Enumerable.Range(0, asked ? AskedRows : TrainRows).Select(i => i / 8).ToArray()));

    /// <summary>A colour and some words per row, among them none and an empty text.</summary>
    public static IDataHandle Texts(int seed, bool asked)
    {
        int rows = asked ? AskedRows : TrainRows;
        var random = new Random(seed);
        string[] colours = ["red", "green", "blue", "grey"], words = ["a", "big", "cat", "dog", "ran", "sat", "on", "the", "mat"];
        var colour = new string?[rows];
        var text = new string?[rows];
        for (int i = 0; i < rows; i++)
        {
            string drawn = colours[random.Next(colours.Length)];
            string sentence = string.Join(' ', Enumerable.Range(0, 1 + random.Next(5)).Select(_ => words[random.Next(words.Length)]));
            colour[i] = i % 9 == 4 ? null : i % 11 == 6 ? "" : drawn;
            text[i] = i % 9 == 2 ? null : i % 11 == 3 ? "" : sentence;
        }
        return Table.From(("Colour", colour), ("Text", text));
    }

    /// <summary>A wave with a trend and noise, and one spike.</summary>
    public static IDataHandle Series(int rows, bool gaps)
    {
        var random = new Random(5);
        var values = new float[rows];
        for (int i = 0; i < rows; i++)
        {
            float value = (float)(Math.Sin(i / 3.0) + 0.02 * i + 0.2 * random.NextDouble() + (i == 30 ? 3 : 0));
            values[i] = gaps && i % 11 == 7 ? float.NaN : value;
        }
        return Table.From(("Value", values));
    }

    public static IDataHandle Ratings(int seed)
    {
        var random = new Random(seed);
        int[] user = new int[150];
        var item = new string[150];
        var stars = new float[150];
        for (int i = 0; i < 150; i++)
        {
            user[i] = random.Next(12);
            int liked = random.Next(9);
            item[i] = "item" + liked;
            stars[i] = (float)(1 + (user[i] % 3 == liked % 3 ? 3 : 0) + random.NextDouble());
        }
        return Table.From(("User", user), ("Item", item), ("Stars", stars));
    }

    /// <summary>Pairs asked about: known ones, and people and items that are unknown or missing.</summary>
    public static IDataHandle Pairs() => Table.From(
        ("User", new int?[] { 0, 1, 2, 3, 4, 5, 99, null, 6 }),
        ("Item", new string?[] { "item0", "item1", "item5", "item3", "item7", "nothing", "item2", "item4", null }));

    public static string Items(IEnumerable<RecommendedItem> items) =>
        string.Join(' ', items.Select(i => $"{Text(i.Item)};{Text(i.Score)}"));

    /// <summary>Each column as one line: values apart by spaces, and the numbers of a vector by semicolons.</summary>
    public static (string Column, string Values)[] Read(IDataHandle data, string[] columns)
    {
        var values = columns.Select(_ => new List<string>()).ToArray();
        foreach (var batch in data.Batches(new() { Columns = columns }))
            using (batch)
                for (int row = 0; row < batch.Rows; row++)
                    for (int i = 0; i < columns.Length; i++)
                        values[i].Add(Text(batch[columns[i]].GetValue(row)));
        return [.. columns.Select((name, i) => (name, string.Join(' ', values[i])))];
    }

    private static string Text(object? value) => value switch
    {
        null => "null",
        float[] many => many.Length == 0 ? "-" : string.Join(';', many.Select(v => Text(v))),
        int[] many => many.Length == 0 ? "-" : string.Join(';', many),
        IFormattable one => one.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() is { Length: > 0 } text ? text : "-",
    };
}
