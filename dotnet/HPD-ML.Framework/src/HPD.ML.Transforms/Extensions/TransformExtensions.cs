namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// C# 14 extension members for transform and learner discovery.
/// </summary>
public static class TransformExtensions
{
    extension(ITransform)
    {
        // ── Categorical ────────────────────────────────────────
        public static ITransform OneHotEncode(
            string columnName, IReadOnlyDictionary<string, int> mapping, string? outputColumn = null)
            => new OneHotEncodeTransform(columnName, mapping, outputColumn);

        public static ITransform ValueToKey(
            string columnName, IReadOnlyDictionary<string, int> mapping, string? outputColumn = null)
            => new ValueToKeyTransform(columnName, mapping, outputColumn);

        public static ITransform KeyToValue(
            string columnName, IReadOnlyList<string> keyValues, string? outputColumn = null)
            => new KeyToValueTransform(columnName, keyValues, outputColumn);

        // ── Combining ──────────────────────────────────────────
        /// <summary>
        /// Joins numeric or bool scalar columns and float vector columns, in the order given, into one
        /// column of float vectors. An existing column with the output name is replaced.
        /// </summary>
        public static ITransform Concatenate(string outputColumn, params string[] inputColumns)
            => new ConcatenateTransform(outputColumn, inputColumns);

        // ── Missing Values ─────────────────────────────────────
        public static ITransform ReplaceMissing(
            string columnName, ReplacementValue replacement)
            => new MissingValueReplaceTransform(columnName, replacement);

        public static ITransform IndicateMissing(
            string columnName, string? indicatorColumn = null)
            => new MissingValueIndicateTransform(columnName, indicatorColumn);

        public static ITransform DropMissing(params string[] columnNames)
            => new MissingValueDropTransform(columnNames);

        // ── Conversion ─────────────────────────────────────────
        public static ITransform Hash(string columnName, int numBits = 16, string? outputColumn = null)
            => new HashTransform(columnName, numBits, outputColumnName: outputColumn);

        public static ITransform ConvertType(string columnName, Type targetType)
            => new TypeConvertTransform(columnName, targetType);
    }

    extension(ILearner)
    {
        // ── Normalization Learners ─────────────────────────────
        public static ILearner MinMaxNormalize(
            string columnName, float scaleMin = 0f, float scaleMax = 1f, string? outputColumn = null)
            => new MinMaxNormalizeLearner(columnName, scaleMin, scaleMax, outputColumn);

        public static ILearner MeanVarianceNormalize(
            string columnName, string? outputColumn = null)
            => new MeanVarianceNormalizeLearner(columnName, outputColumn);

        public static ILearner BinNormalize(
            string columnName, int numBins = 10, string? outputColumn = null)
            => new BinNormalizeLearner(columnName, numBins, outputColumn);

        // ── Component Analysis Learners ────────────────────────
        /// <summary>
        /// Principal component analysis: many numbers of a vector column become fewer ones that keep most of how the
        /// rows differ. The values should be on one scale first, as after MeanVarianceNormalize.
        /// </summary>
        public static ILearner Pca(
            string columnName = "Features", PcaOptions? options = null, string? outputColumn = null)
            => new PcaLearner(columnName, options, outputColumn);

        // ── Categorical Learners ───────────────────────────────
        /// <summary>
        /// Replaces each value of a column by the mean label of its rows (<see cref="TargetEncodeLearner"/>). The
        /// training rows that later steps see get their numbers out of fold, from other rows' labels only: the step is
        /// cross-fitted, with these folds.
        /// </summary>
        public static ILearner TargetEncode(
            string columnName, string labelColumn, int folds = 5, SplitBy? by = null, int? seed = null,
            double smoothing = 10, string? outputColumn = null)
            => new TargetEncodeLearner(columnName, labelColumn, folds, by, seed, smoothing, outputColumn)
                .CrossFit(folds, by, seed);

        public static ILearner OneHotEncode(
            string columnName, int maxCategories = 1000, string? outputColumn = null)
            => new OneHotEncodeLearner(columnName, maxCategories, outputColumn);

        // ── Missing Value Learners ─────────────────────────────
        public static ILearner ReplaceMissing(
            string columnName, ReplacementStrategy strategy = ReplacementStrategy.Mean)
            => new MissingValueReplaceLearner(columnName, strategy);

        // ── Text Learners ──────────────────────────────────────
        public static ILearner TextFeaturize(
            string columnName, string? outputColumn = null, TextFeaturizeOptions? options = null)
            => new TextFeaturizeLearner(columnName, outputColumn, options);

        // ── Feature Selection Learners ──────────────────────────
        public static ILearner MutualInfoFeatureSelection(
            string labelColumn, string[] featureColumns, int topK = 10, int numBins = 32)
            => new MutualInfoFeatureSelectionLearner(labelColumn, featureColumns, topK, numBins);
    }
}
