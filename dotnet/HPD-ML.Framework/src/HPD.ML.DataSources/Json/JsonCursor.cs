namespace HPD.ML.DataSources;

using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Streaming cursor over JSON/JSONL. Parses one record at a time.
/// </summary>
internal sealed class JsonCursor : IRowCursor
{
    private readonly StreamReader? _lineReader;
    private readonly List<JsonElement>? _arrayElements;
    private readonly JsonDocument? _arrayDoc;
    private readonly Schema _schema;
    private readonly JsonOptions _options;
    private readonly HashSet<string> _activeColumns;
    private JsonRow? _current;
    private JsonDocument? _currentLineDoc;
    private int _arrayIndex;

    public JsonCursor(string path, Schema schema, JsonOptions options, bool isJsonLines, HashSet<string> activeColumns)
    {
        _schema = schema;
        _options = options;
        _activeColumns = activeColumns;

        if (isJsonLines)
        {
            _lineReader = new StreamReader(path, options.Encoding);
        }
        else
        {
            using var stream = File.OpenRead(path);
            _arrayDoc = JsonDocument.Parse(stream);
            // Copy elements to a list to avoid struct enumerator issues
            _arrayElements = [];
            foreach (var element in _arrayDoc.RootElement.EnumerateArray())
                _arrayElements.Add(element);
            _arrayIndex = 0;
        }
    }

    public IRow Current => _current
        ?? throw new InvalidOperationException("Cursor not positioned.");

    public bool MoveNext()
    {
        if (_lineReader is not null)
        {
            while (_lineReader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                _currentLineDoc?.Dispose();
                _currentLineDoc = JsonDocument.Parse(line);
                _current = NewRow(_currentLineDoc.RootElement);
                return true;
            }
            return false;
        }

        if (_arrayElements is not null && _arrayIndex < _arrayElements.Count)
        {
            _current = NewRow(_arrayElements[_arrayIndex]);
            _arrayIndex++;
            return true;
        }

        return false;
    }

    /// <summary>Refuses a record that is not an object, which would otherwise look like one with every value missing.</summary>
    private JsonRow NewRow(JsonElement record)
        => record.ValueKind == JsonValueKind.Object
            ? new JsonRow(_schema, record, _options)
            : throw new InvalidDataException($"A JSON record must be an object, but one is {record.ValueKind}.");

    public void Dispose()
    {
        _lineReader?.Dispose();
        _currentLineDoc?.Dispose();
        _arrayDoc?.Dispose();
    }
}

/// <summary>
/// A single JSON row. Reads an element as its schema type on demand.
/// </summary>
internal sealed class JsonRow : IRow
{
    private readonly JsonElement _element;
    private readonly JsonOptions _options;

    public JsonRow(ISchema schema, JsonElement element, JsonOptions options)
    {
        Schema = schema;
        _element = element;
        _options = options;
    }

    public ISchema Schema { get; }

    public T GetValue<T>(string columnName) where T : allows ref struct
    {
        var type = ColumnType(columnName) ?? throw RowValue.MissingColumn(columnName);
        bool found = TryFind(_element, ResolvePropertyPath(columnName), out var element);
        if (TryRead<T>(found, element, type, out var value))
            return value;
        if (!found)
            throw MissingValue.Unreadable<T>(_options.MissingValuePolicy, columnName);
        throw new InvalidCastException(
            $"Column '{columnName}' holds the JSON {element.ValueKind} {element.GetRawText()} in a column of type " +
            $"{type.Name}, which cannot be read as {typeof(T).Name}.");
    }

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
    {
        value = default!;
        return ColumnType(columnName) is { } type
            && TryRead(TryFind(_element, ResolvePropertyPath(columnName), out var element), element, type, out value);
    }

    private Type? ColumnType(string columnName) => Schema.FindByName(columnName)?.Type.ClrType;

    private bool TryRead<T>(bool found, JsonElement element, Type type, out T value) where T : allows ref struct
    {
        if (!found)
            return MissingValue.TryRead(_options.MissingValuePolicy, type, out value);
        if (TryParse(element, type, out var parsed))
            return RowValue.TryConvert(parsed, out value);
        value = default!;
        return false;
    }

    /// <summary>
    /// Finds the value at a flattened path. False if it is null or absent. A dot may separate two levels or be
    /// part of a property's own name.
    /// </summary>
    internal static bool TryFind(JsonElement parent, string path, out JsonElement element)
    {
        element = default;
        if (parent.ValueKind != JsonValueKind.Object)
            return false;
        if (parent.TryGetProperty(path, out element))
            return element.ValueKind != JsonValueKind.Null;

        for (int dot = path.IndexOf('.'); dot >= 0; dot = path.IndexOf('.', dot + 1))
        {
            if (parent.TryGetProperty(path[..dot], out var child) && TryFind(child, path[(dot + 1)..], out element))
                return true;
        }
        return false;
    }

    private string ResolvePropertyPath(string columnName)
    {
        if (_options.PropertyMapping is not null)
        {
            foreach (var (jsonPath, mapped) in _options.PropertyMapping)
            {
                if (mapped == columnName) return jsonPath;
            }
        }
        return columnName;
    }

    private static bool TryParse(JsonElement element, Type type, out object? value)
    {
        value = null;
        bool isNumber = element.ValueKind == JsonValueKind.Number;
        if (type == typeof(string)) value = element.ToString();
        else if (type == typeof(int)) { if (isNumber && element.TryGetInt32(out var v)) value = v; }
        else if (type == typeof(long)) { if (isNumber && element.TryGetInt64(out var v)) value = v; }
        else if (type == typeof(float)) { if (isNumber && element.TryGetSingle(out var v)) value = v; }
        else if (type == typeof(double)) { if (isNumber && element.TryGetDouble(out var v)) value = v; }
        else if (type == typeof(bool)) { if (element.ValueKind is JsonValueKind.True or JsonValueKind.False) value = element.GetBoolean(); }
        else value = TextValue.ParseOther(element.ToString(), type);
        return value is not null;
    }
}
