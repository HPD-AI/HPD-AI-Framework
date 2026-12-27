namespace HPD.ML.LightGBM;

/// <summary>
/// Where a numerical split sends missing values. NaN is always missing or compared as 0;
/// it never takes part in the comparison with the threshold.
/// </summary>
public enum MissingValueRoute
{
    /// <summary>Nothing is missing. NaN is compared as 0.</summary>
    NaNAsZero,
    NaNLeft,
    NaNRight,
    /// <summary>Zero counts as missing too.</summary>
    ZeroAndNaNLeft,
    ZeroAndNaNRight
}

/// <summary>
/// A single decision tree. Immutable after construction.
/// Nodes are stored in arrays for cache-friendly traversal.
/// </summary>
public sealed class RegressionTree
{
    /// <summary>Number of leaves (= internal nodes + 1).</summary>
    public int NumLeaves { get; }

    // ── Internal node arrays (length = NumLeaves - 1) ──

    /// <summary>Feature index to split on at each internal node.</summary>
    public int[] SplitFeatures { get; }

    /// <summary>Threshold for numerical splits.</summary>
    public double[] Thresholds { get; }

    /// <summary>Left child index. Negative = ~leafIndex.</summary>
    public int[] LeftChild { get; }

    /// <summary>Right child index. Negative = ~leafIndex.</summary>
    public int[] RightChild { get; }

    /// <summary>Whether each split is categorical (bitset membership test).</summary>
    public bool[] IsCategoricalSplit { get; }

    /// <summary>Category membership bitsets for categorical splits. Null for numerical splits.</summary>
    public HashSet<int>?[] CategoricalValues { get; }

    /// <summary>Where each numerical split sends missing values. Not used by categorical splits, which send NaN right.</summary>
    public MissingValueRoute[] MissingValues { get; }

    // ── Leaf arrays (length = NumLeaves) ──

    /// <summary>Predicted value at each leaf.</summary>
    public double[] LeafValues { get; }

    public RegressionTree(
        int numLeaves,
        int[] splitFeatures,
        double[] thresholds,
        int[] leftChild,
        int[] rightChild,
        bool[] isCategoricalSplit,
        HashSet<int>?[] categoricalValues,
        MissingValueRoute[] missingValues,
        double[] leafValues)
    {
        NumLeaves = numLeaves;
        SplitFeatures = splitFeatures;
        Thresholds = thresholds;
        LeftChild = leftChild;
        RightChild = rightChild;
        IsCategoricalSplit = isCategoricalSplit;
        CategoricalValues = categoricalValues;
        MissingValues = missingValues;
        LeafValues = leafValues;
    }

    /// <summary>
    /// Traverse the tree and return the leaf value for the given features.
    /// </summary>
    public double Predict(ReadOnlySpan<float> features)
    {
        if (NumLeaves == 1)
            return LeafValues[0];

        int node = 0;
        while (node >= 0)
        {
            int featureIdx = SplitFeatures[node];
            float featureVal = featureIdx < features.Length ? features[featureIdx] : 0f;

            bool goLeft;
            if (IsCategoricalSplit[node])
                goLeft = !float.IsNaN(featureVal) && CategoricalValues[node]!.Contains((int)featureVal);
            else
                goLeft = GoesLeft(featureVal, Thresholds[node], MissingValues[node]);

            node = goLeft ? LeftChild[node] : RightChild[node];
        }

        return LeafValues[~node];
    }

    private static bool GoesLeft(float value, double threshold, MissingValueRoute missing)
    {
        bool isNaN = float.IsNaN(value);
        // LightGBM treats values this close to 0 as 0, and has thresholds just beside it.
        bool isZeroOrNaN = !(MathF.Abs(value) > 1e-35f);
        return missing switch
        {
            MissingValueRoute.NaNLeft when isNaN => true,
            MissingValueRoute.NaNRight when isNaN => false,
            MissingValueRoute.ZeroAndNaNLeft when isZeroOrNaN => true,
            MissingValueRoute.ZeroAndNaNRight when isZeroOrNaN => false,
            _ => (isZeroOrNaN ? 0 : value) <= threshold
        };
    }
}
