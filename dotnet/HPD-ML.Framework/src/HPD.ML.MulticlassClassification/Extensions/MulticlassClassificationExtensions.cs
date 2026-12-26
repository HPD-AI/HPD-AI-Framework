namespace HPD.ML.MulticlassClassification;

using HPD.ML.Abstractions;

/// <summary>
/// Learners for "which one of several". The label is a whole number from 0, as ValueToKey gives it. The model adds
/// Score, the probability of each class, and PredictedLabel, the most probable one.
/// </summary>
public static class MulticlassClassificationExtensions
{
    extension(ILearner)
    {
        /// <summary>A weight for each feature and class. Accurate and easy to read, and best with features of similar size.</summary>
        public static ILearner MulticlassLogisticRegression(
            string labelColumn = "Label",
            string featureColumn = "Features",
            MulticlassLogisticRegressionOptions? options = null)
            => new MulticlassLogisticRegressionLearner(labelColumn, featureColumn, options);

        /// <summary>
        /// The mean and the spread of each feature in each class. Very fast, and good with few rows, but its
        /// probabilities are often too sure, because it takes every feature as independent of the others.
        /// </summary>
        public static ILearner NaiveBayes(
            string labelColumn = "Label",
            string featureColumn = "Features",
            NaiveBayesOptions? options = null)
            => new NaiveBayesLearner(labelColumn, featureColumn, options);
    }
}
