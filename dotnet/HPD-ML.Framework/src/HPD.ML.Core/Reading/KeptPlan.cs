namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A plan whose rows are kept in the pool's memory as they are computed, where they fit, and computed again where they
/// do not, so that it is not computed for every pass. It reads as the plan does, in the same order. A stream is read
/// into memory the first time anything asks, which spills to disk when the pool is short of it.
/// </summary>
internal sealed class KeptPlan : ScanNode
{
    private readonly IDataHandle _source;
    private readonly Lock _gate = new();
    private readonly CancellationToken _ct;
    private readonly BatchPool _pool = BatchPool.Shared;
    private PlanBlocks? _blocks;
    private SpillTable? _spill;
    private bool _released;

    /// <param name="ct">Stops the computing, also of a reader that has no token of its own.</param>
    public KeptPlan(IDataHandle plan, CancellationToken ct)
    {
        _source = plan;
        Plan = Of(plan);
        _ct = ct;
    }

    public PlanNode Plan { get; }

    /// <summary>This if it has been read, and otherwise what it was given, which then needs nothing kept.</summary>
    public IDataHandle ReadOrSource => _blocks is null ? _source : this;

    private PlanBlocks Blocks
    {
        get
        {
            lock (_gate)
            {
                if (_blocks is not null)
                    return _blocks;
                _ct.ThrowIfCancellationRequested();
                TrainingPasses.Prepare(Plan, _pool, _ct);
                var blocks = PlanBlocks.TryOf(Plan);
                if (blocks is null)
                {
                    _spill = TrainingPasses.Held(Plan, _pool, _ct);
                    blocks = PlanBlocks.TryOf(_spill)!;
                }
                else if (!_released && !blocks.IsImmediate)
                    blocks.Keep(PassLimits.Current.CacheBytes ?? _pool.Budget / 4, _pool);
                return _blocks = blocks;
            }
        }
    }

    public override DataSchema Schema => Plan.Schema;
    public override long? RowCount => Plan.RowCount;
    public override int BlockCount => Blocks.BlockCount;
    public override long BlockStart(int block) => Blocks.BlockStart(block);
    public override ulong Identity => Plan.StampIdentity();
    public override ulong? Version => Plan.StampVersion();
    public override int DefaultWindow => Blocks.DefaultWindow;

    internal override async ValueTask<(ColumnBatch Batch, int[]? Kept)> ReadKeptAsync(int block, IReadOnlyList<int> columns,
        IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        _ct.ThrowIfCancellationRequested();
        var read = await Blocks.ReadKeptAsync(block, columns, filters, pool, ct).ConfigureAwait(false);
        if (_ct.IsCancellationRequested)
        {
            read.Batch.Dispose();
            _ct.ThrowIfCancellationRequested();
        }
        return read;
    }

    public override async ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
        => (await ReadKeptAsync(block, columns, filters, pool, ct).ConfigureAwait(false)).Batch;

    /// <summary>Gives up what is kept. It can still be read, and is then computed each time.</summary>
    public void Release()
    {
        lock (_gate)
        {
            _released = true;
            _blocks?.Dispose();
        }
    }
}
