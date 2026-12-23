namespace HPD.ML.DataSources;

using System.Diagnostics.CodeAnalysis;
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
            var stream = File.OpenRead(path);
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
                _current = new JsonRow(_schema, _currentLineDoc.RootElement, _options);
                return true;
            }
            return false;
        }

        if (_arrayElements is not null && _arrayIndex < _arrayElements.Count)
        {
            _current = new JsonRow(_schema, _arrayElements[_arrayIndex], _options);
            _arrayIndex++;
            return true;
        }

        return false;
    }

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
        if (!TryFind(columnName, out var element, out var type))
            throw RowValue.MissingColumn(columnName);
        return TryParse(element, type, out var parsed) && RowValue.TryConvert<T>(parsed, out var value)
            ? value
            : throw new InvalidCastException(
                $"Column '{columnName}' holds the JSON {element.ValueKind} {element.GetRawText()} in a column of type " +
                $"{type.Name}, which cannot be read as {typeof(T).Name}.");
    }

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
    {
        if (TryFind(columnName, out var element, out var type) && TryParse(element, type, out var parsed))
            return RowValue.TryConvert(parsed, out value);
        value = default!;
        return false;
    }

    /// <summary>Finds a column that is in the schema and present in this record.</summary>
    private bool TryFind(string columnName, out JsonElement element, [NotNullWhen(true)] out Type? type)
    {
        element = _element;
        type = Schema.FindByName(columnName)?.Type.ClrType;
        if (type is null) return false;

        foreach (var segment in ResolvePropertyPath(columnName).Split('.'))
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
                return false;
        }
        return true;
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
