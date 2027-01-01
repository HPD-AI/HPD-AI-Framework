namespace HPD.ML.Transforms;

using System.Numerics.Tensors;
using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>What the steps that make a column from others share.</summary>
internal static class ColumnSteps
{
    /// <summary>The schema with the column made from <paramref name="column"/>, in its place or under a new name.</summary>
    public static DataSchema OutputSchema(DataSchema input, string column, string? output, DataType type)
    {
        string name = output ?? column;
        if (name != column)
            return input.With(new DataField(name, type));
        return input.Find(column) is { } source
            ? input.With(new DataField(name, type, source.Annotations, source.IsHidden))
            : input;
    }

    /// <summary>
    /// Computes that column. If a column to be changed in place is absent, as a label is at prediction, there is
    /// nothing to do.
    /// </summary>
    public static IDataHandle Apply(
        IDataHandle input, DataSchema outputSchema, string column, string? output, Func<ColumnBatch, ColumnData> compute)
    {
        string name = output ?? column;
        return name == column && input.Schema.Find(column) is null
            ? input
            : input.Compute([outputSchema[name]], [column], batch => [compute(batch)]);
    }

    /// <summary>Computes a column that is the last one, also where it replaces another.</summary>
    public static IDataHandle ComputeLast(
        IDataHandle input, DataField field, IReadOnlyList<string> reads, Func<ColumnBatch, ColumnData> compute)
    {
        var computed = input.Compute([field], reads, batch => [compute(batch)]);
        if (input.Schema.Find(field.Name) is null)
            return computed;

        var schema = Last(input.Schema, field);
        int[] from =
        [
            .. Enumerable.Range(0, input.Schema.Count).Where(i => input.Schema[i].Name != field.Name),
            computed.Schema.IndexOf(field.Name)
        ];
        return new SelectNode(computed, schema, from);
    }

    /// <summary>The schema without the columns of the field's name, and with the field at the end.</summary>
    public static DataSchema Last(DataSchema input, DataField field)
        => new([.. input.Fields.Where(c => c.Name != field.Name), field]) { Level = input.Level };

    /// <summary>No value, NaN, or a text of nothing but spaces.</summary>
    public static bool IsMissing(ColumnData column, int row)
        => column.IsMissing(row) || column.Type.Kind switch
        {
            DataKind.Float32 => float.IsNaN(column.Column<float>()[row]),
            DataKind.Float64 => double.IsNaN(column.Column<double>()[row]),
            DataKind.Float16 => Half.IsNaN(column.Column<Half>()[row]),
            DataKind.Text or DataKind.Categorical => IsBlank(column.Text()[row]),
            _ => false
        };

    private static bool IsBlank(ReadOnlySpan<byte> utf8)
    {
        while (!utf8.IsEmpty)
        {
            Rune.DecodeFromUtf8(utf8, out var rune, out int length);
            if (!Rune.IsWhiteSpace(rune))
                return false;
            utf8 = utf8[length..];
        }
        return true;
    }

    /// <summary>
    /// The number that a mapping of texts gives the row's value, or -1 if it has none. A missing value has none.
    /// </summary>
    public static int Key(Dictionary<string, int> keys, ColumnData column, int row)
    {
        if (column.IsMissing(row))
            return -1;
        if (column.Type.Kind is DataKind.Text or DataKind.Categorical
            && keys.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup))
        {
            var utf8 = column.Text()[row];
            Span<char> chars = utf8.Length <= 256 ? stackalloc char[256] : new char[utf8.Length];
            return lookup.TryGetValue(chars[..Encoding.UTF8.GetChars(utf8, chars)], out int found) ? found : -1;
        }
        return keys.TryGetValue(column.GetValue(row)!.ToString()!, out int key) ? key : -1;
    }

    /// <summary>
    /// A column of numbers, or of vectors or lists of them, as floats. A missing value is NaN in the numbers, and
    /// <c>Missing</c>, which is null where nothing is, tells it from a NaN that is a value.
    /// </summary>
    public static (FeatureMatrix Numbers, bool[]? Missing) ReadNumbers(ColumnBatch batch, string column)
    {
        var numbers = batch.ReadFeatures(column, MissingNumbers.NaN);
        bool[]? missing = null;
        if (TensorPrimitives.IsNaNAny<float>(numbers.Values))
            for (int row = 0; row < numbers.Rows; row++)
            {
                var values = numbers[row];
                if (!TensorPrimitives.IsNaNAny(values))
                    continue;
                var held = batch[column].GetValue(row);
                for (int i = 0; i < values.Length; i++)
                    if (float.IsNaN(values[i]) && (held is null || held is Array array && array.GetValue(i) is null))
                        (missing ??= new bool[numbers.Values.Length])[row * numbers.Width + i] = true;
            }
        return (numbers, missing);
    }

    /// <summary>Checks that every row of the column has as many values as a step was fitted on.</summary>
    public static void CheckWidth(ColumnBatch batch, string column, int width, string step)
    {
        var data = batch[column];
        int given = data.Type.Kind == DataKind.Vector ? data.Type.Size : data.Type.IsNumber ? 1 : width;
        if (data.Type.Kind == DataKind.List)
        {
            var lists = data.List();
            for (int row = 0; row < batch.Rows && given == width; row++)
                if (lists.Validity[row])
                    given = lists.Range(row).Count;
        }
        if (given != width)
            throw new InvalidOperationException(
                $"Column '{column}' has {given} values in a row, but its {step} was fitted on {width}.");
    }

    /// <summary>A column of a float, a vector or a list of floats, from its numbers, row after row.</summary>
    /// <param name="missing">Which numbers are missing, or null for none.</param>
    /// <param name="rowsFrom">The column whose missing rows are missing here too.</param>
    public static ColumnData Floats(
        DataType type, float[] numbers, bool[]? missing, int rows, int width, ColumnData? rowsFrom = null)
    {
        var flat = type.Kind == DataKind.List ? DataType.Float32 : type;
        ColumnData values;
        if (missing is null)
            values = ColumnData.From<float>(numbers, flat);
        else
        {
            using var writer = new ColumnWriter<float>(flat, rows);
            for (int row = 0; row < rows; row++)
                if (flat.Kind == DataKind.Vector && rowsFrom?.IsMissing(row) == true)
                    writer.AppendMissingRow();
                else
                    for (int i = row * width; i < (row + 1) * width; i++)
                        if (missing[i])
                            writer.AppendMissing();
                        else
                            writer.Append(numbers[i]);
            values = writer.Finish();
        }
        if (type.Kind != DataKind.List)
            return values;

        using var lists = new ListBuilder();
        for (int row = 0; row < rows; row++)
            lists.Append(width);
        return lists.Finish(values);
    }
}
