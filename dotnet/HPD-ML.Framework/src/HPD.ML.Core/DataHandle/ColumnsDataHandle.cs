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
    private readonly Dictionary<string, string> _kept = schema.Columns
        .Select(c => c.Name).Distinct().Where(name => computed?.Names.Contains(name) is not true)
        .ToDictionary(name => name, name => renamed?.GetValueOrDefault(name) ?? name);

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
        string[] compute = ToCompute(names);
        var rows = Materializer.Read(input, FromInput(names, compute), beforeEachRow);
        var columns = compute.Length > 0 ? computed!.Fill(rows, schema, compute, beforeEachRow) : [];
        foreach (string name in names)
            if (_kept.TryGetValue(name, out var source))
                columns[name] = rows.Column(source);
        return Materializer.Create(schema, columns, rows.RowCount!.Value);
    }

    private string[] ToCompute(IEnumerable<string> asked)
        => [.. asked.Where(name => computed?.Names.Contains(name) is true && schema.FindByName(name) is not null)];

    private string[] FromInput(IEnumerable<string> asked, string[] compute)
        => [.. asked.Where(_kept.ContainsKey).Select(name => _kept[name]).Union(compute.Length > 0 ? computed!.Reads : [])];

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
