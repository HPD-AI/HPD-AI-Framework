namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using HPD.ML.Abstractions;

/// <summary>
/// The lazy output of pipeline steps, kept in memory from the first read on. Unlike
/// <see cref="CachedDataHandle"/>, reading can be cancelled, and the source is let go once read.
/// </summary>
internal sealed class StepOutput(IDataHandle source, CancellationToken ct) : IDataHandle, IRowsElsewhere
{
    private readonly object _lock = new();
    private IDataHandle? _source = source; // dropped after the read, so that it does not keep earlier rows alive
    private InMemoryDataHandle? _rows;

    /// <summary>This handle if it has been read, and otherwise the source, which then needs no copy.</summary>
    public IDataHandle ReadOrSource => _source ?? this;

    IDataHandle IRowsElsewhere.Rows => Rows;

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
                    _rows = Materializer.Read(_source!, ct.ThrowIfCancellationRequested);
                    _source = null;
                }
                return _rows;
            }
        }
    }
}
