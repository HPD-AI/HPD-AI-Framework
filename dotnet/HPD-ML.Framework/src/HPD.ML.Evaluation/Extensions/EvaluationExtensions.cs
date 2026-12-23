namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;

/// <summary>
/// C# 14 extension members for metric discovery.
/// </summary>
public static class EvaluationExtensions
{
    extension(ITransform)
    {
        /// <summary>
        /// Metrics for binary model output: AUC from the score, log loss from the probability, and
        /// accuracy, F1, precision and recall from the predicted label. The defaults match the
        /// columns every built-in binary model emits.
        /// </summary>
        /// <param name="labelColumn">True label.</param>
        /// <param name="probabilityColumn">Probability of the positive class, in [0, 1].</param>
        /// <param name="scoreColumn">Ranking score; higher means more likely positive.</param>
        /// <param name="predictedLabelColumn">The model's decision. Not read when <paramref name="threshold"/> is set.</param>
        /// <param name="threshold">
        /// Null evaluates the model's own decisions. A value in [0, 1] evaluates the decisions
        /// <c>probability &gt;= threshold</c> instead.
        /// </param>
        public static ITransform BinaryClassificationMetrics(
            string labelColumn = "Label",
            string probabilityColumn = "Probability",
            string scoreColumn = "Score",
            string predictedLabelColumn = "PredictedLabel",
            double? threshold = null)
            => new BinaryClassificationMetricsTransform(
                labelColumn, probabilityColumn, scoreColumn, predictedLabelColumn, threshold);

        public static ITransform MulticlassMetrics(
            string labelColumn = "Label",
            string predictedLabelColumn = "PredictedLabel",
            string scoreColumn = "Score")
            => new MulticlassMetricsTransform(labelColumn, predictedLabelColumn, scoreColumn);

        public static ITransform RegressionMetrics(
            string labelColumn = "Label",
            string scoreColumn = "Score",
            int? featureCount = null)
            => new RegressionMetricsTransform(labelColumn, scoreColumn, featureCount);

        public static ITransform RankingMetrics(
            string labelColumn = "Label",
            string scoreColumn = "Score",
            string groupColumn = "GroupId",
            int[]? truncationLevels = null)
            => new RankingMetricsTransform(labelColumn, scoreColumn, groupColumn, truncationLevels);

        public static ITransform ClusteringMetrics(
            string labelColumn = "Label",
            string predictedLabelColumn = "PredictedLabel",
            string scoreColumn = "Score",
            string featuresColumn = "Features")
            => new ClusteringMetricsTransform(labelColumn, predictedLabelColumn, scoreColumn, featuresColumn);

        public static ITransform ConfusionMatrix(
            string labelColumn = "Label",
            string predictedLabelColumn = "PredictedLabel")
            => new ConfusionMatrixTransform(labelColumn, predictedLabelColumn);
    }
}
