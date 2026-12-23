namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// What the normalizers share. A column holds one number per row, or a float[] whose elements are each
/// normalized on their own; one number is handled as a vector of length 1. The result is always float.
/// </summary>
internal static class ColumnNormalizer
{
    /// <summary>
    /// An in-place change keeps the column where it is. If the column is absent, as a label is at prediction,
    /// there is nothing to change.
    /// </summary>
    public static ISchema GetOutputSchema(ISchema input, string columnName, string? outputColumnName)
    {
        bool inPlace = outputColumnName is null || outputColumnName == columnName;
        if (input.FindByName(columnName) is not { } source)
            return inPlace ? input : throw new InvalidOperationException($"Column '{columnName}' not found.");

        var type = IsVector(source.Type)
            ? new FieldType(typeof(float), IsVector: true, source.Type.Dimensions)
            : FieldType.Scalar<float>();
        return new Schema(
            inPlace
                ? [.. input.Columns.Select(c => c.Name == columnName ? new Column(c.Name, type, c.Annotations, c.IsHidden) : c)]
                : [.. input.Columns.Where(c => c.Name != outputColumnName), new Column(outputColumnName!, type)],
            input.Level);
    }

    /// <summary>Applies <paramref name="normalize"/>, which gets an element's position and value.</summary>
    public static IDataHandle Apply(
        IDataHandle input, ISchema outputSchema, string columnName, string? outputColumnName,
        int length, Func<int, float, float> normalize)
    {
        if (input.Schema.FindByName(columnName) is not { } source)
            return input;

        var output = outputColumnName ?? columnName;
        bool isVector = IsVector(source.Type);

        object Normalize(IRow row)
        {
            if (!isVector && length == 1)
                return normalize(0, row.GetValue<float>(columnName));

            var values = isVector ? row.GetValue<float[]>(columnName) : [row.GetValue<float>(columnName)];
            if (values.Length != length)
                throw new InvalidOperationException(
                    $"Column '{columnName}' has {values.Length} values in a row, but its normalizer was fitted on {length}.");
            var normalized = new float[length];
            for (int i = 0; i < length; i++)
                normalized[i] = normalize(i, values[i]);
            return normalized;
        }

        return new CursorDataHandle(
            outputSchema,
            columns => new MappedCursor(
                input.GetCursor(columns.Where(c => c != output).Append(columnName).Distinct()),
                row => new ReplacedColumnRow(row, outputSchema, output, Normalize(row))),
            input.RowCount,
            input.Ordering);
    }

    /// <summary>
    /// The column of every training row, as vectors of one length. An array is only valid until the next one.
    /// </summary>
    /// <exception cref="InvalidOperationException">There are no rows, or their lengths differ.</exception>
    public static IEnumerable<float[]> ReadTrainingRows(IDataHandle data, string columnName)
    {
        bool isVector = data.Schema.FindByName(columnName) is { } column && IsVector(column.Type);
        int length = -1;
        var single = new float[1];

        using var cursor = data.GetCursor([columnName]);
        while (cursor.MoveNext())
        {
            var values = single;
            if (isVector)
                values = cursor.Current.GetValue<float[]>(columnName);
            else
                single[0] = cursor.Current.GetValue<float>(columnName);

            if (length < 0)
                length = values.Length;
            else if (values.Length != length)
                throw new InvalidOperationException(
                    $"Column '{columnName}' has {values.Length} values in one row and {length} in the first, so it cannot be normalized.");
            yield return values;
        }

        if (length < 0)
            throw new InvalidOperationException($"Column '{columnName}' cannot be normalized: the training data has no rows.");
    }

    private static bool IsVector(IFieldType type) => type.IsVector || type.ClrType.IsArray;
}
