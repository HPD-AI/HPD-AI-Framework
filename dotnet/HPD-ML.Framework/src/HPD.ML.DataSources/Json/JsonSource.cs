namespace HPD.ML.DataSources;

using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HPD.ML.Abstractions;

/// <summary>
/// A JSON Lines file, or a file with one JSON array, as batches of typed columns. A property that is null or absent is
/// missing. An array file is held in memory as a whole.
/// </summary>
public sealed class JsonSource : TextFileSource
{
    private readonly JsonOptions _options;
    private readonly bool _lines;
    private List<(long Start, long End)>? _elements;    // of an array file
    private DataSchema _schema = new();
    private string[] _paths = [];                       // the property of each column

    private JsonSource(string path, JsonOptions options, bool lines) : base(path, options.Encoding, keep: !lines)
        => (_options, _lines) = (options, lines);

    public override DataSchema Schema => _schema;

    internal override string Settings
        => FormattableString.Invariant(
            $"{_lines} {_options.InferenceScanRows} {_options.MissingValuePolicy} {_options.MaxFlattenDepth} {_options.Encoding.CodePage} ")
        + string.Concat((_options.PropertyMapping ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key.Length}:{p.Key}{p.Value.Length}:{p.Value}"));

    public static JsonSource Open(string path, JsonOptions? options = null)
    {
        options ??= new();
        var source = new JsonSource(path, options, options.IsJsonLines ?? !StartsAnArray(path, options.Encoding));
        if (source._lines)
            source.IndexLines();
        else
            source.IndexArray();
        source.Infer();
        return source;
    }

    private static bool StartsAnArray(string path, Encoding encoding)
    {
        using var reader = new StreamReader(path, encoding);
        int first;
        do
            first = reader.Read();
        while (first >= 0 && char.IsWhiteSpace((char)first));
        return first == '[';
    }

    private void IndexLines()
    {
        using var stream = Open();
        var offsets = new List<long>();
        long records = 0, at = 0, line = 0, after = 0;
        bool blank = true;
        var buffer = new byte[1 << 16];
        int read;
        if (stream.ReadAtLeast(buffer.AsSpan(0, 3), 3, throwOnEndOfStream: false) == 3 && buffer.AsSpan(0, 3).SequenceEqual(Encoding.UTF8.Preamble))
            at = line = 3;
        stream.Position = at;

        void EndLine(long end)
        {
            if (!blank)
            {
                if (records++ % BlockRows == 0)
                    offsets.Add(line);
                after = end;
            }
            (line, blank) = (end, true);
        }

        while ((read = stream.Read(buffer)) > 0)
            foreach (byte b in buffer.AsSpan(0, read))
            {
                at++;
                if (b == '\n')
                    EndLine(at);
                else if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r'))
                    blank = false;
            }
        EndLine(at);

        offsets.Add(after);
        Offsets = [.. offsets];
        Records = records;
    }

    private void IndexArray()
    {
        var (all, length) = ReadAll();
        int skip = all.AsSpan(0, length).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        var reader = new Utf8JsonReader(all.AsSpan(skip, length - skip));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"'{Path}' does not hold a JSON array. Set IsJsonLines if it has one object per line.");
        _elements = [];
        var offsets = new List<long>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            long start = skip + reader.TokenStartIndex;
            reader.Skip();
            if (_elements.Count % BlockRows == 0)
                offsets.Add(start);
            _elements.Add((start, skip + reader.BytesConsumed));
        }
        reader.Read();                                  // anything after the array is an error
        offsets.Add(_elements.Count > 0 ? _elements[^1].End : 0);
        Offsets = [.. offsets];
        Records = _elements.Count;

        (byte[], int) ReadAll()
        {
            using var stream = Open();
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return (bytes, bytes.Length);
        }
    }

    private delegate void Record(JsonElement record, int row);

    private void ForEachRecord(int block, Record work)
    {
        var (bytes, length) = ReadBytes(block);
        try
        {
            int rows = RowsOf(block), row = 0;
            var rest = bytes.AsMemory(0, length);
            while (row < rows)
            {
                ReadOnlyMemory<byte> text;
                if (_elements is not null)
                {
                    var (start, end) = _elements[block * BlockRows + row];
                    text = bytes.AsMemory((int)(start - Offsets[block]), (int)(end - start));
                }
                else
                {
                    int end = rest.Span.IndexOf((byte)'\n');
                    text = end < 0 ? rest : rest[..end];
                    rest = end < 0 ? default : rest[(end + 1)..];
                    if (text.Span.Trim(" \t\r"u8).IsEmpty)
                        continue;
                }

                using var document = JsonDocument.Parse(text);
                var record = document.RootElement;
                if (record.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"A JSON record must be an object, but record {BlockStart(block) + row} is {record.ValueKind}.");
                work(record, row++);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private void Infer()
    {
        var blocks = new (List<string> Names, Dictionary<string, Type?> Types)[BlockCount];
        long most = _options.InferenceScanRows > 0 ? _options.InferenceScanRows : long.MaxValue;
        try
        {
            Parallel.For(0, BlockCount, block =>
            {
                List<string> names = [];
                Dictionary<string, Type?> types = [], record = [];
                long left = most - BlockStart(block);
                ForEachRecord(block, (element, row) =>
                {
                    if (row >= left)
                        return;
                    record.Clear();
                    CollectProperties(element, record, "", _options.MaxFlattenDepth, 0);
                    foreach (var (name, type) in record)
                    {
                        if (!types.TryGetValue(name, out var known))
                            names.Add(name);
                        types[name] = Merge(known, type);
                    }
                });
                blocks[block] = (names, types);
            });
        }
        catch (AggregateException errors)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(errors.InnerExceptions[0]);
        }

        List<string> order = [];
        Dictionary<string, Type?> all = [];
        foreach (var (names, types) in blocks)
            foreach (string name in names)
            {
                if (!all.TryGetValue(name, out var known))
                    order.Add(name);
                all[name] = Merge(known, types[name]);
            }

        var fields = new List<DataField>();
        var paths = new List<string>();
        foreach (string name in order)
        {
            // An object that is null in some records is known by its flattened columns, not by a column of its own.
            if (all[name] is null && order.Any(other => other.StartsWith(name + ".", StringComparison.Ordinal)))
                continue;
            string column = _options.PropertyMapping?.GetValueOrDefault(name) ?? name;
            fields.Add(new(column, CsvSource.TypeOf(column, _options.TypeHints?.GetValueOrDefault(column) ?? all[name])));
            paths.Add(name);
        }
        _schema = new(fields);
        _paths = [.. paths];

        static Type? Merge(Type? known, Type? type)
            => known is null || type is null ? known ?? type : WidenType(known, type);
    }

    private protected override void Decode(int block, IReadOnlyList<int> columns, FieldColumn[] builders)
        => ForEachRecord(block, (record, row) =>
        {
            for (int i = 0; i < columns.Count; i++)
            {
                var field = Schema[columns[i]];
                if (!TryFind(record, _paths[columns[i]], out var value))
                {
                    if (_options.MissingValuePolicy == MissingValuePolicy.Error)
                        throw new InvalidOperationException($"Missing value in column '{field.Name}' at record {BlockStart(block) + row} of '{Path}'.");
                    builders[i].Missing();
                }
                else if (!Add(builders[i], field.Type, value))
                    throw new InvalidDataException(
                        $"Record {BlockStart(block) + row} of '{Path}' holds the JSON {value.ValueKind} {value.GetRawText()} in column " +
                        $"'{field.Name}', which is not {field.Type}. Give the column another type, or fix the file.");
            }
        });

    private static bool Add(FieldColumn column, DataType type, JsonElement value)
    {
        var raw = JsonMarshal.GetRawUtf8Value(value);
        switch (type.Kind)
        {
            case >= DataKind.Int8 and <= DataKind.Float64 when value.ValueKind != JsonValueKind.Number:
            case DataKind.Bool when value.ValueKind is not (JsonValueKind.True or JsonValueKind.False):
                return false;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            if (raw.Contains((byte)'\\'))
                return column.Add(value.GetString());
            raw = raw[1..^1];
        }
        char[]? rented = null;
        Span<char> text = raw.Length <= 256 ? stackalloc char[256] : rented = ArrayPool<char>.Shared.Rent(raw.Length);
        bool added = column.Add(text[..Encoding.UTF8.GetChars(raw, text)]);
        if (rented is not null)
            ArrayPool<char>.Shared.Return(rented);
        return added;
    }

    internal static void CollectProperties(
        JsonElement element, Dictionary<string, Type?> properties,
        string prefix, int maxDepth, int currentDepth)
    {
        foreach (var prop in element.EnumerateObject())
        {
            var name = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";

            if (prop.Value.ValueKind == JsonValueKind.Object && currentDepth < maxDepth)
            {
                CollectProperties(prop.Value, properties, name, maxDepth, currentDepth + 1);
            }
            else if (prop.Value.ValueKind == JsonValueKind.Null)
            {
                properties.TryAdd(name, null);
            }
            else
            {
                var type = prop.Value.ValueKind switch
                {
                    JsonValueKind.Number when prop.Value.TryGetInt32(out _) => typeof(int),
                    JsonValueKind.Number when prop.Value.TryGetInt64(out _) => typeof(long),
                    JsonValueKind.Number => typeof(double),
                    JsonValueKind.True or JsonValueKind.False => typeof(bool),
                    _ => typeof(string)
                };

                properties[name] = properties.GetValueOrDefault(name) is { } existing ? WidenType(existing, type) : type;
            }
        }
    }

    internal static Type WidenType(Type a, Type b)
    {
        if (a == b) return a;
        // Numbers widen from int to long to double; any other mix is text.
        if (a == typeof(string) || b == typeof(string)) return typeof(string);
        if (a == typeof(bool) || b == typeof(bool)) return typeof(string);
        if (a == typeof(double) || b == typeof(double)) return typeof(double);
        if (a == typeof(long) || b == typeof(long)) return typeof(long);
        return typeof(string);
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
}
