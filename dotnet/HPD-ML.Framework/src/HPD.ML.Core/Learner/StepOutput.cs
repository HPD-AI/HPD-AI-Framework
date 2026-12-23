namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using HPD.ML.Abstractions;

/// <summary>
/// The lazy output of pipeline steps, kept in memory from the first read on. Every value stays exactly
/// what the source gives. (Materialize() converts to the declared type, which turns a missing int into 0
/// and fails for columns declared as vectors.)
/// </summary>
internal sealed class StepOutput(IDataHandle source, Action throwIfCancelled) : IDataHandle
{
    private readonly object _lock = new();
    private IDataHandle? _source = source; // dropped after the read, so that it does not keep earlier rows alive
    private InMemoryDataHandle? _rows;

    /// <summary>This handle if it has been read, and otherwise the source, which then needs no copy.</summary>
    public IDataHandle ReadOrSource => _source ?? this;

    public ISchema Schema { get; } = source.Schema;
    public OrderingPolicy Ordering { get; } = source.Ordering;
    public long? RowCount => _rows is { } rows ? rows.RowCount : _source?.RowCount;

    public MaterializationCapabilities Capabilities
        => MaterializationCapabilities.ColumnarAccess
         | MaterializationCapabilities.BatchAccess
         | MaterializationCapabilities.KnownDensity;

    public IRowCursor GetCursor(IEnumerable<string> columnsNeeded) => Rows.GetCursor(columnsNeeded);
    public IDataHandle Materialize() => Rows;
    public IAsyncEnumerable<IRow> StreamRows(CancellationToken ct = default) => Rows.StreamRows(ct);

    public bool TryGetColumnBatch<T>(
        string columnName, int startRow, int rowCount,
        out ReadOnlyTensorSpan<T> batch) where T : unmanaged, INumber<T>
        => Rows.TryGetColumnBatch(columnName, startRow, rowCount, out batch);

    private InMemoryDataHandle Rows
    {
        get
        {
            lock (_lock)
            {
                if (_rows is null)
                {
                    _rows = Read(_source!);
                    _source = null;
                }
                return _rows;
            }
        }
    }

    private InMemoryDataHandle Read(IDataHandle source)
    {
        var names = Schema.Columns.Select(c => c.Name).Distinct().ToArray();
        var values = names.Select(_ => new List<object?>()).ToArray();
        using (var cursor = source.GetCursor(names))
        {
            while (cursor.MoveNext())
            {
                throwIfCancelled();
                var row = cursor.Current;
                for (int i = 0; i < names.Length; i++)
                    values[i].Add(row.GetValue<object?>(names[i]));
            }
        }

        var columns = new Dictionary<string, Array>(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            columns[names[i]] = ToArray(values[i]);
            values[i] = null!;
        }
        return new InMemoryDataHandle(Schema as Schema ?? new Schema(Schema.Columns, Schema.Level), columns);
    }

    /// <summary>An array of the values' own type, or an object array if they are null or of several types.</summary>
    private static Array ToArray(List<object?> values)
    {
        var type = values.Count == 0 ? null : values[0]?.GetType();
        if (type is null || values.Exists(v => v?.GetType() != type))
            return values.ToArray();

        var array = Array.CreateInstance(type, values.Count);
        ((System.Collections.ICollection)values).CopyTo(array, 0);
        return array;
    }
}
