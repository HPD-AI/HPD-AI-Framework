namespace HPD.ML.AnomalyDetection;

using HPD.ML.Abstractions;

/// <summary>What an isolation forest learned: its trees, and above which score a row is odd.</summary>
public sealed class IsolationForestParameters : ILearnedParameters
{
    private readonly FlatIsolationTrees _flat;
    private readonly double _scale;

    /// <param name="trees">The trees.</param>
    /// <param name="featureCount">The numbers in a row.</param>
    /// <param name="rowsPerTree">The training rows that each tree was grown on.</param>
    /// <param name="threshold">A row is odd if its score is above this.</param>
    public IsolationForestParameters(IReadOnlyList<IsolationTree> trees, int featureCount, int rowsPerTree, double threshold)
    {
        if (trees.Count == 0)
            throw new ArgumentException("A forest needs at least one tree.", nameof(trees));
        if (trees.FirstOrDefault(t => t.RowCounts[0] != rowsPerTree) is { } other)
            throw new ArgumentException($"A tree was grown on {other.RowCounts[0]} rows, but the forest has {rowsPerTree} per tree.", nameof(trees));
        if (double.IsNaN(threshold))
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "The threshold must be a number.");

        _flat = new FlatIsolationTrees(trees);
        if (featureCount < _flat.FeaturesUsed)
            throw new ArgumentOutOfRangeException(nameof(featureCount), featureCount, $"The trees split {_flat.FeaturesUsed} features.");
        (Trees, FeatureCount, RowsPerTree, Threshold) = ([.. trees], featureCount, rowsPerTree, threshold);

        // The average path is never above 0 for one row. No row can be told from it, so the score is 0.5, as it
        // also is if all rows are equal.
        double average = IsolationTree.AveragePathLength(rowsPerTree);
        _scale = average > 0 ? -1 / (average * trees.Count) : 0;
    }

    public IReadOnlyList<IsolationTree> Trees { get; }

    /// <summary>The numbers in a row.</summary>
    public int FeatureCount { get; }

    /// <summary>The training rows that each tree was grown on.</summary>
    public int RowsPerTree { get; }

    /// <summary>A row is odd if its score is above this.</summary>
    public double Threshold { get; }

    /// <summary>The rows that the forest was fitted on; 0 in a model that was loaded, as it is not saved.</summary>
    public long Rows { get; init; }

    /// <summary>
    /// How many times they were gone through: once for the trees, and more for the threshold of an
    /// <see cref="IsolationForestOptions.ExpectedShare"/>.
    /// </summary>
    public int Passes { get; init; }

    /// <summary>
    /// How odd a row is, from 0 to 1. A row that takes as many splits as is usual gets 0.5. The features must be
    /// <see cref="FeatureCount"/> numbers. A NaN counts as a very small one, and <see cref="IsolationForestScoringTransform"/>
    /// refuses it.
    /// </summary>
    public float Score(ReadOnlySpan<float> features)
    {
        if (features.Length != FeatureCount)
            throw new ArgumentException($"The isolation forest was trained on {FeatureCount} features, not {features.Length}.", nameof(features));
        return _scale == 0 ? 0.5f : (float)double.Exp2(_flat.TotalPathLength(features) * _scale);
    }
}
