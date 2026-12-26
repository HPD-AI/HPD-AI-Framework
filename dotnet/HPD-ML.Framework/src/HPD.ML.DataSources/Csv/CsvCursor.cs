namespace HPD.ML.DataSources;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Reads a CSV file one row at a time.</summary>
internal sealed class CsvCursor(string path, Schema schema, CsvLayout layout, CsvOptions options) : IRowCursor
{
    private readonly CsvReader _reader = new(path, options);
    private long _read;
    private CsvRow? _current;

    public IRow Current => _current
        ?? throw new InvalidOperationException("Cursor not positioned. Call MoveNext().");

    public bool MoveNext()
    {
        if (_read >= options.MaxRows || _reader.ReadRow() is not { } line)
            return false;
        _read++;
        _current = new CsvRow(schema, layout, CsvRow.Split(line, options), options);
        return true;
    }

    public void Dispose() => _reader.Dispose();
}

/// <summary>Where every column is, and its type. If two have the same name, the last one is meant, as in <see cref="Schema"/>.</summary>
internal sealed class CsvLayout
{
    private readonly Dictionary<string, int> _places = [];

    public CsvLayout(ISchema schema)
    {
        Types = [.. schema.Columns.Select(c => c.Type.ClrType)];
        for (int i = 0; i < Types.Length; i++)
            _places[schema.Columns[i].Name] = i;
    }

    public Type[] Types { get; }

    public int Find(string name) => _places.TryGetValue(name, out int place) ? place : -1;
}

/// <summary>A field of a row, without the quotes around it.</summary>
internal readonly record struct CsvField(ReadOnlyMemory<char> Text, bool IsQuoted);

/// <summary>
/// A single CSV row. Parses a field as its schema type on demand.
/// </summary>
internal sealed class CsvRow(ISchema schema, CsvLayout layout, CsvField[] fields, CsvOptions options) : IRow
{
    public CsvRow(ISchema schema, CsvField[] fields, CsvOptions options)
        : this(schema, new CsvLayout(schema), fields, options) { }

    /// <summary>The fields of a line. They are parts of it, and not copied.</summary>
    public static CsvField[] Split(string line, CsvOptions options)
    {
        int count = 0;
        var parts = new CsvField[8];
        var fields = new CsvFields(line, options.Separator, options.Quote);
        while (fields.MoveNext())
        {
            if (count == parts.Length)
                Array.Resize(ref parts, count * 2);
            parts[count++] = new(fields.Text?.AsMemory() ?? line.AsMemory(fields.Start, fields.Length), fields.IsQuoted);
        }
        return count == parts.Length ? parts : parts[..count];
    }

    public ISchema Schema => schema;

    public T GetValue<T>(string columnName) where T : allows ref struct
    {
        int index = layout.Find(columnName);
        if (index < 0)
            throw RowValue.MissingColumn(columnName);
        if (TryRead<T>(index, out var value))
            return value;

        if (!IsMissing(index))
            throw new InvalidCastException(
                $"Column '{columnName}' holds the text '{fields[index].Text}' in a column of type " +
                $"{layout.Types[index].Name}, which cannot be read as {typeof(T).Name}.");
        throw MissingValue.Unreadable<T>(options.MissingValuePolicy, columnName);
    }

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
    {
        if (layout.Find(columnName) is >= 0 and var index)
            return TryRead(index, out value);
        value = default!;
        return false;
    }

    /// <summary>
    /// Whether there is nothing in the field, or the line is too short for it. Nothing in quotes is an empty text, but no
    /// number.
    /// </summary>
    private bool IsMissing(int index)
        => index >= fields.Length
            || (fields[index].Text.Span.IsWhiteSpace() && !(fields[index].IsQuoted && layout.Types[index] == typeof(string)));

    private bool TryRead<T>(int index, out T value) where T : allows ref struct
    {
        value = default!;
        if (typeof(T) == typeof(LateValue))
            return false; // asked of every value that is passed on, and never in a file

        var type = layout.Types[index];
        if (IsMissing(index))
            return MissingValue.TryRead(options.MissingValuePolicy, type, out value);
        var field = fields[index].Text.Span;
        if (!(fields[index].IsQuoted && type == typeof(string)))
            field = field.Trim();
        // The common case, without an object for the number.
        if (typeof(T) == typeof(double) && type == typeof(double))
            return CsvValue.Numbers.TryParse(field, out Unsafe.As<T, double>(ref value));
        if (typeof(T) == typeof(int) && type == typeof(int))
            return CsvValue.Numbers.TryParse(field, out Unsafe.As<T, int>(ref value));
        return CsvValue.Parse(field, type) is { } parsed && RowValue.TryConvert(parsed, out value);
    }
}
