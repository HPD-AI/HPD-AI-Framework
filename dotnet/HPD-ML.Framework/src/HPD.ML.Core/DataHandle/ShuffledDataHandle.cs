namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using HPD.ML.Abstractions;

/// <summary>
/// Randomized row ordering. Materializes on first access (must know all rows to shuffle).
/// </summary>
public sealed class ShuffledDataHandle : IDataHandle, IRowsElsewhere
{
    private readonly IDataHandle _source;
    private readonly int? _seed;
    private IDataHandle? _shuffled;
    private object? _shuffling;

    public ShuffledDataHandle(IDataHandle source, int? seed = null)
    {
        _source = source;
        _seed = seed;
    }

    // A shuffle that fails, such as on a read of the source, is not remembered.
    private IDataHandle Shuffled => LazyInitializer.EnsureInitialized(ref _shuffled, ref _shuffling, Shuffle);

    IDataHandle IRowsElsewhere.Rows => Shuffled;

    public ISchema Schema => _source.Schema;
    public long? RowCount => _source.RowCount;
    public OrderingPolicy Ordering => OrderingPolicy.Unordered;
    public MaterializationCapabilities Capabilities => Shuffled.Capabilities;

    public IRowCursor GetCursor(IEnumerable<string> columnsNeeded)
        => Shuffled.GetCursor(columnsNeeded);

    public IDataHandle Materialize() => Shuffled;

    public IAsyncEnumerable<IRow> StreamRows(CancellationToken ct = default)
        => Shuffled.StreamRows(ct);

    public bool TryGetColumnBatch<T>(
        string columnName, int startRow, int rowCount,
        out ReadOnlyTensorSpan<T> batch) where T : unmanaged, INumber<T>
        => Shuffled.TryGetColumnBatch(columnName, startRow, rowCount, out batch);

    private IDataHandle Shuffle()
    {
        var materialized = _source.Materialize();
        var rowCount = (int)(materialized.RowCount ?? 0);
        var rng = _seed.HasValue ? new Random(_seed.Value) : Random.Shared;
        var indices = Enumerable.Range(0, rowCount).ToArray();
        rng.Shuffle(indices);
        return new IndexedDataHandle(materialized, indices).Materialize();
    }
}
