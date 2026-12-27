namespace HPD.ML.MulticlassClassification;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>How common each class is, and the mean and variance of each feature in it.</summary>
public sealed class NaiveBayesParameters : ClassParameters
{
    private readonly double[] _means;
    private readonly double[] _variances;
    private readonly double[] _classProbabilities;

    // Worked out once, so that a row needs no logarithm and no division.
    private readonly double[] _halfInverses;
    private readonly double[] _constants;

    /// <param name="means">The means in class 0, then those in class 1, and so on.</param>
    /// <param name="variances">In the same order. All are above 0.</param>
    /// <param name="classProbabilities">The share of rows of each class. 0 means that the class had no rows.</param>
    public NaiveBayesParameters(ReadOnlySpan<double> means, ReadOnlySpan<double> variances, ReadOnlySpan<double> classProbabilities)
    {
        if (classProbabilities.Length < 2 || means.Length == 0 || means.Length % classProbabilities.Length != 0 || variances.Length != means.Length)
            throw new ArgumentException(
                $"{means.Length} means, {variances.Length} variances and {classProbabilities.Length} classes do not fit together.");
        _means = means.ToArray();
        _variances = variances.ToArray();
        _classProbabilities = classProbabilities.ToArray();
        FeatureCount = means.Length / classProbabilities.Length;

        _halfInverses = Array.ConvertAll(_variances, v => 0.5 / v);
        _constants = new double[ClassCount];
        for (int c = 0; c < ClassCount; c++)
        {
            double logs = 0; // 2π is left out, because it is the same for every class
            foreach (double variance in VariancesOf(c))
                logs += Math.Log(variance);
            _constants[c] = Math.Log(_classProbabilities[c]) - 0.5 * logs;
        }
    }

    public override int ClassCount => _classProbabilities.Length;
    public override int FeatureCount { get; }

    /// <summary>The means in class 0, then those in class 1, and so on.</summary>
    public IReadOnlyList<double> Means => _means;

    /// <summary>The variances in class 0, then those in class 1, and so on.</summary>
    public IReadOnlyList<double> Variances => _variances;

    /// <summary>The share of rows of each class.</summary>
    public IReadOnlyList<double> ClassProbabilities => _classProbabilities;

    /// <summary>The mean of each feature in a class.</summary>
    public ReadOnlySpan<double> MeansOf(int classNumber) => Of(_means, classNumber);

    /// <summary>The variance of each feature in a class, with the smoothing.</summary>
    public ReadOnlySpan<double> VariancesOf(int classNumber) => Of(_variances, classNumber);

    internal override void Score(ReadOnlySpan<double> features, Span<double> scores)
    {
        for (int c = 0; c < scores.Length; c++)
            scores[c] = _constants[c] - Distance(
                features, _means.AsSpan(c * FeatureCount, FeatureCount), _halfInverses.AsSpan(c * FeatureCount, FeatureCount));
    }

    /// <summary>Σ (x - mean)² · factor. Always four numbers at a time, so that the bits do not depend on the processor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static double Distance(ReadOnlySpan<double> x, ReadOnlySpan<double> means, ReadOnlySpan<double> factors)
    {
        var sum = Vector256<double>.Zero;
        var fours = MemoryMarshal.Cast<double, Vector256<double>>(x);
        var fourMeans = MemoryMarshal.Cast<double, Vector256<double>>(means);
        var fourFactors = MemoryMarshal.Cast<double, Vector256<double>>(factors);
        for (int i = 0; i < fours.Length; i++)
        {
            var away = fours[i] - fourMeans[i];
            sum += away * away * fourFactors[i];
        }
        double total = Vector256.Sum(sum);
        for (int i = fours.Length * 4; i < x.Length; i++)
            total += (x[i] - means[i]) * (x[i] - means[i]) * factors[i];
        return total;
    }
}
