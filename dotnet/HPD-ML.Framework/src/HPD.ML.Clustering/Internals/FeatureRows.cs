namespace HPD.ML.Clustering;

using System.Numerics.Tensors;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The features of all rows, checked. Vectors are the data's own, not copies.</summary>
internal sealed class FeatureRows
{
    private readonly float[][]? _vectors;
    private readonly float[] _numbers = [];

    public int Count { get; }
    public int FeatureCount { get; }

    /// <summary>Row after row in one array.</summary>
    public FeatureRows(float[] numbers, int featureCount)
        => (_numbers, FeatureCount, Count) = (numbers, featureCount, numbers.Length / featureCount);

    private FeatureRows(float[][] vectors) => (_vectors, FeatureCount, Count) = (vectors, vectors[0].Length, vectors.Length);

    public ReadOnlySpan<float> this[int row]
        => _vectors is null ? _numbers.AsSpan(row * FeatureCount, FeatureCount) : _vectors[row];

    public static FeatureRows Read(IDataHandle data, string column, CancellationToken ct)
    {
        var rows = Materializer.Read(data, [column], ct.ThrowIfCancellationRequested);
        if (rows.RowCount == 0)
            throw new InvalidOperationException($"There are no rows to cluster: column '{column}' is empty.");
        if (rows.Column(column) is float[][] vectors)
            return new FeatureRows(Checked(vectors, column));

        if (rows.Column(column) is not float[] numbers)
        {
            numbers = new float[checked((int)rows.RowCount!.Value)];
            var row = rows.Row(0);
            for (int i = 0; i < numbers.Length; i++)
            {
                row.MoveTo(i);
                numbers[i] = row.GetValue<float>(column);
            }
        }
        int bad = Array.FindIndex(numbers, v => !float.IsFinite(v));
        return bad < 0 ? new FeatureRows(numbers, 1) : throw NotFinite(column, bad, numbers[bad]);
    }

    private static float[][] Checked(float[][] vectors, string column)
    {
        int length = vectors[0]?.Length ?? 0;
        for (int i = 0; i < vectors.Length; i++)
        {
            var vector = vectors[i] ?? throw new InvalidOperationException($"Column '{column}' has no value in row {i}.");
            if (length == 0)
                throw new InvalidOperationException($"The vectors in column '{column}' are empty. Clustering needs at least one number per row.");
            if (vector.Length != length)
                throw new InvalidOperationException(
                    $"Every row of column '{column}' must have the same number of values, but row 0 has {length} and row {i} has {vector.Length}.");
            if (!TensorPrimitives.IsFiniteAll<float>(vector))
                throw NotFinite(column, i, Array.Find(vector, v => !float.IsFinite(v)));
        }
        if ((long)vectors.Length * length > Array.MaxLength / 2)
            throw new InvalidOperationException($"Column '{column}' has {vectors.Length} rows of {length} values, which is more than fits in memory at once. Train on a part of the rows.");
        return vectors;
    }

    public static InvalidOperationException Gap(string column)
        => new($"Column '{column}' has a missing value (NaN). Fill the gaps before this step, as in ILearner.ReplaceMissing(\"Age\") for each column that has some.");

    private static InvalidOperationException NotFinite(string column, int row, float value)
        => float.IsNaN(value)
            ? new($"Row {row}: {Gap(column).Message}")
            : new($"Row {row}: column '{column}' holds an infinite value. Replace it, or remove the row, before clustering.");
}
