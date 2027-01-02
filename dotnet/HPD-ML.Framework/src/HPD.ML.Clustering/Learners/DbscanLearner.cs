namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Options for <see cref="DbscanLearner"/>.</summary>
public sealed record DbscanOptions
{
    /// <summary>
    /// How many rows must be within the radius of a row to make its place dense. The row itself counts too, as in
    /// scikit-learn's min_samples. A higher number finds fewer clusters and more noise.
    /// </summary>
    public int MinimumNeighbors { get; init; } = 5;
}

/// <summary>
/// DBSCAN (Ester, Kriegel, Sander and Xu, 1996). A row with enough neighbours within the radius is a core point. Core
/// points within the radius of each other are in the same cluster. Every other row belongs to the cluster of the nearest
/// core point within the radius, or is noise if there is none.
/// </summary>
public sealed class DbscanLearner : ILearner, IRequiresColumns
{
    private readonly double _radius;
    private readonly string _featureColumn;
    private readonly DbscanOptions _options;
    private readonly ProgressSubject _progress = new();

    public DbscanLearner(double radius, string featureColumn = "Features", DbscanOptions? options = null)
    {
        (_radius, _featureColumn, _options) = (radius, featureColumn, options ?? new DbscanOptions());
        if (!(radius > 0 && double.IsFinite(radius)))
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "The radius must be a number above 0: the distance up to which two rows are neighbours.");
        if (_options.MinimumNeighbors < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.MinimumNeighbors,
                $"{nameof(_options.MinimumNeighbors)} must be at least 1, because the row itself counts too. 5 is usual.");
    }

    /// <summary>
    /// First "RowsSearched", ten times. Then once each "Clusters" (0 if all rows are noise) and "NoiseRows".
    /// </summary>
    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => DbscanScoringTransform.OutputSchema(inputSchema);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        // Beside the numbers, the search tree and what is found about each row.
        using var read = TrainingRows<byte>.Read(
            input.TrainData, _featureColumn, null, null, null, ct, bytesPerRow: 32);
        var rows = FeatureRows.Check(read.All("DBSCAN"), _featureColumn);
        var parameters = Cluster(rows, ct);
        Report("Clusters", parameters.ClusterCount);
        Report("NoiseRows", parameters.NoiseRowCount);
        _progress.OnCompleted();
        return new Model(new DbscanScoringTransform(parameters, _featureColumn), parameters, input.TrainData.Schema);
    }

    private DbscanParameters Cluster(FeatureRows rows, CancellationToken ct)
    {
        int features = rows.FeatureCount;
        var limit = DistanceLimit.Radius(_radius, features);
        var tree = new PointTree(rows, ct);
        var clusters = new DensityClusters(tree, features, limit, ct);
        int step = 0;
        clusters.FindCores(_options.MinimumNeighbors, done => Report("RowsSearched", done, step++));
        clusters.Connect();

        // From here on in the order of the data. A cluster is known by one of its positions in the tree, noise by -1.
        const int noise = -1;
        var found = new int[rows.Count];
        Array.Fill(found, noise);
        for (int position = 0; position < rows.Count; position++)
            if (clusters.IsCore(position))
                found[tree.RowAt(position)] = clusters.First(position);
        int[] cores = [.. Enumerable.Range(0, rows.Count).Where(row => found[row] != noise)];
        var corePoints = new float[(long)cores.Length * features];
        for (int i = 0; i < cores.Length; i++)
            rows[cores[i]].CopyTo(corePoints.AsSpan(i * features));

        if (cores.Length == 0)
            return new DbscanParameters(corePoints, [], features, _radius, rows.Count, rows.Count, null);
        if (cores.Length < rows.Count)
        {
            tree = new PointTree(new FeatureRows(corePoints, features), ct);
            int[] others = [.. Enumerable.Range(0, rows.Count).Where(row => found[row] == noise)];
            Parallel.ForEach(others, new ParallelOptions { CancellationToken = ct }, row =>
            {
                int nearest = tree.Nearest(rows[row], limit);
                if (nearest >= 0)
                    found[row] = found[cores[tree.RowAt(nearest)]];
            });
        }

        var numbers = new uint[rows.Count];
        uint count = 0;
        int noiseRows = 0;
        foreach (int cluster in found)
        {
            if (cluster == noise)
                noiseRows++;
            else if (numbers[cluster] == 0)
                numbers[cluster] = ++count;
        }
        return new DbscanParameters(
            corePoints, Array.ConvertAll(cores, row => numbers[found[row]]), features, _radius, rows.Count, noiseRows, tree);
    }

    private void Report(string name, int value, int? step = null)
        => _progress.OnNext(new ProgressEvent { Epoch = step, MetricName = name, MetricValue = value });
}
