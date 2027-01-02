namespace HPD.ML.AnomalyDetection;

using System.Numerics.Tensors;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The features of all training rows, checked, row after row in one array.</summary>
internal sealed class FeatureRows
{
    private readonly float[] _numbers;

    public int Count { get; }
    public int FeatureCount { get; }

    public FeatureRows(FeatureMatrix x) => (_numbers, Count, FeatureCount) = (x.Values, x.Rows, x.Width);

    public ReadOnlySpan<float> this[int row] => _numbers.AsSpan(row * FeatureCount, FeatureCount);

    public static FeatureRows Read(IDataHandle data, string column, CancellationToken ct)
    {
        var x = data.ReadFeatures(column, ct: ct);
        CheckShape(x.Rows, x.Width, column);
        CheckFinite(x.Values, x.Width, 0, column);
        return new(x);
    }

    public static void CheckShape(int rows, int width, string column)
    {
        if (rows == 0)
            throw new InvalidOperationException($"There are no rows to train on: column '{column}' is empty.");
        if (width == 0)
            throw new InvalidOperationException($"The vectors in column '{column}' are empty. An isolation forest needs at least one number per row.");
    }

    /// <param name="numbers">Rows one after another, of which the first is row <paramref name="first"/> of all.</param>
    public static void CheckFinite(ReadOnlySpan<float> numbers, int width, int first, string column)
    {
        if (numbers.IsEmpty || TensorPrimitives.IsFiniteAll(numbers))
            return;
        int bad = 0;
        while (float.IsFinite(numbers[bad]))
            bad++;
        throw NotFinite(column, first + bad / width, numbers[bad]);
    }

    /// <summary>A gap would silently go one way at every split, and the row would get a score that means nothing.</summary>
    public static InvalidOperationException Gap(string column)
        => new($"Column '{column}' has a missing value (NaN). Fill the gaps before this step, as in ILearner.ReplaceMissing(\"Age\") for each column that has some.");

    private static InvalidOperationException NotFinite(string column, int row, float value)
        => float.IsNaN(value)
            ? new($"Row {row}: {Gap(column).Message}")
            : new($"Row {row}: column '{column}' holds an infinite value. Replace it, or remove the row, before training.");
}
