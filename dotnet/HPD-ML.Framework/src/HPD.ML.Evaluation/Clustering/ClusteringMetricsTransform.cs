namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Computes clustering metrics: NMI, Average Distance, Davies-Bouldin Index.
/// Expects columns with true labels, predicted labels, features, and score (distance array).
/// <para>
/// Rows of no cluster (noise, as DBSCAN finds) are not a cluster in the Davies-Bouldin index: it leaves them out. In
/// the mutual information they are a group like any other, so hiding rows in it does not make a result look better.
/// A model without a score, as DBSCAN, has no average distance, and that is NaN. So is its Davies-Bouldin index if there
/// are no features, or fewer than two clusters.
/// </para>
/// </summary>
public sealed class ClusteringMetricsTransform : ITransform
{
    private readonly string _labelColumn;
    private readonly string _predictedLabelColumn;
    private readonly string _scoreColumn;
    private readonly string _featuresColumn;
    private readonly int? _noiseLabel;

    /// <param name="labelColumn">True label.</param>
    /// <param name="predictedLabelColumn">The cluster of each row.</param>
    /// <param name="scoreColumn">The distances to the clusters. It may be missing.</param>
    /// <param name="featuresColumn">The features that were clustered. It may be missing.</param>
    /// <param name="noiseLabel">
    /// The number of the rows that are in no cluster. If null, the model has told it, as DBSCAN does (0), or there are
    /// none. Set it if the clusters come from a file.
    /// </param>
    public ClusteringMetricsTransform(
        string labelColumn = "Label",
        string predictedLabelColumn = "PredictedLabel",
        string scoreColumn = "Score",
        string featuresColumn = "Features",
        int? noiseLabel = null)
    {
        _labelColumn = labelColumn;
        _predictedLabelColumn = predictedLabelColumn;
        _scoreColumn = scoreColumn;
        _featuresColumn = featuresColumn;
        _noiseLabel = noiseLabel;
    }

    public TransformProperties Properties => new() { PreservesRowCount = false };

    private static readonly DataField[] Added =
    [
        new("NormalizedMutualInformation", DataType.Float64),
        new("AverageDistance", DataType.Float64),
        new("DaviesBouldinIndex", DataType.Float64)
    ];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => new(Added);

    public IDataHandle Apply(IDataHandle input)
    {
        var trueLabels = new List<int>();
        var predicted = new List<int>();
        var minDistances = new List<double>();
        var features = new List<float[]>();

        var columnsNeeded = new List<string> { _labelColumn, _predictedLabelColumn };
        // Score and features are optional for some use cases
        bool hasScore = input.Schema.Find(_scoreColumn) is not null;
        bool hasFeatures = input.Schema.Find(_featuresColumn) is not null;
        if (hasScore) columnsNeeded.Add(_scoreColumn);
        if (hasFeatures) columnsNeeded.Add(_featuresColumn);

        foreach (var batch in input.Batches(new() { Columns = [.. columnsNeeded.Distinct()] }))
            using (batch)
            {
                trueLabels.AddRange(MetricHelpers.ReadClasses(batch, _labelColumn));
                predicted.AddRange(MetricHelpers.ReadClasses(batch, _predictedLabelColumn));

                for (int row = 0; row < batch.Rows; row++)
                {
                    // Score is float[] of distances to each centroid; min = distance to assigned
                    if (hasScore && batch[_scoreColumn].GetValue(row) is float[] distances)
                        minDistances.Add(distances.Min());
                    if (hasFeatures && batch[_featuresColumn].GetValue(row) is float[] feature)
                        features.Add(feature);
                }
            }

        double nmi = ComputeNmi(trueLabels, predicted);
        double avgDist = minDistances.Count > 0 ? minDistances.Average() : hasScore ? 0 : double.NaN;

        int? noise = _noiseLabel ?? (input.Schema.Find(_predictedLabelColumn)!.Annotations
            .TryGetValue<int>(ColumnRoles.NoiseLabel, out int told) ? told : null);
        if (noise is not null && features.Count == predicted.Count)
        {
            features = [.. features.Where((_, i) => predicted[i] != noise)];
            predicted.RemoveAll(cluster => cluster == noise);
        }
        double dbi = ComputeDbi(predicted, features);
        // Zero would be the best possible result.
        if ((!hasScore || noise is not null) && (features.Count != predicted.Count || predicted.Distinct().Take(2).Count() < 2))
            dbi = double.NaN;

        return Table.From(
            ("NormalizedMutualInformation", new[] { nmi }),
            ("AverageDistance", new[] { avgDist }),
            ("DaviesBouldinIndex", new[] { dbi }));
    }

    internal static double ComputeNmi(List<int> trueLabels, List<int> predicted)
    {
        int n = trueLabels.Count;
        if (n == 0) return 0;

        var trueClasses = trueLabels.Distinct().ToList();
        var predClasses = predicted.Distinct().ToList();

        // Contingency counts
        var trueCounts = new Dictionary<int, int>();
        var predCounts = new Dictionary<int, int>();
        var joint = new Dictionary<(int, int), int>();

        for (int i = 0; i < n; i++)
        {
            trueCounts[trueLabels[i]] = trueCounts.GetValueOrDefault(trueLabels[i]) + 1;
            predCounts[predicted[i]] = predCounts.GetValueOrDefault(predicted[i]) + 1;
            var key = (trueLabels[i], predicted[i]);
            joint[key] = joint.GetValueOrDefault(key) + 1;
        }

        // Mutual information
        double mi = 0;
        foreach (var ((t, p), nij) in joint)
        {
            double pij = (double)nij / n;
            double pi = (double)trueCounts[t] / n;
            double pj = (double)predCounts[p] / n;
            mi += pij * Math.Log(pij / (pi * pj));
        }

        // Entropies
        double hTrue = 0, hPred = 0;
        foreach (var c in trueCounts.Values)
        {
            double p = (double)c / n;
            if (p > 0) hTrue -= p * Math.Log(p);
        }
        foreach (var c in predCounts.Values)
        {
            double p = (double)c / n;
            if (p > 0) hPred -= p * Math.Log(p);
        }

        double denom = (hTrue + hPred) / 2;
        return denom > 0 ? mi / denom : 0;
    }

    internal static double ComputeDbi(List<int> predicted, List<float[]> features)
    {
        if (features.Count == 0 || features.Count != predicted.Count)
            return 0;

        // There may be thousands of clusters, so the rows are not gone through for each.
        var membersOf = predicted.Zip(features).GroupBy(row => row.First, row => row.Second).ToDictionary(g => g.Key, g => g.ToList());
        var clusters = membersOf.Keys.Order().ToList();
        if (clusters.Count < 2) return 0;

        int dim = features[0].Length;

        // Compute centroids and average intra-cluster distances
        var centroids = new Dictionary<int, float[]>();
        var avgDistances = new Dictionary<int, double>();

        foreach (var c in clusters)
        {
            var members = membersOf[c];
            var centroid = new float[dim];
            foreach (var m in members)
                for (int d = 0; d < dim; d++)
                    centroid[d] += m[d];
            for (int d = 0; d < dim; d++)
                centroid[d] /= members.Count;

            centroids[c] = centroid;

            double avgDist = 0;
            foreach (var m in members)
            {
                double dist = 0;
                for (int d = 0; d < dim; d++)
                    dist += (m[d] - centroid[d]) * (m[d] - centroid[d]);
                avgDist += Math.Sqrt(dist);
            }
            avgDistances[c] = members.Count > 0 ? avgDist / members.Count : 0;
        }

        // DBI = (1/K) * sum_i max_{j≠i} (S_i + S_j) / d(c_i, c_j)
        double dbi = 0;
        foreach (var i in clusters)
        {
            double maxRatio = 0;
            foreach (var j in clusters)
            {
                if (i == j) continue;
                double interDist = 0;
                for (int d = 0; d < dim; d++)
                    interDist += (centroids[i][d] - centroids[j][d]) * (centroids[i][d] - centroids[j][d]);
                interDist = Math.Sqrt(interDist);

                if (interDist > 0)
                {
                    double ratio = (avgDistances[i] + avgDistances[j]) / interDist;
                    if (ratio > maxRatio) maxRatio = ratio;
                }
            }
            dbi += maxRatio;
        }

        return dbi / clusters.Count;
    }
}
