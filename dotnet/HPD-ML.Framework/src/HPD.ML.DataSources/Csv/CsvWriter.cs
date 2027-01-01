namespace HPD.ML.DataSources;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Writes any IDataHandle to a CSV file, so that <see cref="CsvSource"/> reads the same values if it has the same options.
/// Numbers and dates are written in the same way in every country.
/// </summary>
public static class CsvWriter
{
    public static void Write(IDataHandle data, string path, CsvOptions? options = null)
    {
        CheckColumns(data.Schema);
        options ??= new CsvOptions();
        using var writer = new StreamWriter(path, false, options.Encoding);

        if (options.HasHeader)
            writer.WriteLine(Header(data.Schema, options));

        foreach (var batch in data.Batches())
            using (batch)
                for (int row = 0; row < batch.Rows; row++)
                    writer.WriteLine(Line(batch, row, options));
    }

    public static async Task WriteAsync(
        IDataHandle data, string path, CsvOptions? options = null, CancellationToken ct = default)
    {
        CheckColumns(data.Schema);
        options ??= new CsvOptions();
        await using var writer = new StreamWriter(path, false, options.Encoding);

        if (options.HasHeader)
            await writer.WriteLineAsync(Header(data.Schema, options));

        await using var reader = data.Read(new());
        while (await reader.NextAsync(ct) is { } batch)
            using (batch)
                for (int row = 0; row < batch.Rows; row++)
                    await writer.WriteLineAsync(Line(batch, row, options));
    }

    private static void CheckColumns(DataSchema schema)
    {
        if (schema.Fields.FirstOrDefault(c => !FieldColumn.Reads(c.Type) && c.Type.Kind != DataKind.Categorical) is { } other)
            throw new InvalidOperationException(
                $"Column '{other.Name}' holds {other.Type}, which does not fit in a CSV file. Leave it out first, with ColumnSelectTransform.");
    }

    private static string Header(DataSchema schema, CsvOptions options)
        => string.Join(options.Separator, schema.Fields.Select(c => EscapeField(c.Name, options)));

    private static string Line(ColumnBatch batch, int row, CsvOptions options)
    {
        var fields = new string[batch.Schema.Count];
        for (int i = 0; i < fields.Length; i++)
            fields[i] = Field(batch[i].GetValue(row), options);
        return string.Join(options.Separator, fields);
    }

    /// <summary>Nothing for a missing value, and two quotes for an empty text.</summary>
    private static string Field(object? value, CsvOptions options) => value switch
    {
        null => "",
        DateTime or DateOnly or TimeOnly => EscapeField(((IFormattable)value).ToString("O", CultureInfo.InvariantCulture), options),
        IFormattable formattable => EscapeField(formattable.ToString(null, CultureInfo.InvariantCulture), options),
        _ => EscapeField(value.ToString() ?? "", options)
    };

    private static string EscapeField(string field, CsvOptions options)
    {
        bool isChangedWithoutQuotes = field.Length == 0 || char.IsWhiteSpace(field[0]) || char.IsWhiteSpace(field[^1])
            || field[0] == options.CommentPrefix;
        if (isChangedWithoutQuotes || field.Contains(options.Separator) || field.Contains(options.Quote) || field.AsSpan().ContainsAny('\r', '\n'))
        {
            var escaped = field.Replace(
                options.Quote.ToString(),
                $"{options.Quote}{options.Quote}");
            return $"{options.Quote}{escaped}{options.Quote}";
        }
        return field;
    }
}
