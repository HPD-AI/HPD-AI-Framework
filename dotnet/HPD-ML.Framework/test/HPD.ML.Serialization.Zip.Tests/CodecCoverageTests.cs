namespace HPD.ML.Serialization.Zip.Tests;

using System.Reflection;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.NeuralNetworks;
using HPD.ML.TimeSeries;
using HPD.ML.Transforms;

/// <summary>Fails when a transform or parameters type is added without deciding whether it can be saved.</summary>
public class CodecCoverageTests
{
    /// <summary>The types that cannot be saved, and why. Everything else needs a codec.</summary>
    private static readonly Dictionary<Type, string> NotSaveable = new()
    {
        [typeof(LambdaTransform)] = "runs arbitrary delegates",
        [typeof(BinaryClassificationMetricsTransform)] = "measures a model; not part of one",
        [typeof(MulticlassMetricsTransform)] = "measures a model; not part of one",
        [typeof(RegressionMetricsTransform)] = "measures a model; not part of one",
        [typeof(ClusteringMetricsTransform)] = "measures a model; not part of one",
        [typeof(RankingMetricsTransform)] = "measures a model; not part of one",
        [typeof(ConfusionMatrixTransform)] = "measures a model; not part of one",
    };

    /// <summary>Every project under src that builds a library.</summary>
    private static readonly Assembly[] Libraries =
    [
        typeof(ITransform).Assembly,
        typeof(Model).Assembly,
        typeof(OneHotEncodeTransform).Assembly,
        typeof(BinaryClassification.LinearModelParameters).Assembly,
        typeof(Regression.RegressionScoringTransform).Assembly,
        typeof(Clustering.ClusteringScoringTransform).Assembly,
        typeof(AnomalyDetection.IsolationForestParameters).Assembly,
        typeof(MulticlassClassification.ClassScoringTransform).Assembly,
        typeof(Recommendation.RecommendationParameters).Assembly,
        typeof(SsaForecaster).Assembly,
        typeof(NetworkTransform).Assembly,
        typeof(LightGBM.TreeEnsembleParameters).Assembly,
        typeof(Images.LoadImageTransform).Assembly,
        typeof(Text.WordsTransform).Assembly,
        typeof(BinaryClassificationMetricsTransform).Assembly,
        typeof(Tuning.Tuning).Assembly,
        typeof(ZipSerializer).Assembly,
        typeof(HPD.ML.Runtime.ModelRuntime).Assembly,
        typeof(HPD.ML.AspNetCore.HPDMLBuilder).Assembly,
        Assembly.Load("HPD.ML.DataSources"),
    ];

    public static IEnumerable<Type> Implementations<T>()
        => Libraries.SelectMany(a => a.GetTypes()).Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(T)));

    [Fact]
    public void EveryLibraryIsChecked()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HPD-ML.Framework.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var projects = Directory.GetFiles(Path.Combine(directory.FullName, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(p => Path.GetFileNameWithoutExtension(p))
            .Where(p => p is not "HPD.ML.Studio" and not "HPD.ML.NeuralNetworks.SourceGenerator" and not "HPD.ML.DataSources.SourceGenerator" // an application; the others run in the compiler
                and not "HPD.ML.NeuralNetworks.Mkl" // to reference one installs it; their own tests check that they have nothing to save
                and not "HPD.ML.NeuralNetworks.Pjrt"
                and not "HPD.ML.NeuralNetworks.Mlx");
        Assert.Equal(projects.Order(), Libraries.Select(a => a.GetName().Name).Order());
    }

    [Fact]
    public void EveryTransform_HasACodecOrAReason()
        => AssertCovered(Implementations<ITransform>(), new ZipSerializer().Transforms.Entries.Select(e => e.Type));

    [Fact]
    public void EveryParametersType_HasACodecOrAReason()
        => AssertCovered(Implementations<ILearnedParameters>(), new ZipSerializer().Parameters.Entries.Select(e => e.Type));

    [Fact]
    public void EveryScanTransform_CanBeSavedInsideAnAdapter()
    {
        var adapted = new ZipSerializer().Transforms.Entries.Select(e => e.Type).Where(t => t.IsGenericType)
            .Select(t => t.GetGenericArguments()[0]);
        var states = Implementations<ITransform>().SelectMany(t => t.GetInterfaces())
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IScanTransform<>))
            .Select(i => i.GetGenericArguments()[0]).Distinct();
        Assert.Equal(states.Select(t => t.Name).Order(), adapted.Select(t => t.Name).Order());
    }

    private static void AssertCovered(IEnumerable<Type> types, IEnumerable<Type> withCodec)
    {
        var covered = withCodec.Select(t => t.IsGenericType ? t.GetGenericTypeDefinition() : t).ToHashSet();
        var undecided = types.Where(t => !covered.Contains(t) && !NotSaveable.ContainsKey(t)).ToList();
        Assert.True(undecided.Count == 0,
            $"Add a codec, or an entry in {nameof(NotSaveable)}, for: {string.Join(", ", undecided)}");
        Assert.DoesNotContain(NotSaveable.Keys, covered.Contains);
    }

    /// <summary>These ids and versions are in saved files. Changing one makes older files unreadable.</summary>
    [Fact]
    public void Ids_AreStable()
    {
        var serializer = new ZipSerializer();
        Assert.Equal(
            """
            hpd.ml.bin-normalize
            hpd.ml.calibrator
            hpd.ml.class-scoring
            hpd.ml.clustering-scoring
            hpd.ml.column-copy
            hpd.ml.column-rename
            hpd.ml.column-select
            hpd.ml.composed
            hpd.ml.concatenate
            hpd.ml.dbscan-scoring
            hpd.ml.hash
            hpd.ml.iid-change-point-detector
            hpd.ml.iid-spike-detector
            hpd.ml.isolation-forest-scoring
            hpd.ml.key-to-value
            hpd.ml.linear-scoring
            hpd.ml.load-image
            hpd.ml.mean-variance-normalize
            hpd.ml.min-max-normalize
            hpd.ml.missing-value-drop
            hpd.ml.missing-value-indicate
            hpd.ml.missing-value-replace
            hpd.ml.mutual-info-feature-selection
            hpd.ml.neural-network
            hpd.ml.one-hot-encode
            hpd.ml.pca
            hpd.ml.recommendation-scoring
            hpd.ml.regression-scoring
            hpd.ml.scan-adapter.iid-anomaly
            hpd.ml.scan-adapter.spectral-residual
            hpd.ml.scan-adapter.ssa-anomaly
            hpd.ml.scan-adapter.ssa-forecast
            hpd.ml.spectral-residual-detector
            hpd.ml.ssa-change-point-detector
            hpd.ml.ssa-forecaster
            hpd.ml.ssa-spike-detector
            hpd.ml.target-encode
            hpd.ml.text-featurize
            hpd.ml.tokenize
            hpd.ml.tree-ensemble-scoring
            hpd.ml.type-convert
            hpd.ml.value-to-key
            hpd.ml.words
            """.Split('\n', StringSplitOptions.TrimEntries),
            serializer.Transforms.Entries.Select(e => e.TypeId).Order(StringComparer.Ordinal));
        Assert.Equal(
            """
            hpd.ml.bin-parameters
            hpd.ml.clustering-parameters
            hpd.ml.dbscan-parameters
            hpd.ml.implicit-matrix-factorization-parameters
            hpd.ml.isolation-forest-parameters
            hpd.ml.linear-parameters
            hpd.ml.matrix-factorization-parameters
            hpd.ml.mean-variance-parameters
            hpd.ml.min-max-parameters
            hpd.ml.missing-value-parameters
            hpd.ml.multiclass-linear-parameters
            hpd.ml.mutual-info-parameters
            hpd.ml.naive-bayes-parameters
            hpd.ml.neural-network-parameters
            hpd.ml.one-hot-parameters
            hpd.ml.pca-parameters
            hpd.ml.pipeline-parameters
            hpd.ml.ssa-parameters
            hpd.ml.target-encode-parameters
            hpd.ml.text-featurize-parameters
            hpd.ml.tree-ensemble-parameters
            hpd.ml.word-list
            """.Split('\n', StringSplitOptions.TrimEntries),
            serializer.Parameters.Entries.Select(e => e.TypeId).Order(StringComparer.Ordinal));
        // Everything that is not here is at version 1.
        var versions = new Dictionary<string, int>
        {
            ["hpd.ml.tokenize"] = 2,
            ["hpd.ml.tree-ensemble-scoring"] = 2,
            ["hpd.ml.tree-ensemble-parameters"] = 2,
            ["hpd.ml.neural-network"] = 2, // records the format of each weight
            ["hpd.ml.neural-network-parameters"] = 2, // ternary weights, saved as they are stored
            ["hpd.ml.ssa-parameters"] = 2, // records how far off the recurrence is
        };
        Assert.All(serializer.Transforms.Entries, e => Assert.Equal(versions.GetValueOrDefault(e.TypeId, 1), e.Version));
        Assert.All(serializer.Parameters.Entries, e => Assert.Equal(versions.GetValueOrDefault(e.TypeId, 1), e.Version));
    }

    /// <summary>Enums are saved as numbers. Append new members; do not reorder these.</summary>
    [Fact]
    public void EnumNumbers_AreStable()
    {
        static void Check<T>(params T[] inOrder) where T : struct, Enum
            => Assert.Equal(Enumerable.Range(0, inOrder.Length), inOrder.Select(v => Convert.ToInt32(v)));

        Check(ErrorFunction.SignedDifference, ErrorFunction.AbsoluteDifference, ErrorFunction.SignedProportion,
            ErrorFunction.AbsoluteProportion, ErrorFunction.SquaredDifference);
        Check(AlertingMode.RawScore, AlertingMode.PValueScore, AlertingMode.MartingaleScore);
        Check(AnomalySide.TwoSided, AnomalySide.PositiveOnly, AnomalySide.NegativeOnly);
        Check(MartingaleType.None, MartingaleType.Power, MartingaleType.Mixture);
        Check(Answer.Amount, Answer.YesNo, Answer.Class);
        Check(Text.Tokenizer.Kind.Bpe, Text.Tokenizer.Kind.Bert, Text.Tokenizer.Kind.SentencePiece);
        Check(Text.Split.Gpt2, Text.Split.Cl100k, Text.Split.O200k, Text.Split.Llama3);
        Check(LightGBM.TreeEnsembleScoringTransform.OutputMode.Regression,
            LightGBM.TreeEnsembleScoringTransform.OutputMode.BinaryClassification,
            LightGBM.TreeEnsembleScoringTransform.OutputMode.Multiclass,
            LightGBM.TreeEnsembleScoringTransform.OutputMode.LogLinkRegression);
        Check(LightGBM.MissingValueRoute.NaNAsZero, LightGBM.MissingValueRoute.NaNLeft, LightGBM.MissingValueRoute.NaNRight,
            LightGBM.MissingValueRoute.ZeroAndNaNLeft, LightGBM.MissingValueRoute.ZeroAndNaNRight);
    }
}
