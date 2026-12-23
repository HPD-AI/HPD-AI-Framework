namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>Neural networks as a step of a pipeline.</summary>
public static class NetworkExtensions
{
    extension(ILearner)
    {
        /// <summary>
        /// Trains your own network. The label decides what it must give per row and what comes out: a bool gives
        /// Score, Probability and PredictedLabel; classes give Score (one per class) and PredictedLabel; any other
        /// number, or a <c>float[]</c>, gives Score.
        /// </summary>
        /// <remarks>
        /// All rows to learn from are kept in memory, and one processor core does the work. That suits tables, small
        /// images and short texts. Large images and language models take too long.
        /// </remarks>
        /// <param name="label">The column to learn.</param>
        /// <param name="network">
        /// Creates it: <c>() => new MyNetwork()</c>. Every fit needs a new one, because fits must not learn from each other.
        /// </param>
        /// <param name="classes">If the label is one of several classes, numbered from 0: how many there are.</param>
        /// <param name="options">How it is trained.</param>
        /// <param name="train">Your own training loop, in place of the ordinary one.</param>
        /// <param name="features">The columns that the network reads. "Features" if left out.</param>
        public static ILearner NeuralNetwork<T>(
            string label,
            Func<T> network,
            int? classes = null,
            NetworkOptions? options = null,
            Action<T, TrainingData>? train = null,
            params string[] features) where T : Module
            => new NeuralNetworkLearner(
                label,
                network,
                classes,
                options ?? new(),
                features.Length == 0 ? ["Features"] : features,
                train is null ? null : (created, data) => train((T)created, data));
    }
}
