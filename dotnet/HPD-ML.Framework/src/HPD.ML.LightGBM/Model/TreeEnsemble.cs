namespace HPD.ML.LightGBM;

/// <summary>
/// Collection of regression trees with a bias term.
/// Prediction = bias + Σ tree[i].Predict(features).
/// A random forest averages its trees instead of adding them.
/// For multiclass, trees are interleaved by class.
/// </summary>
public sealed class TreeEnsemble
{
    public IReadOnlyList<RegressionTree> Trees { get; }
    public double Bias { get; }
    public int NumberOfClasses { get; }
    public bool AveragesTrees { get; }

    public TreeEnsemble(IReadOnlyList<RegressionTree> trees, double bias, int numberOfClasses = 1, bool averagesTrees = false)
    {
        Trees = trees;
        Bias = bias;
        NumberOfClasses = numberOfClasses;
        AveragesTrees = averagesTrees;
    }

    /// <summary>
    /// Score a single sample. Returns raw score (regression/ranking),
    /// logit (binary), or per-class raw scores (multiclass).
    /// </summary>
    public double[] Score(ReadOnlySpan<float> features)
    {
        // Trees are interleaved: [class0_tree0, class1_tree0, ..., class0_tree1, ...]
        var scores = new double[Math.Max(NumberOfClasses, 1)];
        for (int i = 0; i < Trees.Count; i++)
            scores[i % scores.Length] += Trees[i].Predict(features);

        int iterations = Trees.Count / scores.Length;
        for (int c = 0; c < scores.Length; c++)
        {
            if (AveragesTrees && iterations > 0)
                scores[c] /= iterations;
            scores[c] += Bias;
        }
        return scores;
    }
}
