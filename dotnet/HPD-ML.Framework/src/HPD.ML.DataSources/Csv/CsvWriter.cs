namespace HPD.ML.DataSources;

using System.Globalization;
using HPD.ML.Abstractions;

/// <summary>
/// Writes any IDataHandle to a CSV file, so that <see cref="CsvDataHandle"/> reads the same values if it has the same options.
/// Numbers and dates are written in the same way in every country.
/// </summary>
public static class CsvWriter
{
    public static void Write(IDataHandle data, string path, CsvOptions? options = null)
    {
        CheckColumns(data.Schema);
        options ??= new CsvOptions();
        using var writer = new StreamWriter(path, false, options.Encoding);
        var columns = data.Schema.Columns;

        if (options.HasHeader)
            writer.WriteLine(string.Join(options.Separator,
                columns.Select(c => EscapeField(c.Name, options))));

        using var cursor = data.GetCursor(columns.Select(c => c.Name));
        while (cursor.MoveNext())
        {
            var row = cursor.Current;
            var fields = columns.Select(c =>
                Field(row.GetValue<object>(c.Name), options));
            writer.WriteLine(string.Join(options.Separator, fields));
        }
    }

    public static async Task WriteAsync(
        IDataHandle data, string path, CsvOptions? options = null, CancellationToken ct = default)
    {
        CheckColumns(data.Schema);
        options ??= new CsvOptions();
        await using var writer = new StreamWriter(path, false, options.Encoding);
        var columns = data.Schema.Columns;

        if (options.HasHeader)
            await writer.WriteLineAsync(
                string.Join(options.Separator,
                    columns.Select(c => EscapeField(c.Name, options))));

        await foreach (var row in data.StreamRows(ct))
        {
            var fields = columns.Select(c =>
                Field(row.GetValue<object>(c.Name), options));
            await writer.WriteLineAsync(string.Join(options.Separator, fields));
        }
    }

    private static void CheckColumns(ISchema schema)
    {
        if (schema.Columns.FirstOrDefault(c => c.Type.IsVector || c.Type.ClrType.IsArray) is { } list)
            throw new InvalidOperationException(
                $"Column '{list.Name}' holds a list in each row, which does not fit in a CSV file. Leave it out first, with ColumnSelectTransform.");
    }

    /// <summary>Nothing for a missing value, and two quotes for an empty text.</summary>
    private static string Field(object? value, CsvOptions options) => value switch
    {
        null => "",
        DateTime or DateTimeOffset => EscapeField(((IFormattable)value).ToString("O", CultureInfo.InvariantCulture), options),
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
