namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>
/// The output of a step that keeps the rows: it says which columns it computes, and from what. All others are the
/// input's own, perhaps under another name, so they are neither read nor copied to pass them on.
/// </summary>
/// <param name="input">The rows.</param>
/// <param name="schema">The columns that come out. Those that are not computed must be in the input.</param>
/// <param name="computed">The new columns. Any that is not in the schema is left out.</param>
/// <param name="renamed">The input's name of a column that has another name here.</param>
internal sealed class ColumnsDataHandle(
    IDataHandle input, ISchema schema, ComputedColumns? computed = null,
    IReadOnlyDictionary<string, string>? renamed = null) : IDataHandle, IColumnSource
{
    /// <summary>For every column that is not computed, its name in the input.</summary>
    private readonly Layout _layout = Layout.Of(schema, computed, renamed);
    private Dictionary<string, string> _kept => _layout.Kept;

    public ISchema Schema => schema;
    public long? RowCount => input.RowCount;
    public OrderingPolicy Ordering => input.Ordering;
    public MaterializationCapabilities Capabilities => MaterializationCapabilities.CursorOnly;

    /// <summary>
    /// Row by row, so that the first rows are there at once and the data need not fit in memory. If the data is in
    /// memory, some rows are computed ahead, on all cores.
    /// </summary>
    public IRowCursor GetCursor(IEnumerable<string> columnsNeeded)
    {
        string[] asked = [.. columnsNeeded.Distinct()];
        return ToCompute(asked).Length > 0 && InParts() is { } parts
            ? new AheadCursor(parts, [.. asked.Where(name => schema.FindByName(name) is not null)])
            : OneByOne(asked);
    }

    /// <summary>This handle for one pass over its rows part by part, or null if that is not possible.</summary>
    private ColumnsDataHandle? InParts()
    {
        var rows = InMemory(input);
        var columns = computed?.InParts();
        return rows is null || (columns is null && computed is not null) ? null : new(rows, schema, columns, renamed);

        static IDataHandle? InMemory(IDataHandle handle) => handle switch
        {
            InMemoryDataHandle => handle,
            ColumnsDataHandle columns => columns.InParts(),
            IRowsElsewhere elsewhere => InMemory(elsewhere.Rows),
            _ => null
        };
    }

    /// <summary>Some rows of a handle that <see cref="InParts"/> gave, with what these columns need.</summary>
    public ColumnsDataHandle Part(IReadOnlyList<string> names, long from, int count)
    {
        string[] needed = FromInput(names, ToCompute(names));
        return new(input is ColumnsDataHandle columns
            ? columns.Part(needed, from, count)
            : ((InMemoryDataHandle)input).Part(needed, from, count), schema, computed, renamed);
    }

    /// <summary>Computes each row when it is asked for.</summary>
    public IRowCursor OneByOne(string[] asked)
    {
        string[] compute = ToCompute(asked);
        var source = input.GetCursor(FromInput(asked, compute));
        return compute.Length > 0
            ? computed!.Cursor(source, schema, _kept, compute)
            : new MappedCursor(source, row => new ColumnsRow(row, schema, _kept, [], []));
    }

    public IDataHandle Materialize() => Materializer.Read(this);

    /// <summary>Whole columns at once, on all cores.</summary>
    public InMemoryDataHandle Read(IReadOnlyList<string> names, Action? beforeEachRow)
    {
        var (_, compute, from) = _layout.Plan(names, this);
        var rows = Materializer.Read(input, from, beforeEachRow);
        var columns = compute.Length > 0 ? computed!.Fill(rows, schema, compute, beforeEachRow) : new(names.Count);
        foreach (string name in names)
            if (_kept.TryGetValue(name, out var source))
                columns[name] = rows.Column(source);
        return Materializer.Create(schema, columns, rows.RowCount!.Value);
    }

    private string[] ToCompute(IEnumerable<string> asked)
        => [.. asked.Where(name => computed?.Names.Contains(name) is true && schema.FindByName(name) is not null)];

    private string[] FromInput(IEnumerable<string> asked, string[] compute)
        => [.. asked.Where(_kept.ContainsKey).Select(name => _kept[name]).Union(compute.Length > 0 ? computed!.Reads : [])];

    /// <summary>
    /// What follows from a schema and the names that a step computes: where each other column comes from, and what has
    /// to be read for the columns that are asked for. Kept with the schema, so that it is worked out once.
    /// </summary>
    private sealed class Layout
    {
        private static readonly ConditionalWeakTable<ISchema, Layout> Known = new();

        private readonly string[] _computed, _reads;
        private readonly IReadOnlyDictionary<string, string>? _renamed;
        private volatile ReadPlan? _read;

        private Layout(ISchema schema, string[] computed, string[] reads, IReadOnlyDictionary<string, string>? renamed)
        {
            _computed = computed;
            _reads = reads;
            _renamed = renamed;
            Kept = schema.Columns
                .Select(c => c.Name).Distinct().Where(name => Array.IndexOf(computed, name) < 0)
                .ToDictionary(name => name, name => renamed?.GetValueOrDefault(name) ?? name);
        }

        public Dictionary<string, string> Kept { get; }

        public static Layout Of(ISchema schema, ComputedColumns? computed, IReadOnlyDictionary<string, string>? renamed)
        {
            if (Known.TryGetValue(schema, out var known) && known.Fits(computed, renamed))
                return known;
            var layout = new Layout(
                schema, computed is null ? [] : [.. computed.Names], computed is null ? [] : [.. computed.Reads], renamed);
            Known.AddOrUpdate(schema, layout);
            return layout;
        }

        // Steps that give their input's schema back share it, so what was kept has to be checked, the columns that are
        // read to compute included.
        private bool Fits(ComputedColumns? computed, IReadOnlyDictionary<string, string>? renamed)
        {
            if (!ReferenceEquals(renamed, _renamed) || (computed?.Names.Count ?? 0) != _computed.Length
                || !(computed?.Reads ?? []).AsSpan().SequenceEqual(_reads))
                return false;
            int i = 0;
            if (computed is not null)
                foreach (string name in computed.Names)
                    if (name != _computed[i++])
                        return false;
            return true;
        }

        /// <summary>The plan for the columns asked for last, which is most often the one asked for next.</summary>
        public ReadPlan Plan(IReadOnlyList<string> names, ColumnsDataHandle handle)
        {
            if (_read is { } last && Same(last.Names, names))
                return last;
            string[] asked = [.. names];
            string[] compute = handle.ToCompute(asked);
            return _read = new(asked, compute, handle.FromInput(asked, compute));
        }

        private static bool Same(string[] a, IReadOnlyList<string> b)
        {
            if (a.Length != b.Count)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }
    }

    private sealed record ReadPlan(string[] Names, string[] Compute, string[] From);

    public async IAsyncEnumerable<IRow> StreamRows([EnumeratorCancellation] CancellationToken ct = default)
    {
        using var cursor = GetCursor(schema.Columns.Select(c => c.Name));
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
        return false;
    }
}

/// <summary>A row of a <see cref="ColumnsDataHandle"/>. A value may be a <see cref="LateValue"/>.</summary>
internal sealed class ColumnsRow(
    IRow source, ISchema schema, Dictionary<string, string> kept, string[] computed, object?[] values) : IRow
{
    public ISchema Schema => schema;

    /// <summary>True if the row surely stays as it is when its cursor goes on.</summary>
    public static bool Stays(IRow row) => row is Row || (row is ColumnsRow columns && Stays(columns.Source));

    private IRow Source => source;

    public T GetValue<T>(string columnName) where T : allows ref struct
        => kept.TryGetValue(columnName, out var name) ? source.GetValue<T>(name)
            : Array.IndexOf(computed, columnName) is >= 0 and var at ? RowValue.Convert<T>(values[at], columnName)
            : throw RowValue.MissingColumn(columnName);

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
    {
        if (kept.TryGetValue(columnName, out var name))
            return source.TryGetValue(name, out value);
        if (Array.IndexOf(computed, columnName) is >= 0 and var at)
            return RowValue.TryConvert(values[at], out value);
        value = default!;
        return false;
    }
}
