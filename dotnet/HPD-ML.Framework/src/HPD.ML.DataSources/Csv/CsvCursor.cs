namespace HPD.ML.DataSources;

using System.Globalization;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Streaming cursor over a CSV file. Reads one line at a time.
/// Parses only active columns for efficiency.
/// </summary>
internal sealed class CsvCursor : IRowCursor
{
    private readonly StreamReader _reader;
    private readonly IEnumerator<string> _lines;
    private readonly Schema _schema;
    private readonly CsvOptions _options;
    private readonly HashSet<string> _activeColumns;
    private CsvRow? _current;

    public CsvCursor(string path, Schema schema, CsvOptions options, HashSet<string> activeColumns)
    {
        _reader = new StreamReader(path, options.Encoding);
        _schema = schema;
        _options = options;
        _activeColumns = activeColumns;

        // Skip header
        if (options.HasHeader)
            _reader.ReadLine();
        _lines = CsvDataHandle.ReadRowLines(_reader, options).GetEnumerator();
    }

    public IRow Current => _current
        ?? throw new InvalidOperationException("Cursor not positioned. Call MoveNext().");

    public bool MoveNext()
    {
        if (!_lines.MoveNext()) return false;
        _current = new CsvRow(
            _schema, CsvDataHandle.ParseLine(_lines.Current, _options.Separator, _options.Quote), _options);
        return true;
    }

    public void Dispose() => _reader.Dispose();
}

/// <summary>
/// A single CSV row. Parses a field as its schema type on demand.
/// </summary>
internal sealed class CsvRow : IRow
{
    private readonly string[] _fields;
    private readonly CsvOptions _options;

    public CsvRow(ISchema schema, string[] fields, CsvOptions options)
    {
        Schema = schema;
        _fields = fields;
        _options = options;
    }

    public ISchema Schema { get; }

    public T GetValue<T>(string columnName) where T : allows ref struct
    {
        int index = GetColumnIndex(columnName);
        if (index < 0)
            throw RowValue.MissingColumn(columnName);
        if (TryRead<T>(index, out var value))
            return value;

        if (!IsMissing(index))
            throw new InvalidCastException(
                $"Column '{columnName}' holds the text '{_fields[index]}' in a column of type " +
                $"{Schema.Columns[index].Type.ClrType.Name}, which cannot be read as {typeof(T).Name}.");
        throw MissingValue.Unreadable<T>(_options.MissingValuePolicy, columnName);
    }

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
    {
        int index = GetColumnIndex(columnName);
        if (index >= 0)
            return TryRead(index, out value);
        value = default!;
        return false;
    }

    private int GetColumnIndex(string name)
    {
        for (int i = 0; i < Schema.Columns.Count; i++)
        {
            if (Schema.Columns[i].Name == name) return i;
        }
        return -1;
    }

    /// <summary>A blank field, or one beyond the end of a short line.</summary>
    private bool IsMissing(int index)
        => index >= _fields.Length || string.IsNullOrWhiteSpace(_fields[index]);

    private bool TryRead<T>(int index, out T value) where T : allows ref struct
    {
        var type = Schema.Columns[index].Type.ClrType;
        if (IsMissing(index))
            return MissingValue.TryRead(_options.MissingValuePolicy, type, out value);
        if (TryParse(_fields[index].Trim(), type, out var parsed))
            return RowValue.TryConvert(parsed, out value);
        value = default!;
        return false;
    }

    private static bool TryParse(string text, Type type, out object? value)
    {
        const NumberStyles real = NumberStyles.Float | NumberStyles.AllowThousands;

        value = null;
        if (type == typeof(string)) value = text;
        else if (type == typeof(int)) { if (int.TryParse(text, out var v)) value = v; }
        else if (type == typeof(long)) { if (long.TryParse(text, out var v)) value = v; }
        else if (type == typeof(float)) { if (float.TryParse(text, real, CultureInfo.InvariantCulture, out var v)) value = v; }
        else if (type == typeof(double)) { if (double.TryParse(text, real, CultureInfo.InvariantCulture, out var v)) value = v; }
        else if (type == typeof(bool)) { if (bool.TryParse(text, out var v)) value = v; }
        else value = TextValue.ParseOther(text, type);
        return value is not null;
    }
}
