namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// What the normalizers share. A column holds one number per row, or a vector or list whose elements are each
/// normalized on their own; one number is handled as a vector of length 1. The result is always float.
/// </summary>
internal static class ColumnNormalizer
{
    /// <summary>
    /// An in-place change keeps the column where it is. If the column is absent, as a label is at prediction,
    /// there is nothing to change.
    /// </summary>
    public static DataSchema GetOutputSchema(DataSchema input, string columnName, string? outputColumnName)
    {
        bool inPlace = outputColumnName is null || outputColumnName == columnName;
        if (input.Find(columnName) is not { } source)
            return inPlace ? input : throw new InvalidOperationException($"Column '{columnName}' not found.");

        var held = source.Type.Kind == DataKind.Large ? source.Type.Element! : source.Type;
        var type = held.Kind switch
        {
            DataKind.Vector => DataType.Vector(DataType.Float32, [.. held.Shape]),
            DataKind.List => DataType.List(DataType.Float32),
            _ => DataType.Float32
        };
        return inPlace
            ? input.With(new DataField(columnName, type, source.Annotations, source.IsHidden))
            : ColumnSteps.Last(input, new DataField(outputColumnName!, type));
    }

    /// <summary>Applies <paramref name="normalize"/>, which gets an element's position and value.</summary>
    public static IDataHandle Apply(
        IDataHandle input, DataSchema outputSchema, string columnName, string? outputColumnName,
        int length, Func<int, float, float> normalize)
    {
        if (input.Schema.Find(columnName) is null)
            return input;

        var output = outputSchema[outputColumnName ?? columnName];
        return output.Name == columnName
            ? input.Compute([output], [columnName], batch => [Normalize(batch)])
            : ColumnSteps.ComputeLast(input, output, [columnName], Normalize);

        ColumnData Normalize(ColumnBatch batch)
        {
            ColumnSteps.CheckWidth(batch, columnName, length, "normalizer");
            var (numbers, missing) = ColumnSteps.ReadNumbers(batch, columnName);
            var normalized = new float[numbers.Values.Length];
            for (int i = 0; i < normalized.Length; i++)
                normalized[i] = normalize(i % length, numbers.Values[i]);
            return ColumnSteps.Floats(output.Type, normalized, missing, batch.Rows, length, batch[columnName]);
        }
    }

    /// <summary>
    /// The column of a batch of training rows, as vectors of one length; NaN where a value is missing.
    /// </summary>
    /// <param name="width">The length in the batches before, null before the first row.</param>
    /// <exception cref="InvalidOperationException">The lengths differ.</exception>
    public static FeatureMatrix ReadTrainingBatch(ColumnBatch batch, string columnName, ref int? width)
    {
        var rows = batch.ReadFeatures(columnName, MissingNumbers.NaN);
        if (rows.Rows == 0)
            return rows;
        width ??= rows.Width;
        return rows.Width == width
            ? rows
            : throw new InvalidOperationException(
                $"Column '{columnName}' has {rows.Width} values in one row and {width} in the first, so it cannot be normalized.");
    }

    public static InvalidOperationException NoRows(string columnName)
        => new($"Column '{columnName}' cannot be normalized: the training data has no rows.");

    /// <summary>
    /// The column of every training row, as vectors of one length; NaN where a value is missing. An array is only
    /// valid until the next one.
    /// </summary>
    /// <exception cref="InvalidOperationException">There are no rows, or their lengths differ.</exception>
    public static IEnumerable<float[]> ReadTrainingRows(IDataHandle data, string columnName, CancellationToken ct)
    {
        float[]? values = null;
        int? width = null;
        foreach (var batch in data.Batches(new() { Columns = [columnName] }, ct))
            using (batch)
            {
                var rows = ReadTrainingBatch(batch, columnName, ref width);
                for (int row = 0; row < rows.Rows; row++)
                {
                    values ??= new float[rows.Width];
                    rows[row].CopyTo(values);
                    yield return values;
                }
            }

        if (values is null)
            throw NoRows(columnName);
    }
}
