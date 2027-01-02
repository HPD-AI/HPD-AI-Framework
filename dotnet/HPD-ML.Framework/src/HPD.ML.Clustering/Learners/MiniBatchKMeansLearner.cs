namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Options for MiniBatchKMeansLearner.</summary>
public sealed record MiniBatchKMeansOptions
{
    public int NumberOfClusters { get; init; } = 5;
    public int MaxIterations { get; init; } = 100;
    public int BatchSize { get; init; } = 1000;
    public float ConvergenceTolerance { get; init; } = 1e-4f;
    public KMeansInitialization Initialization { get; init; } = KMeansInitialization.KMeansParallel;
    public int? Seed { get; init; }
}

/// <summary>
/// Mini-Batch K-Means (Sculley, 2010).
/// Samples a mini-batch per iteration instead of full dataset passes.
/// </summary>
public sealed class MiniBatchKMeansLearner : ILearner, IRequiresColumns
{
    private const long MostGathered = 64 << 20; // bytes

    private readonly string _featureColumn;
    private readonly MiniBatchKMeansOptions _options;
    private readonly ProgressSubject _progress = new();

    public MiniBatchKMeansLearner(string featureColumn = "Features", MiniBatchKMeansOptions? options = null)
    {
        _featureColumn = featureColumn;
        _options = options ?? new MiniBatchKMeansOptions();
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
        using var data = TrainingRows<byte>.Read(
            input.TrainData, _featureColumn, null, null, null, ct, bytesPerRow: 2 * sizeof(int));
        int n = data.Count, dim = data.Width;
        int k = _options.NumberOfClusters;
        int batchSize = Math.Min(_options.BatchSize, n);

        if (n < k)
            throw new ArgumentException($"Need at least {k} data points for {k} clusters, got {n}.");

        // Initialize centroids
        float[] centroids = _options.Initialization switch
        {
            KMeansInitialization.KMeansPlusPlus => KMeansPlusPlusInit.Initialize(data, k, rng, ct),
            KMeansInitialization.Random => RandomInit.Initialize(data, k, rng),
            _ => KMeansParallelInit.Initialize(data, k, rng, ct)
        };

        var centroidCounts = new long[k];
        float prevAvgDist = float.MaxValue;

        // Rows that are not held are gathered for many mini-batches in one pass.
        int together = data.Features is not null ? 1
            : (int)Math.Clamp(MostGathered / Math.Max((long)batchSize * dim * sizeof(float), 1), 1, _options.MaxIterations);
        float[] drawn = [];

        for (int iter = 0; iter < _options.MaxIterations; iter++)
        {
            // Sample mini-batches
            if (iter % together == 0)
            {
                var places = new int[batchSize * Math.Min(together, _options.MaxIterations - iter)];
                for (int i = 0; i < places.Length; i++)
                    places[i] = rng.Next(n);
                drawn = data.Gather(places);
            }
            var batch = drawn.AsMemory(iter % together * batchSize * dim, batchSize * dim);

            // Assign batch points
            var batchAssignments = new int[batchSize];
            float totalDist = 0;

            for (int b = 0; b < batchSize; b++)
            {
                ct.ThrowIfCancellationRequested();
                int bestK = 0;
                float bestDist = float.MaxValue;
                var point = batch.Span.Slice(b * dim, dim);
                for (int c = 0; c < k; c++)
                {
                    float dist = DistanceHelper.DistanceSquared(point, centroids, c * dim, dim);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestK = c;
                    }
                }
                batchAssignments[b] = bestK;
                totalDist += bestDist;
            }

            float avgDist = totalDist / batchSize;

            _progress.OnNext(new ProgressEvent
            {
                Epoch = iter,
                MetricValue = avgDist,
                MetricName = "AverageDistance"
            });

            // Update centroids with per-sample learning rate
            for (int b = 0; b < batchSize; b++)
            {
                int c = batchAssignments[b];
                centroidCounts[c]++;

                float eta = 1.0f / centroidCounts[c];
                int offset = c * dim;
                var point = batch.Span.Slice(b * dim, dim);
                for (int d = 0; d < dim; d++)
                    centroids[offset + d] = (1 - eta) * centroids[offset + d] + eta * point[d];
            }

            // Convergence check
            if (Math.Abs(prevAvgDist - avgDist) < _options.ConvergenceTolerance * Math.Abs(prevAvgDist))
                break;
            prevAvgDist = avgDist;
        }

        var parameters = new ClusteringModelParameters(k, dim, centroids);
        var transform = new ClusteringScoringTransform(parameters, _featureColumn);

        _progress.OnCompleted();
        return new Model(transform, parameters, input.TrainData.Schema);
    }
}
