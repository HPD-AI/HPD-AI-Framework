namespace HPD.ML.LightGBM;

/// <summary>
/// Collection of regression trees with a bias term.
/// Prediction = bias + Σ tree[i].Predict(features).
/// A random forest averages its trees instead of adding them.
/// For multiclass, trees are interleaved by class.
/// </summary>
public sealed class TreeEnsemble
{
    // Made when it is needed, because a model may also be loaded only to look at it.
    private readonly Lazy<FlatTrees> _flat;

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
        _flat = new(() => new FlatTrees(Trees));
    }

    /// <summary>
    /// Score a single sample. Returns raw score (regression/ranking),
    /// logit (binary), or per-class raw scores (multiclass).
    /// </summary>
    public double[] Score(ReadOnlySpan<float> features)
    {
        // Trees are interleaved: [class0_tree0, class1_tree0, ..., class0_tree1, ...]
        var scores = new double[Math.Max(NumberOfClasses, 1)];
        _flat.Value.AddTo(scores, features);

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
