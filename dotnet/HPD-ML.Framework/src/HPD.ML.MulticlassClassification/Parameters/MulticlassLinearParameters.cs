namespace HPD.ML.MulticlassClassification;

using HPD.ML.BinaryClassification;

/// <summary>A weight for each feature and class, and a bias for each class.</summary>
public sealed class MulticlassLinearParameters : ClassParameters
{
    private readonly double[] _weights;
    private readonly double[] _biases;

    /// <param name="weights">The weights of class 0, then those of class 1, and so on.</param>
    /// <param name="biases">One for each class. Negative infinity means that the class had no rows.</param>
    public MulticlassLinearParameters(ReadOnlySpan<double> weights, ReadOnlySpan<double> biases)
    {
        if (biases.Length < 2 || weights.Length == 0 || weights.Length % biases.Length != 0)
            throw new ArgumentException($"{weights.Length} weights and {biases.Length} biases do not fit together.");
        _weights = weights.ToArray();
        _biases = biases.ToArray();
        FeatureCount = weights.Length / biases.Length;
    }

    public override int ClassCount => _biases.Length;
    public override int FeatureCount { get; }

    /// <summary>The weights of class 0, then those of class 1, and so on.</summary>
    public IReadOnlyList<double> Weights => _weights;

    /// <summary>One for each class. Negative infinity means that the class had no rows.</summary>
    public IReadOnlyList<double> Biases => _biases;

    /// <summary>One weight for each feature. If it is above 0, a larger value speaks for this class.</summary>
    public ReadOnlySpan<double> WeightsOf(int classNumber) => Of(_weights, classNumber);

    internal override void Score(ReadOnlySpan<double> features, Span<double> scores)
    {
        for (int c = 0; c < scores.Length; c++)
            scores[c] = LinearLoss.Dot(_weights.AsSpan(c * FeatureCount, FeatureCount), features) + _biases[c];
    }
}
