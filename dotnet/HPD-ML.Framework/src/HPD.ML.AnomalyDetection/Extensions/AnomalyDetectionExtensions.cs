namespace HPD.ML.AnomalyDetection;

using HPD.ML.Abstractions;

public static class AnomalyDetectionExtensions
{
    extension(ILearner)
    {
        /// <summary>
        /// Finds rows that are unlike the others, without labels. Adds "Score" (0 to 1, higher is odder) and
        /// "PredictedLabel" (true for an odd row).
        /// </summary>
        /// <param name="featureColumn">The numbers to look at: a vector, or a column with one number per row.</param>
        /// <param name="options">The defaults are those of the paper and suit most tables.</param>
        public static ILearner IsolationForest(string featureColumn = "Features", IsolationForestOptions? options = null)
            => new IsolationForestLearner(featureColumn, options);
    }
}
