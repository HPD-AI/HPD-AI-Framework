namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;

/// <summary>What DBSCAN learned: the rows in dense places, and which cluster each of them is in.</summary>
public sealed class DbscanParameters : ILearnedParameters
{
    private readonly float[] _corePoints;
    private readonly uint[] _coreClusters;
    private readonly PointTree? _tree;
    private readonly DistanceLimit _limit;

    /// <param name="corePoints">The core points, one after another, <paramref name="featureCount"/> numbers each.</param>
    /// <param name="coreClusters">The cluster of each core point. Clusters count from 1.</param>
    /// <param name="featureCount">The numbers in a row.</param>
    /// <param name="radius">How far a row may be from a core point to belong to its cluster.</param>
    /// <param name="trainingRowCount">The rows that the model was fitted on.</param>
    /// <param name="noiseRowCount">How many of them belong to no cluster.</param>
    public DbscanParameters(
        ReadOnlySpan<float> corePoints, ReadOnlySpan<uint> coreClusters, int featureCount, double radius, int trainingRowCount, int noiseRowCount)
        : this(corePoints.ToArray(), coreClusters.ToArray(), featureCount, radius, trainingRowCount, noiseRowCount, null) { }

    internal DbscanParameters(
        float[] corePoints, uint[] coreClusters, int featureCount, double radius, int trainingRowCount, int noiseRowCount, PointTree? tree)
    {
        if (featureCount < 1 || (long)coreClusters.Length * featureCount != corePoints.Length)
            throw new ArgumentException($"{coreClusters.Length} core points of {featureCount} features do not fit {corePoints.Length} numbers.", nameof(corePoints));
        if (Array.Exists(corePoints, v => !float.IsFinite(v)))
            throw new ArgumentException("A core point has a number that is missing or infinite.", nameof(corePoints));
        if (!(radius > 0 && double.IsFinite(radius)))
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "The radius must be a number above 0.");
        if (noiseRowCount < 0 || trainingRowCount < (long)coreClusters.Length + noiseRowCount)
            throw new ArgumentOutOfRangeException(nameof(noiseRowCount), noiseRowCount,
                $"{coreClusters.Length} core points and this many noise rows cannot be among {trainingRowCount} training rows.");

        uint greatest = coreClusters.DefaultIfEmpty(0u).Max();
        if (greatest > coreClusters.Length || coreClusters.Distinct().Count() != greatest || coreClusters.Contains(0u))
            throw new ArgumentException("The clusters must be numbered 1, 2, 3 and so on, and each must have a core point.", nameof(coreClusters));

        (_corePoints, _coreClusters, FeatureCount, Radius, TrainingRowCount, NoiseRowCount, ClusterCount)
            = (corePoints, coreClusters, featureCount, radius, trainingRowCount, noiseRowCount, (int)greatest);
        _limit = DistanceLimit.Radius(radius, featureCount);
        _tree = coreClusters.Length == 0 ? null : tree ?? new PointTree(new FeatureRows(corePoints, featureCount));
    }

    /// <summary>How many clusters there are. 0 if all training rows are noise: then try a greater radius.</summary>
    public int ClusterCount { get; }

    /// <summary>The training rows that belong to no cluster. If they are too many, try a greater radius.</summary>
    public int NoiseRowCount { get; }

    /// <summary>The rows that the model was fitted on.</summary>
    public int TrainingRowCount { get; }

    /// <summary>
    /// How many times the training data was read: more than once where it did not fit in memory. 0 in a model that was
    /// loaded, as it is not saved.
    /// </summary>
    public int Passes { get; init; }

    /// <summary>The numbers in a row.</summary>
    public int FeatureCount { get; }

    /// <summary>How far a row may be from a core point to belong to its cluster.</summary>
    public double Radius { get; }

    /// <summary>The training rows with enough neighbours, one after another, <see cref="FeatureCount"/> numbers each.</summary>
    public ReadOnlySpan<float> CorePoints => _corePoints;

    /// <summary>The cluster of each core point, from 1.</summary>
    public ReadOnlySpan<uint> CoreClusters => _coreClusters;

    /// <summary>
    /// The cluster of the nearest core point that is at most <see cref="Radius"/> away, or 0 (noise) if there is none.
    /// If two clusters are equally near, it is the one whose core point has the lower first feature, or the lower
    /// second one if the first are equal, and so on.
    /// </summary>
    public uint ClusterOf(ReadOnlySpan<float> features)
    {
        if (features.Length != FeatureCount)
            throw new ArgumentException($"The clusters were found with {FeatureCount} features, not {features.Length}.", nameof(features));
        int nearest = _tree?.Nearest(features, _limit) ?? -1;
        return nearest < 0 ? 0 : _coreClusters[_tree!.RowAt(nearest)];
    }
}
