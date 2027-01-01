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

    private FeatureRows(FeatureMatrix x) => (_numbers, Count, FeatureCount) = (x.Values, x.Rows, x.Width);

    public ReadOnlySpan<float> this[int row] => _numbers.AsSpan(row * FeatureCount, FeatureCount);

    public static FeatureRows Read(IDataHandle data, string column, CancellationToken ct)
    {
        var x = data.ReadFeatures(column, ct: ct);
        if (x.Rows == 0)
            throw new InvalidOperationException($"There are no rows to train on: column '{column}' is empty.");
        if (x.Width == 0)
            throw new InvalidOperationException($"The vectors in column '{column}' are empty. An isolation forest needs at least one number per row.");
        if (!TensorPrimitives.IsFiniteAll<float>(x.Values))
        {
            int bad = Array.FindIndex(x.Values, v => !float.IsFinite(v));
            throw NotFinite(column, bad / x.Width, x.Values[bad]);
        }
        return new(x);
    }

    /// <summary>A gap would silently go one way at every split, and the row would get a score that means nothing.</summary>
    public static InvalidOperationException Gap(string column)
        => new($"Column '{column}' has a missing value (NaN). Fill the gaps before this step, as in ILearner.ReplaceMissing(\"Age\") for each column that has some.");

    private static InvalidOperationException NotFinite(string column, int row, float value)
        => float.IsNaN(value)
            ? new($"Row {row}: {Gap(column).Message}")
            : new($"Row {row}: column '{column}' holds an infinite value. Replace it, or remove the row, before training.");
}
