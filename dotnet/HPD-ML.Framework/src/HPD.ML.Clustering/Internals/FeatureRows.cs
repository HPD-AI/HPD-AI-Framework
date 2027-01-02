namespace HPD.ML.Clustering;

using System.Numerics.Tensors;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The features of all rows, checked, row after row in one array.</summary>
internal sealed class FeatureRows
{
    private readonly float[] _numbers;

    public int Count { get; }
    public int FeatureCount { get; }

    public FeatureRows(float[] numbers, int featureCount)
        => (_numbers, FeatureCount, Count) = (numbers, featureCount, numbers.Length / featureCount);

    public ReadOnlySpan<float> this[int row] => _numbers.AsSpan(row * FeatureCount, FeatureCount);

    public static FeatureRows Read(IDataHandle data, string column, CancellationToken ct)
        => Check(data.ReadFeatures(column, ct: ct), column);

    /// <param name="first">The place of the first of these rows among all rows.</param>
    public static FeatureRows Check(FeatureMatrix x, string column, int first = 0)
    {
        if (x.Rows == 0)
            throw new InvalidOperationException($"There are no rows to cluster: column '{column}' is empty.");
        if (x.Width == 0)
            throw new InvalidOperationException($"The vectors in column '{column}' are empty. Clustering needs at least one number per row.");
        if (!TensorPrimitives.IsFiniteAll<float>(x.Values))
        {
            int bad = Array.FindIndex(x.Values, v => !float.IsFinite(v));
            throw NotFinite(column, first + bad / x.Width, x.Values[bad]);
        }
        if (x.Values.Length > Array.MaxLength / 2)
            throw new InvalidOperationException($"Column '{column}' has {x.Rows} rows of {x.Width} values, which is more than fits in memory at once. Train on a part of the rows.");
        return new(x.Values, x.Width);
    }

    public static InvalidOperationException Gap(string column)
        => new($"Column '{column}' has a missing value (NaN). Fill the gaps before this step, as in ILearner.ReplaceMissing(\"Age\") for each column that has some.");

    private static InvalidOperationException NotFinite(string column, int row, float value)
        => float.IsNaN(value)
            ? new($"Row {row}: {Gap(column).Message}")
            : new($"Row {row}: column '{column}' holds an infinite value. Replace it, or remove the row, before clustering.");
}
