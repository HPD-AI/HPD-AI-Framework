namespace HPD.ML.AnomalyDetection;

using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The features of all training rows, checked. Vectors are the data's own, not copies, because the trees need only a
/// few of them.
/// </summary>
internal sealed class FeatureRows
{
    private readonly float[][] _vectors = [];
    private readonly float[] _numbers = [];
    private readonly bool _single;

    public int Count { get; }
    public int FeatureCount { get; }

    public FeatureRows(float[][] vectors, string column)
    {
        (_vectors, Count) = (vectors, vectors.Length);
        ThrowIfEmpty(column);
        FeatureCount = vectors[0]?.Length ?? 0;
        for (int i = 0; i < vectors.Length; i++)
        {
            var vector = vectors[i] ?? throw new InvalidOperationException($"Column '{column}' has no value in row {i}.");
            if (FeatureCount == 0)
                throw new InvalidOperationException($"The vectors in column '{column}' are empty. An isolation forest needs at least one number per row.");
            if (vector.Length != FeatureCount)
                throw new InvalidOperationException(
                    $"Every row of column '{column}' must have the same number of values, but row 0 has {FeatureCount} and row {i} has {vector.Length}.");
            if (!TensorPrimitives.IsFiniteAll<float>(vector))
                throw NotFinite(column, i, Array.Find(vector, v => !float.IsFinite(v)));
        }
    }

    public FeatureRows(float[] numbers, string column)
    {
        (_numbers, _single, Count, FeatureCount) = (numbers, true, numbers.Length, 1);
        ThrowIfEmpty(column);
        int bad = Array.FindIndex(numbers, v => !float.IsFinite(v));
        if (bad >= 0)
            throw NotFinite(column, bad, numbers[bad]);
    }

    public ReadOnlySpan<float> this[int row]
        => _single ? MemoryMarshal.CreateReadOnlySpan(ref _numbers[row], 1) : _vectors[row];

    public static FeatureRows Read(IDataHandle data, string column, CancellationToken ct)
    {
        var rows = Materializer.Read(data, [column], ct.ThrowIfCancellationRequested);
        switch (rows.Column(column))
        {
            case float[][] vectors: return new(vectors, column);
            case float[] numbers: return new(numbers, column);
        }

        var converted = new float[checked((int)rows.RowCount!.Value)];
        var row = converted.Length > 0 ? rows.Row(0) : null;
        for (int i = 0; i < converted.Length; i++)
        {
            row!.MoveTo(i);
            converted[i] = row.GetValue<float>(column);
        }
        return new(converted, column);
    }

    /// <summary>A gap would silently go one way at every split, and the row would get a score that means nothing.</summary>
    public static InvalidOperationException Gap(string column)
        => new($"Column '{column}' has a missing value (NaN). Fill the gaps before this step, as in ILearner.ReplaceMissing(\"Age\") for each column that has some.");

    private static InvalidOperationException NotFinite(string column, int row, float value)
        => float.IsNaN(value)
            ? new($"Row {row}: {Gap(column).Message}")
            : new($"Row {row}: column '{column}' holds an infinite value. Replace it, or remove the row, before training.");

    private void ThrowIfEmpty(string column)
    {
        if (Count == 0)
            throw new InvalidOperationException($"There are no rows to train on: column '{column}' is empty.");
    }
}
