namespace HPD.ML.DataSources;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Lazy IDataHandle backed by a CSV file.
/// Schema is inferred on construction, by reading the file once (see <see cref="CsvOptions.InferenceScanRows"/>).
/// Data streams lazily via cursor — file is not loaded into memory.
/// </summary>
public sealed class CsvDataHandle : IDataHandle
{
    private readonly string _path;
    private readonly CsvOptions _options;
    private readonly Schema _schema;

    private CsvDataHandle(string path, CsvOptions options, Schema schema)
    {
        _path = path;
        _options = options;
        _schema = schema;
    }

    public ISchema Schema => _schema;
    public long? RowCount => null;
    public OrderingPolicy Ordering => OrderingPolicy.StrictlyOrdered;
    public MaterializationCapabilities Capabilities => MaterializationCapabilities.CursorOnly;

    /// <summary>Create with schema inference from the file.</summary>
    public static CsvDataHandle Create(string path, CsvOptions? options = null)
    {
        options ??= new CsvOptions();
        return new CsvDataHandle(path, options, InferSchema(path, options));
    }

    /// <summary>Create with an explicit schema (no inference).</summary>
    public static CsvDataHandle Create(string path, Schema schema, CsvOptions? options = null)
    {
        options ??= new CsvOptions();
        return new CsvDataHandle(path, options, schema);
    }

    public IRowCursor GetCursor(IEnumerable<string> columnsNeeded)
        => new CsvCursor(_path, _schema, _options, columnsNeeded.ToHashSet());

    public IDataHandle Materialize()
    {
        var columns = new Dictionary<string, List<object>>();
        foreach (var col in _schema.Columns)
            columns[col.Name] = [];

        using var cursor = GetCursor(_schema.Columns.Select(c => c.Name));
        while (cursor.MoveNext())
        {
            foreach (var col in _schema.Columns)
                columns[col.Name].Add(cursor.Current.GetValue<object>(col.Name));
        }

        var arrays = new Dictionary<string, Array>();
        foreach (var col in _schema.Columns)
        {
            var list = columns[col.Name];
            var array = Array.CreateInstance(col.Type.ClrType, list.Count);
            for (int i = 0; i < list.Count; i++)
                array.SetValue(list[i], i);
            arrays[col.Name] = array;
        }

        return new InMemoryDataHandle(_schema, arrays);
    }

    public async IAsyncEnumerable<IRow> StreamRows(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var cursor = GetCursor(_schema.Columns.Select(c => c.Name));
        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            yield return cursor.Current;
        }
    }

    public bool TryGetColumnBatch<T>(
        string columnName, int startRow, int rowCount,
        out ReadOnlyTensorSpan<T> batch) where T : unmanaged, INumber<T>
    {
        batch = default;
        return false; // CSV is cursor-based; materialize first for batch access
    }

    // ── Schema Inference ───────────────────────────────────────────

    /// <summary>
    /// The lines that hold the rows a cursor returns, read one at a time. The header must have been read.
    /// </summary>
    internal static IEnumerable<string> ReadRowLines(TextReader reader, CsvOptions options)
    {
        int skipped = 0, read = 0;
        while (!(read >= options.MaxRows) && reader.ReadLine() is { } line)
        {
            if (options.CommentPrefix is { } prefix && line.StartsWith(prefix))
                continue;

            if (skipped < options.SkipRows)
            {
                skipped++;
                continue;
            }

            read++;
            yield return line;
        }
    }

    private static Schema InferSchema(string path, CsvOptions options)
    {
        using var reader = new StreamReader(path, options.Encoding);
        string[]? names = null;
        if (options.HasHeader)
            names = ParseLine(
                reader.ReadLine() ?? throw new InvalidOperationException("CSV file is empty."),
                options.Separator, options.Quote);

        var lines = ReadRowLines(reader, options);
        if (options.InferenceScanRows > 0)
            lines = lines.Take(options.InferenceScanRows);

        Type?[] types = [];    // null until a field decides
        bool[] hasMissing = [];
        List<int> undecided = []; // the columns another row can still change
        if (names is not null)
            Start(names);

        foreach (var line in lines)
        {
            var fields = ParseLine(line, options.Separator, options.Quote);
            if (names is null)
                Start(names = [.. Enumerable.Range(0, fields.Length).Select(i => $"Column{i}")]);

            for (int u = undecided.Count - 1; u >= 0; u--)
            {
                int column = undecided[u];
                var field = column < fields.Length ? fields[column].AsSpan().Trim() : [];
                if (field.IsEmpty)
                {
                    hasMissing[column] = true;
                    continue;
                }

                types[column] = WidenType(types[column], field);
                if (types[column] == typeof(string))
                    undecided.RemoveAt(u);
            }

            if (undecided.Count == 0)
                break;
        }

        if (names is null)
            throw new InvalidOperationException("The CSV file has no row to take its columns from.");

        var builder = new SchemaBuilder();
        for (int i = 0; i < names.Length; i++)
            builder.AddColumn(names[i], new FieldType(MissingValue.ColumnType(options.MissingValuePolicy, types[i], hasMissing[i])));
        return builder.Build();

        void Start(string[] columns)
        {
            types = new Type?[columns.Length];
            hasMissing = new bool[columns.Length];
            for (int i = 0; i < columns.Length; i++)
            {
                if (options.TypeHints?.TryGetValue(columns[i], out var hinted) == true)
                    types[i] = hinted;
                else
                    undecided.Add(i);
            }
        }
    }

    /// <summary>
    /// The narrowest type that can read the text and everything read before it. Numbers widen from int to
    /// long to double; any other mix is text.
    /// </summary>
    private static Type WidenType(Type? current, ReadOnlySpan<char> text)
    {
        if ((current is null || current == typeof(int)) && int.TryParse(text, out _))
            return typeof(int);
        if ((current is null || current == typeof(int) || current == typeof(long)) && long.TryParse(text, out _))
            return typeof(long);
        if (current != typeof(bool) && double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _))
            return typeof(double);
        if ((current is null || current == typeof(bool)) && bool.TryParse(text, out _))
            return typeof(bool);
        return typeof(string);
    }

    /// <summary>Parse a single CSV line respecting quotes.</summary>
    internal static string[] ParseLine(string line, char separator, char quote)
    {
        var fields = new List<string>();
        int i = 0;

        while (i < line.Length)
        {
            if (line[i] == quote)
            {
                // Quoted field
                i++; // skip opening quote
                var field = new System.Text.StringBuilder();
                while (i < line.Length)
                {
                    if (line[i] == quote)
                    {
                        if (i + 1 < line.Length && line[i + 1] == quote)
                        {
                            field.Append(quote);
                            i += 2;
                        }
                        else
                        {
                            i++; // skip closing quote
                            break;
                        }
                    }
                    else
                    {
                        field.Append(line[i]);
                        i++;
                    }
                }
                fields.Add(field.ToString());
                if (i < line.Length && line[i] == separator) i++;
            }
            else
            {
                // Unquoted field
                int start = i;
                while (i < line.Length && line[i] != separator) i++;
                fields.Add(line[start..i]);
                if (i < line.Length) i++; // skip separator
            }
        }

        // Trailing separator means one more empty field
        if (line.Length > 0 && line[^1] == separator)
            fields.Add("");

        return fields.ToArray();
    }
}
