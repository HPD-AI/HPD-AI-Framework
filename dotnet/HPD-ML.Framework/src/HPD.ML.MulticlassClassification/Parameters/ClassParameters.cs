namespace HPD.ML.MulticlassClassification;

using HPD.ML.Abstractions;

/// <summary>What a learner of several classes learned.</summary>
public abstract class ClassParameters : ILearnedParameters
{
    private protected ClassParameters() { }

    /// <summary>How many classes there are. They are numbered from 0.</summary>
    public abstract int ClassCount { get; }

    public abstract int FeatureCount { get; }

    /// <summary>
    /// The score of each class. A class is e^(difference of their scores) times as probable as another, so one with
    /// negative infinity is impossible.
    /// </summary>
    internal abstract void Score(ReadOnlySpan<double> features, Span<double> scores);

    /// <summary>The part of an array that belongs to a class.</summary>
    private protected ReadOnlySpan<double> Of(double[] values, int classNumber)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(classNumber);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(classNumber, ClassCount);
        return values.AsSpan(classNumber * FeatureCount, FeatureCount);
    }
}
