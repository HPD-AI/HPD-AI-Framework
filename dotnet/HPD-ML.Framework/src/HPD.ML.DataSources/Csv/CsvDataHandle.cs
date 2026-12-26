namespace HPD.ML.DataSources;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Lazy IDataHandle backed by a CSV file.
/// Schema is inferred on construction, by reading the file once (see <see cref="CsvOptions.InferenceScanRows"/>).
/// A cursor reads one row at a time, so the file need not fit in memory. <see cref="Materialize"/> and learning read
/// it on all cores.
/// </summary>
public sealed class CsvDataHandle : IDataHandle, IColumnSource
{
    private readonly string _path;
    private readonly CsvOptions _options;
    private readonly Schema _schema;
    private readonly CsvLayout _layout;

    private CsvDataHandle(string path, CsvOptions options, Schema schema)
    {
        _path = path;
        _options = options;
        _schema = schema;
        _layout = new(schema);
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
        => new CsvCursor(_path, _schema, _layout, _options);

    public IDataHandle Materialize() => Materializer.Read(this);

    /// <summary>Reads whole columns on all cores.</summary>
    InMemoryDataHandle IColumnSource.Read(IReadOnlyList<string> names, Action? beforeEachRow)
    {
        int[] places = [.. names.Select(name => _layout.Find(name) is >= 0 and var at ? at : throw RowValue.MissingColumn(name))];
        // For every field, the position of its column among those asked for, or -1.
        var wanted = new int[_schema.Columns.Count];
        Array.Fill(wanted, -1);
        for (int i = 0; i < places.Length; i++)
            wanted[places[i]] = i;

        var pieces = CsvText.ReadPieces(_path, _options, _options.MaxRows, (records, most) =>
        {
            var columns = Array.ConvertAll(places, at => CsvColumn.For(_layout.Types[at], _options.MissingValuePolicy));
            long rows = 0;
            for (; rows < most && records.MoveNext(); rows++)
            {
                beforeEachRow?.Invoke();
                if (!AddRow(records.Current, columns, wanted))
                    throw Unreadable(records.Current, names);
            }
            return ((Columns: columns, Rows: rows), rows);
        });

        var arrays = new Array[names.Count];
        Parallel.For(0, arrays.Length, i => arrays[i] = CsvColumn.For(_layout.Types[places[i]], _options.MissingValuePolicy)
            .Join([.. pieces.Select(p => p.Columns[i])]));
        return Materializer.Create(_schema, names.Zip(arrays).ToDictionary(c => c.First, c => c.Second), pieces.Sum(p => p.Rows));
    }

    /// <summary>False if a field does not fit its column.</summary>
    private bool AddRow(ReadOnlySpan<char> line, CsvColumn[] columns, int[] wanted)
    {
        var fields = new CsvFields(line, _options.Separator, _options.Quote);
        int at = 0, added = 0;
        for (; added < columns.Length && at < wanted.Length && fields.MoveNext(); at++)
        {
            if (wanted[at] < 0)
                continue;
            if (!columns[wanted[at]].Add(fields.Current, fields.IsQuoted))
                return false;
            added++;
        }
        // The line is shorter than the header.
        for (; at < wanted.Length; at++)
            if (wanted[at] >= 0 && added < columns.Length && !columns[wanted[at]].AddMissing())
                return false;
        return true;
    }

    /// <summary>The error that reading the row through a cursor gives.</summary>
    private Exception Unreadable(ReadOnlySpan<char> line, IReadOnlyList<string> names)
    {
        var row = new CsvRow(_schema, _layout, CsvRow.Split(line.ToString(), _options), _options);
        try
        {
            foreach (string name in names)
                row.GetValue<object>(name);
        }
        catch (Exception error)
        {
            return error;
        }
        throw new InvalidOperationException($"The line '{line}' cannot be read.");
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

    /// <summary>What the rows so far say about the columns. A type is null until a field decides.</summary>
    private sealed record Findings(Type?[] Types, bool[] HasMissing);

    private static Schema InferSchema(string path, CsvOptions options)
    {
        var names = Names(path, options);
        bool[] isOpen = [.. names.Select(name => options.TypeHints?.ContainsKey(name) is not true)]; // another row can change it
        long? most = (options.InferenceScanRows > 0, options.MaxRows) switch
        {
            (true, { } max) => Math.Min(max, options.InferenceScanRows),
            (true, null) => options.InferenceScanRows,
            (false, var max) => max
        };

        var pieces = CsvText.ReadPieces(path, options, most, (records, mostRows) =>
        {
            var found = new Findings(new Type?[names.Length], new bool[names.Length]);
            long rows = 0;
            // All rows are looked for, also if the types are known, so that a quote that is never closed is always found.
            for (; rows < mostRows && records.MoveNext(); rows++)
            {
                if (!isOpen.Contains(true))
                    continue;
                var fields = new CsvFields(records.Current, options.Separator, options.Quote);
                for (int i = 0; i < names.Length; i++)
                {
                    bool exists = fields.MoveNext();
                    if (!Volatile.Read(ref isOpen[i]))
                        continue;
                    var field = exists ? fields.Current.Trim() : default;
                    if (field.IsEmpty)
                        found.HasMissing[i] = true;
                    else if ((found.Types[i] = WidenType(found.Types[i], field)) == typeof(string))
                        Volatile.Write(ref isOpen[i], false); // whatever the other rows hold
                }
            }
            return (found, rows);
        });

        var builder = new SchemaBuilder();
        for (int i = 0; i < names.Length; i++)
        {
            int at = i;
            var type = options.TypeHints?.GetValueOrDefault(names[i])
                ?? pieces.Select(p => p.Types[at]).Aggregate((Type?)null, WiderType);
            builder.AddColumn(names[i], new FieldType(MissingValue.ColumnType(
                options.MissingValuePolicy, type, pieces.Any(p => p.HasMissing[at]))));
        }
        return builder.Build();
    }

    private static string[] Names(string path, CsvOptions options)
    {
        using var reader = new CsvReader(path, options);
        if (options.HasHeader)
            return ParseLine(reader.Header ?? throw new InvalidOperationException("CSV file is empty."), options.Separator, options.Quote);

        if (options.MaxRows <= 0 || reader.ReadRow() is not { } line)
            throw new InvalidOperationException("The CSV file has no row to take its columns from.");
        return [.. ParseLine(line, options.Separator, options.Quote).Select((_, i) => $"Column{i}")];
    }

    /// <summary>
    /// The narrowest type that can read the text and everything read before it. Numbers widen from int to
    /// long to double; any other mix is text.
    /// </summary>
    private static Type WidenType(Type? current, ReadOnlySpan<char> text)
    {
        if ((current is null || current == typeof(int)) && CsvValue.Numbers.TryParse(text, out int _))
            return typeof(int);
        if ((current is null || current == typeof(int) || current == typeof(long)) && CsvValue.Numbers.TryParse(text, out long _))
            return typeof(long);
        if (current != typeof(bool) && double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _))
            return typeof(double);
        if ((current is null || current == typeof(bool)) && bool.TryParse(text, out _))
            return typeof(bool);
        return typeof(string);
    }

    /// <summary>The type that can read what each of two types can, where null is what no field has decided yet.</summary>
    private static Type? WiderType(Type? a, Type? b)
    {
        if (a is null || b is null || a == b)
            return a ?? b;
        int size = Math.Max(Size(a), Size(b));
        return Size(a) < 0 || Size(b) < 0 ? typeof(string) : size == 2 ? typeof(double) : typeof(long);

        static int Size(Type type) => type == typeof(int) ? 0 : type == typeof(long) ? 1 : type == typeof(double) ? 2 : -1;
    }

    /// <summary>Parse a single CSV record respecting quotes.</summary>
    internal static string[] ParseLine(string line, char separator, char quote)
    {
        var texts = new List<string>();
        var fields = new CsvFields(line, separator, quote);
        while (fields.MoveNext())
            texts.Add(fields.Current.ToString());
        return [.. texts];
    }
}
