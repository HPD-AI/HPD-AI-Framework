namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using HPD.ML.Abstractions;

/// <summary>
/// Lazily materializes an inner IDataHandle on first access.
/// Thread-safe. A read that fails is not remembered: the next access reads again.
/// </summary>
public sealed class CachedDataHandle : IDataHandle, IRowsElsewhere
{
    private readonly IDataHandle _inner;
    private IDataHandle? _materialized;
    private object? _materializing;

    public CachedDataHandle(IDataHandle inner)
    {
        _inner = inner;
    }

    private IDataHandle Materialized
        => LazyInitializer.EnsureInitialized(ref _materialized, ref _materializing, _inner.Materialize);

    IDataHandle IRowsElsewhere.Rows => Materialized;

    public ISchema Schema => _inner.Schema;
    public long? RowCount => Volatile.Read(ref _materialized) is { } read ? read.RowCount : _inner.RowCount;
    public OrderingPolicy Ordering => _inner.Ordering;

    public MaterializationCapabilities Capabilities
        => Volatile.Read(ref _materialized) is { } read ? read.Capabilities : _inner.Capabilities;

    public IRowCursor GetCursor(IEnumerable<string> columnsNeeded)
        => Materialized.GetCursor(columnsNeeded);

    public IDataHandle Materialize() => Materialized;

    public IAsyncEnumerable<IRow> StreamRows(CancellationToken ct = default)
        => Materialized.StreamRows(ct);

    public bool TryGetColumnBatch<T>(
        string columnName, int startRow, int rowCount,
        out ReadOnlyTensorSpan<T> batch) where T : unmanaged, INumber<T>
        => Materialized.TryGetColumnBatch(columnName, startRow, rowCount, out batch);
}
