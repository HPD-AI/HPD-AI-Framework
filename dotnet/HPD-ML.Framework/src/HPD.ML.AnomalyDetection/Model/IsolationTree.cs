namespace HPD.ML.AnomalyDetection;

/// <summary>
/// One tree. Node 0 is the root, and a node's right child follows its left one. All nodes keep the number of training
/// rows that reached them, so that a score can be traced back to the splits.
/// </summary>
public sealed class IsolationTree
{
    private readonly int[] _splitFeatures, _leftChildren, _rowCounts;
    private readonly float[] _thresholds;

    /// <param name="splitFeatures">For each node, the place in the feature vector that it looks at. 0 for a leaf.</param>
    /// <param name="thresholds">For each node, the greatest value that goes left. 0 for a leaf.</param>
    /// <param name="leftChildren">For each node, the place of its left child, which is after the node. 0 for a leaf.</param>
    /// <param name="rowCounts">For each node, the training rows that reached it.</param>
    public IsolationTree(
        ReadOnlySpan<int> splitFeatures, ReadOnlySpan<float> thresholds, ReadOnlySpan<int> leftChildren, ReadOnlySpan<int> rowCounts)
    {
        int nodes = rowCounts.Length;
        if (nodes == 0 || splitFeatures.Length != nodes || thresholds.Length != nodes || leftChildren.Length != nodes)
            throw new ArgumentException("A tree needs at least one node, and the same number of split features, thresholds, left children and row counts.");

        var depths = new int[nodes];
        for (int i = 0; i < nodes; i++)
        {
            int left = leftChildren[i];
            if (rowCounts[i] < 1)
                throw new ArgumentException($"Node {i} has {rowCounts[i]} rows, but every node was reached by at least one.");
            if (left == 0)
                continue;
            // Children after their parent also mean that a walk down the tree ends.
            if (left <= i || left >= nodes - 1)
                throw new ArgumentException($"Node {i} has its left child at {left}, but both children must be after it, and in the tree.");
            if ((long)rowCounts[left] + rowCounts[left + 1] != rowCounts[i])
                throw new ArgumentException($"The children of node {i} must share its {rowCounts[i]} rows.");
            if (splitFeatures[i] < 0 || !float.IsFinite(thresholds[i]))
                throw new ArgumentException($"Node {i} splits feature {splitFeatures[i]} at {thresholds[i]}, which is not possible.");
            depths[left] = depths[left + 1] = depths[i] + 1;
            Height = Math.Max(Height, depths[i] + 1);
        }
        (_splitFeatures, _thresholds, _leftChildren, _rowCounts, Depths)
            = (splitFeatures.ToArray(), thresholds.ToArray(), leftChildren.ToArray(), rowCounts.ToArray(), depths);
    }

    public ReadOnlySpan<int> SplitFeatures => _splitFeatures;
    public ReadOnlySpan<float> Thresholds => _thresholds;
    public ReadOnlySpan<int> LeftChildren => _leftChildren;
    public ReadOnlySpan<int> RowCounts => _rowCounts;

    /// <summary>The most splits that a row goes through.</summary>
    internal int Height { get; }

    /// <summary>For each node, the splits above it.</summary>
    internal int[] Depths { get; }

    /// <summary>
    /// The splits until a row that ends in this leaf is alone. Where the tree stopped with several rows, it adds what
    /// splitting them further takes on average.
    /// </summary>
    internal double PathLength(int leaf) => Depths[leaf] + AveragePathLength(_rowCounts[leaf]);

    /// <summary>
    /// c(n) of the paper, 2·H(n - 1) - 2·(n - 1)/n: the average number of random splits until one of n rows is alone.
    /// H is the harmonic number itself. Its usual estimate, ln(i) + 0.5772, gives 1.21 instead of 1.67 for three rows.
    /// </summary>
    internal static double AveragePathLength(int rows)
        => rows <= 1 ? 0 : 2 * Harmonic(rows - 1) - 2.0 * (rows - 1) / rows;

    private static double Harmonic(int n)
    {
        if (n > 100)
        {
            // The next term is 1/(252·n^6), which is less than a double can hold beside the logarithm.
            double square = (double)n * n;
            return Math.Log(n) + 0.57721566490153286 + 0.5 / n - 1 / (12 * square) + 1 / (120 * square * square);
        }
        double sum = 0;
        for (int i = n; i > 0; i--)
            sum += 1.0 / i;
        return sum;
    }
}
