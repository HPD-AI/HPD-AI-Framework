namespace HPD.ML.DataSources;

using System.Globalization;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Streaming cursor over a CSV file. Reads one line at a time.
/// Parses only active columns for efficiency.
/// </summary>
internal sealed class CsvCursor : IRowCursor
{
    private readonly StreamReader _reader;
    private readonly Schema _schema;
    private readonly CsvOptions _options;
    private readonly HashSet<string> _activeColumns;
    private CsvRow? _current;
    private int _rowsSkipped;
    private int _rowsRead;

    public CsvCursor(string path, Schema schema, CsvOptions options, HashSet<string> activeColumns)
    {
        _reader = new StreamReader(path, options.Encoding);
        _schema = schema;
        _options = options;
        _activeColumns = activeColumns;

        // Skip header
        if (options.HasHeader)
            _reader.ReadLine();
    }

    public IRow Current => _current
        ?? throw new InvalidOperationException("Cursor not positioned. Call MoveNext().");

    public bool MoveNext()
    {
        while (true)
        {
            var line = _reader.ReadLine();
            if (line is null) return false;

            // Skip comments
            if (_options.CommentPrefix.HasValue && line.Length > 0
                && line[0] == _options.CommentPrefix.Value)
                continue;

            // Skip rows
            if (_rowsSkipped < _options.SkipRows)
            {
                _rowsSkipped++;
                continue;
            }

            // Max rows
            if (_options.MaxRows.HasValue && _rowsRead >= _options.MaxRows.Value)
                return false;

            var fields = CsvDataHandle.ParseLine(line, _options.Separator, _options.Quote);
            _current = new CsvRow(_schema, fields, _options);
            _rowsRead++;
            return true;
        }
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
        if (_options.MissingValuePolicy == MissingValuePolicy.Error)
            throw new InvalidOperationException($"Missing value in column '{columnName}'.");
        throw new InvalidCastException(
            $"Column '{columnName}' has a missing value, which cannot be read as {typeof(T).Name}.");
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
            return TryReadMissing(type, out value);
        if (TryParse(_fields[index].Trim(), type, out var parsed))
            return RowValue.TryConvert(parsed, out value);
        value = default!;
        return false;
    }

    private bool TryReadMissing<T>(Type type, out T value) where T : allows ref struct
    {
        value = default!;
        if (_options.MissingValuePolicy == MissingValuePolicy.Error)
            return false;

        bool useNaN = _options.MissingValuePolicy == MissingValuePolicy.NaN;
        object? missing =
            useNaN && type == typeof(float) ? float.NaN
            : useNaN && type == typeof(double) ? double.NaN
            : type.IsValueType ? Activator.CreateInstance(type)
            : null;
        if (!RowValue.TryConvert(missing, out value))
            return false;

        // An integer column cannot store NaN, but a caller that reads it as float can still be told.
        if (useNaN && typeof(T) == typeof(float)) { var nan = float.NaN; value = Unsafe.As<float, T>(ref nan); }
        if (useNaN && typeof(T) == typeof(double)) { var nan = double.NaN; value = Unsafe.As<double, T>(ref nan); }
        return true;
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
