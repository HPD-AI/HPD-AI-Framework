namespace HPD.ML.Core;

using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>
/// Data that is read into memory the first time anything asks for its rows, and read from there after that. Several
/// threads may read it. A read that fails is not remembered.
/// </summary>
public sealed class CachedTable : ScanNode
{
    private readonly Lock _gate = new();
    private readonly CancellationToken _ct;
    private IDataHandle? _source;                       // dropped after the read, so that it keeps nothing alive
    private Table? _table;

    /// <param name="ct">Stops the reading.</param>
    public CachedTable(IDataHandle source, CancellationToken ct = default)
    {
        _source = source;
        _ct = ct;
        Schema = source.Schema;
    }

    public override DataSchema Schema { get; }
    public override long? RowCount
    {
        get
        {
            lock (_gate)
                return _table?.RowCount ?? _source?.RowCount;
        }
    }

    public override int BlockCount => Loaded.BlockCount;
    public override long BlockStart(int block) => Loaded.BlockStart(block);
    public override ulong Identity => Loaded.Identity;
    public override ulong? Version => Loaded.Version;
    public override int DefaultWindow => 0;
    protected internal override bool IsImmediate => true;

    /// <summary>This if it has been read, and otherwise the source, which then needs no copy.</summary>
    internal IDataHandle ReadOrSource => _source ?? this;

    private Table Loaded
    {
        get
        {
            lock (_gate)
            {
                if (_table is null)
                {
                    _table = _source!.ToTable(ct: _ct);
                    _source = null;
                }
                return _table;
            }
        }
    }

    public override ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
        => Loaded.ReadBlockAsync(block, columns, filters, pool, ct);
}

/// <summary>
/// Some rows of a table, such as one side of a split. It shares the table's memory.
/// </summary>
public sealed class TableView : ScanNode
{
    private const int BlockRows = 4096;

    private readonly ColumnBatch[] _batches;
    private readonly long[] _rows;
    private readonly ulong _identity;
    private readonly Table _table;

    /// <param name="rows">Which rows of the table, in the order to read them.</param>
    public TableView(Table table, IEnumerable<long> rows)
    {
        Schema = table.Schema;
        _table = table;
        _rows = [.. rows];
        foreach (long row in _rows)
            if (row < 0 || row >= table.RowCount)
                throw new ArgumentOutOfRangeException(nameof(rows), row, $"The table has {table.RowCount} rows.");
        _batches = [.. table.Batches];
        _identity = SeededRandom.Key([table.Identity, .. _rows.Select(r => (ulong)r)]);
    }

    /// <summary>The rows of the table that it reads, in order.</summary>
    internal IReadOnlyList<long> Rows => _rows;

    public override DataSchema Schema { get; }
    public override int BlockCount => (_rows.Length + BlockRows - 1) / BlockRows;
    public override long BlockStart(int block) => Math.Min((long)block * BlockRows, _rows.Length);
    public override ulong Identity => _identity;
    public override ulong? Version => _table.Version;
    public override int DefaultWindow => 0;
    protected internal override bool IsImmediate => true;

    public override ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        int start = (int)BlockStart(block), count = (int)BlockStart(block + 1) - start;
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        var picked = Array.ConvertAll(_batches, b => b.Pick(columns, schema));
        try
        {
            return new(ColumnBatch.Gather(picked, _rows.AsSpan(start, count), block, pool));
        }
        finally
        {
            foreach (var batch in picked)
                batch.Dispose();
        }
    }
}

/// <summary>The rows of several handles, one after another. It is a stream: read it into a table to shuffle it.</summary>
public sealed class ConcatNode : StreamNode
{
    private readonly IDataHandle[] _sources;

    public ConcatNode(params IReadOnlyList<IDataHandle> sources)
    {
        if (sources.Count == 0)
            throw new ArgumentException("At least one source required.", nameof(sources));
        _sources = [.. sources];
        foreach (var source in _sources)
            Schema.CheckSameColumns(source.Schema);
    }

    internal IReadOnlyList<IDataHandle> Sources => _sources;
    public override ulong Identity => _sources.Aggregate(Hash(nameof(ConcatNode)), (all, s) => SeededRandom.Key(all, Of(s).StampIdentity()));
    public override ulong? Version => _sources.Aggregate((ulong?)0, (all, s) => Versions(all, Of(s).StampVersion()));
    public override DataSchema Schema => _sources[0].Schema;
    public override long? RowCount => _sources.All(s => s.RowCount is not null) ? _sources.Sum(s => s.RowCount) : null;

    public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
        IReadOnlyList<int> columns, BatchPool pool, [EnumeratorCancellation] CancellationToken ct)
    {
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        foreach (var source in _sources)
        {
            await using var reader = source.Read(new() { Pool = pool });
            while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
                using (batch)
                    yield return batch.Pick(columns, schema);
        }
    }
}

/// <summary>
/// The answers of a step that carries state from row to row, such as a time series model, to the rows in their stored
/// order. Each pass starts with a state that has seen no row.
/// </summary>
public sealed class StatefulNode : StreamNode
{
    private readonly IDataHandle _input;
    private readonly IScanning _step;

    public StatefulNode(IDataHandle input, IScanning step)
    {
        _input = input;
        _step = step;
        Schema = step.GetOutputSchema(input.Schema);
    }

    internal IDataHandle Source => _input;
    public override ulong Identity => SeededRandom.Key(Of(_input).StampIdentity(), Hash(_step.GetType().FullName!));
    public override ulong? Version => Of(_input).StampVersion();
    public override DataSchema Schema { get; }
    public override long? RowCount => _input.RowCount;

    public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
        IReadOnlyList<int> columns, BatchPool pool, [EnumeratorCancellation] CancellationToken ct)
    {
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        var state = _step.Start();
        long sequence = 0;
        await using var reader = _input.Read(new() { Pool = pool });
        while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
            using (batch)
            using (var answers = state.Push(batch))
            {
                if (answers.Rows != batch.Rows)
                    throw new InvalidOperationException(
                        $"{_step.GetType().Name} gave {answers.Rows} answers to {batch.Rows} rows. It gives one to each.");
                yield return new ColumnBatch(schema, [.. columns.Select(c => answers[c].Retain())], batch.Rows,
                    sequence++, batch.Sources);
            }
    }
}

/// <summary>A delegate from a batch to a batch of as many rows. All columns are read for it.</summary>
internal sealed class MapNode(IDataHandle input, DataSchema schema, Func<ColumnBatch, ColumnBatch> map) : StepNode(input)
{
    public override DataSchema Schema => schema;

    internal override IEnumerable<int> Needs(IReadOnlyList<int> columns) => Enumerable.Range(0, Input.Schema.Count);

    internal override (ColumnBatch, int[]?) Apply(ColumnBatch batch, int[] from, int[] to, DataSchema output, BatchPool pool)
    {
        var mapped = map(batch);
        try
        {
            if (mapped.Rows != batch.Rows)
                throw new InvalidOperationException($"The step gave {mapped.Rows} rows for {batch.Rows}. It gives one for each.");
            return (Make(batch, output, Array.ConvertAll(to, c => mapped[c].Retain())), null);
        }
        finally
        {
            if (mapped != batch)
                mapped.Dispose();
        }
    }
}

internal static class BatchColumns
{
    /// <summary>Some columns of a batch by their places, as a batch of its own.</summary>
    public static ColumnBatch Pick(this ColumnBatch batch, IReadOnlyList<int> columns, DataSchema schema)
        => new(schema, [.. columns.Select(c => batch[c].Retain())], batch.Rows, batch.Sequence, batch.Sources);
}
