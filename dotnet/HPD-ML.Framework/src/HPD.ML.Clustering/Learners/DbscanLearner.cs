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

    /// <exception cref="MemoryBudgetException">
    /// The core points do not fit the memory budget, so there is no model. <see cref="Cluster"/> still gives the labels.
    /// </exception>
    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        using var found = Cluster(input.TrainData, ct);
        return found.Model;
    }

    /// <summary>
    /// The clusters of the training rows. Rows that do not fit in memory are split into boxes on disk, and the clusters
    /// are the same; about 5 bytes for each row stay in memory.
    /// </summary>
    public DbscanClustering Cluster(IDataHandle data, CancellationToken ct = default)
    {
        // Beside the numbers, the search tree and what is found about each row.
        using var read = TrainingRows<byte>.Read(data, _featureColumn, null, null, null, ct, bytesPerRow: 32);
        var found = read.Features is { } held
            ? Held(FeatureRows.Check(held, _featureColumn), data.Schema, ct)
            : Boxed(read, data.Schema, ct);
        Report("Clusters", found.ClusterCount);
        Report("NoiseRows", found.NoiseRowCount);
        _progress.OnCompleted();
        return found;
    }

    private DbscanClustering Held(FeatureRows rows, DataSchema schema, CancellationToken ct)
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

        if (cores.Length > 0 && cores.Length < rows.Count)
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
        var labels = new uint[rows.Count];
        uint count = 0;
        int noiseRows = 0;
        for (int row = 0; row < labels.Length; row++)
        {
            int cluster = found[row];
            if (cluster == noise)
                noiseRows++;
            else if (numbers[cluster] == 0)
                numbers[cluster] = ++count;
            labels[row] = cluster == noise ? 0 : numbers[cluster];
        }
        var parameters = new DbscanParameters(
            corePoints, Array.ConvertAll(cores, row => labels[row]), features, _radius, rows.Count, noiseRows,
            cores.Length is 0 ? null : tree)
        {
            Passes = 1
        };
        return new(() => labels, ModelOf(parameters, schema), null)
        {
            RowCount = rows.Count, CoreCount = cores.Length, ClusterCount = parameters.ClusterCount,
            NoiseRowCount = noiseRows, Passes = 1
        };
    }

    private DbscanClustering Boxed(TrainingRows<byte> read, DataSchema schema, CancellationToken ct)
    {
        int rows = read.Count, features = read.Width;
        if (features == 0)
            throw new InvalidOperationException(
                $"The vectors in column '{_featureColumn}' are empty. Clustering needs at least one number per row.");
        // Before anything is written, so that the errors are those of data that fits.
        foreach (var block in read.InOrder())
        {
            int bad = block.Values.IndexOfAnyExceptInRange(float.MinValue, float.MaxValue);
            if (bad >= 0)
                FeatureRows.Check(
                    new(block.Values.Slice(bad / features * features, features).ToArray(), 1, features), _featureColumn,
                    block.First + bad / features);
        }

        var pool = BatchPool.Shared;
        using var perRow = pool.Reserve();
        if (!perRow.TryGrow(rows * (long)(sizeof(int) + sizeof(bool))))
            throw new MemoryBudgetException(
                $"DBSCAN keeps 5 bytes in memory for each of {rows:N0} rows, which does not fit the memory budget of " +
                $"{pool.Budget:N0} bytes. Raise BatchPool.Shared.Budget.");

        int[] clusters;
        bool[] cores;
        int passes;
        using (var boxes = Boxes.Build(read, pool, ct))
        {
            // The first pass, and those that made the boxes.
            passes = 1 + boxes.Passes;
            int step = 0;
            (clusters, cores) = BoxedDbscan.Run(
                boxes, rows, _options.MinimumNeighbors, DistanceLimit.Radius(_radius, features),
                done => Report("RowsSearched", done, step++), ct);
        }

        // Numbered in the order of the rows. In place: a cluster that has a number holds it at its first core point, as
        // -number - 1, and each row that is done holds it the same way. Noise is -1.
        int count = 0, noiseRows = 0, coreCount = 0;
        for (int row = 0; row < rows; row++)
        {
            if (cores[row])
                coreCount++;
            int at = clusters[row];
            if (at < 0)
            {
                if (at == -1)
                    noiseRows++;
                continue;
            }
            if (clusters[at] >= 0)
                clusters[at] = -(++count) - 1;
            clusters[row] = clusters[at];
        }
        var labels = (uint[])(object)clusters;
        for (int row = 0; row < rows; row++)
            labels[row] = (uint)(-clusters[row] - 1);

        // A model keeps the core points and a tree over them, as ordinary memory.
        long bytes = coreCount * (2L * features * sizeof(float) + 16);
        IModel? model = null;
        string? noModel = null;
        using var room = pool.Reserve();
        if (bytes <= (PassLimits.Current.WorkBytes ?? pool.Budget / 4) && (long)coreCount * features <= Array.MaxLength / 2
            && room.TryGrow(bytes))
        {
            var points = new float[coreCount * features];
            var of = new uint[coreCount];
            int next = 0;
            foreach (var block in read.InOrder())
                for (int i = 0; i < block.Count; i++)
                    if (cores[block.First + i])
                    {
                        block[i].CopyTo(points.AsSpan(next * features));
                        of[next++] = labels[block.First + i];
                    }
            passes++;
            var parameters = new DbscanParameters(points, of, features, _radius, rows, noiseRows, null) { Passes = passes };
            model = ModelOf(parameters, schema);
        }
        else
        {
            noModel =
                $"A DBSCAN model keeps its {coreCount:N0} core points of {features} values in memory, and they do not fit " +
                $"the memory budget of {pool.Budget:N0} bytes. The labels of the training rows are there all the same: " +
                "DbscanLearner.Cluster gives them. For a model, raise BatchPool.Shared.Budget.";
        }

        var found = new DbscanClustering(() => throw new InvalidOperationException(), model, noModel)
        {
            RowCount = rows, CoreCount = coreCount, ClusterCount = count, NoiseRowCount = noiseRows, Passes = passes
        };
        found.Write(labels);
        return found;
    }

    private Model ModelOf(DbscanParameters parameters, DataSchema schema)
        => new(new DbscanScoringTransform(parameters, _featureColumn), parameters, schema);

    private void Report(string name, int value, int? step = null)
        => _progress.OnNext(new ProgressEvent { Epoch = step, MetricName = name, MetricValue = value });
}
