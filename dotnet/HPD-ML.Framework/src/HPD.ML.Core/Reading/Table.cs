namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Data in memory as batches of one size, except the last. Dispose it: its memory returns to the pool then, and never
/// from a finalizer.
/// </summary>
public sealed class Table : ScanNode, IDisposable
{
    private const int DefaultBatchRows = 4096;

    private readonly ColumnBatch[] _batches;
    private readonly int _size;
    private readonly long _rows;
    private bool _disposed;

    private Table(DataSchema schema, ColumnBatch[] batches)
    {
        Schema = schema;
        _batches = batches;
        _size = Math.Max(batches.Length > 0 ? batches[0].Rows : 0, 1);
        _rows = batches.Sum(b => (long)b.Rows);
    }

    public override DataSchema Schema { get; }
    public IReadOnlyList<ColumnBatch> Batches => _batches;
    public override int BlockCount => _batches.Length;
    public override long BlockStart(int block) => block == _batches.Length ? _rows : (long)block * _size;
    public override int DefaultWindow => 0;
    protected internal override bool IsImmediate => true;

    /// <summary>The shape only: tables of the same columns and rows are shuffled alike, whatever their values.</summary>
    public override ulong Identity => SeededRandom.Key(
        [(ulong)_rows, (ulong)_size, .. Schema.Fields.Select(f => StreamNode.Hash(f.Name)), .. Schema.Fields.Select(f => (ulong)f.Type.Kind)]);

    /// <summary>A table of these columns, which it now owns.</summary>
    public static Table From(params ReadOnlySpan<(string Name, ColumnData Values)> columns)
    {
        var fields = new DataField[columns.Length];
        var data = new ColumnData[columns.Length];
        for (int i = 0; i < columns.Length; i++)
            (fields[i], data[i]) = (new(columns[i].Name, columns[i].Values.Type), columns[i].Values);
        var schema = new DataSchema(fields);
        using var all = new ColumnBatch(schema, data);
        var batches = new ColumnBatch[(all.Rows + DefaultBatchRows - 1L) / DefaultBatchRows];
        for (int b = 0; b < batches.Length; b++)
        {
            int start = b * DefaultBatchRows;
            batches[b] = all.Slice(start, Math.Min(DefaultBatchRows, all.Rows - start));
        }
        return new(schema, batches);
    }

    /// <summary>
    /// A table of copies of these arrays, one value for each row; null is missing. See
    /// <see cref="ColumnData.FromArray"/> for the types. Dispose it.
    /// </summary>
    public static Table From(params ReadOnlySpan<(string Name, Array Values)> columns)
    {
        var data = new (string, ColumnData)[columns.Length];
        try
        {
            for (int i = 0; i < columns.Length; i++)
                data[i] = (columns[i].Name, ColumnData.FromArray(columns[i].Values));
        }
        catch
        {
            foreach (var (_, column) in data)
                column?.Dispose();
            throw;
        }
        return From((ReadOnlySpan<(string, ColumnData)>)data);
    }

    /// <summary>
    /// A table of the rows of these batches, which it now owns. Batches of one size are kept; others are copied into
    /// batches of <paramref name="batchRows"/> rows.
    /// </summary>
    public static Table From(DataSchema schema, IEnumerable<ColumnBatch> batches, int batchRows = DefaultBatchRows, BatchPool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchRows);
        var given = new List<ColumnBatch>();
        try
        {
            foreach (var batch in batches)
            {
                given.Add(batch);
                schema.CheckSameColumns(batch.Schema);
            }
            bool even = given.Count == 0 || given.Take(given.Count - 1).All(b => b.Rows == given[0].Rows && b.Rows > 0)
                && given[^1].Rows > 0 && given[^1].Rows <= given[0].Rows;
            if (even)
                return new(schema, [.. given]);

            long rows = given.Sum(b => (long)b.Rows);
            var result = new List<ColumnBatch>();
            try
            {
                for (long start = 0; start < rows; start += batchRows)
                {
                    var indices = new long[Math.Min(batchRows, rows - start)];
                    for (int i = 0; i < indices.Length; i++)
                        indices[i] = start + i;
                    result.Add(ColumnBatch.Gather(given, indices, pool: pool));
                }
            }
            catch
            {
                result.ForEach(b => b.Dispose());
                throw;
            }
            given.ForEach(b => b.Dispose());
            return new(schema, [.. result]);
        }
        catch
        {
            given.ForEach(b => b.Dispose());
            throw;
        }
    }

    /// <summary>Any rows as one batch, in the order given; -1 gives a row of missing values.</summary>
    public ColumnBatch Gather(ReadOnlySpan<long> indices, BatchPool? pool = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ColumnBatch.Gather(_batches, indices, pool: pool);
    }

    public override ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var source = _batches[block];
        var data = new ColumnData[columns.Count];
        for (int i = 0; i < data.Length; i++)
            data[i] = source[columns[i]].Retain();
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        return new(new ColumnBatch(schema, data, source.Rows, block, source.Sources));
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var batch in _batches)
            batch.Dispose();
    }
}
