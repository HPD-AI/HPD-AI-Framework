namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Initialization strategy for K-Means.</summary>
public enum KMeansInitialization
{
    /// <summary>K-Means++ (sequential D² sampling).</summary>
    KMeansPlusPlus,
    /// <summary>K-Means|| (parallel oversampling). Default.</summary>
    KMeansParallel,
    /// <summary>Uniform random sampling.</summary>
    Random
}

/// <summary>Options for KMeansLearner.</summary>
public sealed record KMeansOptions
{
    public int NumberOfClusters { get; init; } = 5;
    public int MaxIterations { get; init; } = 1000;
    public float ConvergenceTolerance { get; init; } = 1e-7f;
    public KMeansInitialization Initialization { get; init; } = KMeansInitialization.KMeansParallel;
    public int? Seed { get; init; }
}

/// <summary>
/// Batch K-Means clustering via Lloyd's algorithm.
/// </summary>
public sealed class KMeansLearner : ILearner, IRequiresColumns
{
    private readonly string _featureColumn;
    private readonly KMeansOptions _options;
    private readonly ProgressSubject _progress = new();

    public KMeansLearner(string featureColumn = "Features", KMeansOptions? options = null)
    {
        _featureColumn = featureColumn;
        _options = options ?? new KMeansOptions();
    }

    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new ClusteringScoringTransform(
                new ClusteringModelParameters(_options.NumberOfClusters, 1, new float[_options.NumberOfClusters]),
                _featureColumn)
            .GetOutputSchema(inputSchema);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        var rng = SeededRandom.Create(_options.Seed);
        // For each row, its distance while the first centroids are chosen, and then its cluster.
        using var data = TrainingRows<byte>.Read(
            input.TrainData, _featureColumn, null, null, null, ct, bytesPerRow: 3 * sizeof(int));
        int n = data.Count, dim = data.Width;
        int k = _options.NumberOfClusters;

        if (n < k)
            throw new ArgumentException($"Need at least {k} data points for {k} clusters, got {n}.");

        // Initialize centroids
        float[] centroids = _options.Initialization switch
        {
            KMeansInitialization.KMeansPlusPlus => KMeansPlusPlusInit.Initialize(data, k, rng, ct),
            KMeansInitialization.Random => RandomInit.Initialize(data, k, rng),
            _ => KMeansParallelInit.Initialize(data, k, rng, ct)
        };

        // Lloyd's iterations
        var assignments = new int[n];
        float prevAvgDist = float.MaxValue;

        for (int iter = 0; iter < _options.MaxIterations; iter++)
        {
            // Assignment step, which gathers what the update step needs
            float totalDist = 0;
            int changed = 0;
            var sums = new float[k * dim];
            var counts = new int[k];

            foreach (var block in data.InOrder())
                for (int r = 0; r < block.Count; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    int i = block.First + r;
                    int bestK = 0;
                    float bestDist = float.MaxValue;
                    var point = block[r];
                    for (int c = 0; c < k; c++)
                    {
                        float dist = DistanceHelper.DistanceSquared(point, centroids, c * dim, dim);
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            bestK = c;
                        }
                    }

                    if (assignments[i] != bestK) changed++;
                    assignments[i] = bestK;
                    totalDist += bestDist;

                    counts[bestK]++;
                    int offset = bestK * dim;
                    for (int d = 0; d < dim; d++)
                        sums[offset + d] += point[d];
                }

            float avgDist = totalDist / n;

            _progress.OnNext(new ProgressEvent
            {
                Epoch = iter,
                MetricValue = avgDist,
                MetricName = "AverageDistance"
            });

            // Convergence check
            if (changed == 0)
                break;
            if (Math.Abs(prevAvgDist - avgDist) < _options.ConvergenceTolerance * Math.Abs(prevAvgDist))
                break;

            prevAvgDist = avgDist;

            // Update step
            for (int c = 0; c < k; c++)
            {
                if (counts[c] == 0) continue; // Keep previous centroid for empty clusters
                int offset = c * dim;
                for (int d = 0; d < dim; d++)
                    centroids[offset + d] = sums[offset + d] / counts[c];
            }
        }

        var parameters = new ClusteringModelParameters(k, dim, centroids);
        var transform = new ClusteringScoringTransform(parameters, _featureColumn);

        _progress.OnCompleted();
        return new Model(transform, parameters, input.TrainData.Schema);
    }
}
