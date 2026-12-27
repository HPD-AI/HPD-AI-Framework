namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;

public static class ClusteringExtensions
{
    extension(ILearner)
    {
        public static ILearner KMeans(
            string featureColumn = "Features",
            KMeansOptions? options = null)
            => new KMeansLearner(featureColumn, options);

        public static ILearner MiniBatchKMeans(
            string featureColumn = "Features",
            MiniBatchKMeansOptions? options = null)
            => new MiniBatchKMeansLearner(featureColumn, options);

        /// <summary>
        /// Finds places with many rows, however many there are and whatever their shape, and rows that are in none.
        /// Adds "PredictedLabel": the cluster, from 1, or 0 for noise.
        /// </summary>
        /// <param name="radius">
        /// Two rows are neighbours if they are at most this far apart. It has no default, because the right value
        /// depends on the data. <c>NeighborDistances</c> helps to find it.
        /// </param>
        /// <param name="featureColumn">The numbers to look at: a vector, or a column with one number per row.</param>
        /// <param name="options">How many neighbours make a place dense.</param>
        public static ILearner Dbscan(
            double radius,
            string featureColumn = "Features",
            DbscanOptions? options = null)
            => new DbscanLearner(radius, featureColumn, options);
    }

    extension(IDataHandle data)
    {
        /// <summary>
        /// Helps to choose the radius for <c>ILearner.Dbscan</c>: for each row, the distance to its nearest rows, up to
        /// the given number of them, the row itself included. The distances are sorted, so with the one at 90% of the
        /// way as the radius, at least 90% of the rows are in a dense place.
        /// </summary>
        /// <param name="featureColumn">The features, prepared as for the learner.</param>
        /// <param name="minimumNeighbors">As in <see cref="DbscanOptions"/>.</param>
        public double[] NeighborDistances(string featureColumn = "Features", int minimumNeighbors = 5)
            => NeighborSearch.Distances(data, featureColumn, minimumNeighbors);
    }
}
