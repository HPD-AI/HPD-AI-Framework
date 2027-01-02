namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A plan over sources in blocks, as one source in blocks: each of its blocks is a block of a source with the plan's
/// steps applied. A block keeps the length that the source's has, so that reading this in some order gives the rows that
/// reading the plan in that order gives, whether the blocks are computed each time or kept in memory. It is what a
/// concatenation is shuffled as, and what training passes read.
/// </summary>
internal sealed class PlanBlocks : ScanNode, IDisposable
{
    private readonly List<(ScanNode Scan, List<StepNode> Steps)> _leaves;
    private readonly List<(int Leaf, int Block)> _blocks = [];
    private readonly long[] _starts;
    private ulong _identity;
    private readonly Dictionary<(int, string), Chain> _chains = [];
    private readonly Lock _gate = new();

    // Blocks that are kept, with those of their columns that have been read.
    private Held?[]? _held;
    private IDisposable? _registration;
    private long _heldBytes, _most;
    private volatile int _filled;                       // how many blocks are kept
        private readonly long? _rows;

    private PlanBlocks(PlanNode plan, List<(ScanNode, List<StepNode>)> leaves)
    {
        (Schema, _leaves, _identity, _rows) = (plan.Schema, leaves, plan.StampIdentity(), plan.RowCount);
        for (int leaf = 0; leaf < _leaves.Count; leaf++)
            for (int block = 0; block < _leaves[leaf].Scan.BlockCount; block++)
                _blocks.Add((leaf, block));
        _starts = new long[_blocks.Count + 1];
        for (int i = 0; i < _blocks.Count; i++)
        {
            var (leaf, block) = _blocks[i];
            var scan = _leaves[leaf].Scan;
            _starts[i + 1] = _starts[i] + scan.BlockStart(block + 1) - scan.BlockStart(block);
        }
    }

    /// <summary>
    /// The plan as blocks, or null if a source of it is a stream. An operator in it has been prepared.
    /// </summary>
    public static PlanBlocks? TryOf(PlanNode plan)
        => Leaves(plan) is { } leaves ? new(plan, leaves) : null;

    private static List<(ScanNode, List<StepNode>)>? Leaves(PlanNode node)
    {
        var steps = new List<StepNode>();
        for (; node is StepNode step; node = step.Input)
            steps.Add(step);
        steps.Reverse();
        switch (node)
        {
            case ScanNode scan:
                return [(scan, steps)];
            case OperatorNode operation:
                return [(operation.Prepared, steps)];
            case ConcatNode concat:
                var all = new List<(ScanNode, List<StepNode>)>();
                foreach (var source in concat.Sources)
                {
                    // An operator in a concatenation may not be prepared yet, so the whole is read as a stream.
                    var from = PlanNode.Of(source);
                    var bottom = from;
                    while (bottom.Input is { } before)
                        bottom = before;
                    if (bottom is OperatorNode || Leaves(from) is not { } leaves)
                        return null;
                    all.AddRange(leaves.Select(l => (l.Item1, l.Item2.Concat(steps).ToList())));
                }
                return all;
            default:
                return null;
        }
    }

    public override DataSchema Schema { get; }
    public override int BlockCount => _blocks.Count;
    public override long BlockStart(int block) => _starts[block];
    public override ulong Identity => _identity;

    /// <summary>
    /// For a pass that shuffles all rows: its order is then decided by the seed and the number of the sources' rows, and
    /// not by how they are in blocks, as that of the source's identity would be.
    /// </summary>
    public void OrderByRowsAlone() => _identity = 0;
    public override int DefaultWindow => _leaves[0].Scan.DefaultWindow;
    /// <summary>The plan's, which filters can make unknown, and not the blocks' length.</summary>
    public override long? RowCount => _rows;

    /// <summary>Whether reading a block computes nothing and reads no file.</summary>
    protected internal override bool IsImmediate
        => _filled == _blocks.Count || _leaves.All(l => l.Scan.IsImmediate && l.Steps.All(s => s is SelectNode));

    /// <summary>How many bytes of blocks are kept.</summary>
    internal long HeldBytes => Interlocked.Read(ref _heldBytes);

    /// <summary>
    /// From now on, what is read is kept, as long as it stays within <paramref name="most"/> bytes of the pool's
    /// memory. Past that, or when the pool is short of memory, all of it is given up and nothing more is kept.
    /// </summary>
    public void Keep(long most, BatchPool pool)
    {
        if (most <= 0)
            return;
        lock (_gate)
        {
            _most = most;
            _held = new Held?[_blocks.Count];
            _registration = pool.WhenShort(_ => Forget());
        }
    }

    /// <summary>Gives up what is kept, and says how many bytes that was.</summary>
    private long Forget()
    {
        // Asked for by the pool from any thread; nothing asks the pool while holding the lock.
        lock (_gate)
        {
            long bytes = _heldBytes;
            if (_held is not null)
                foreach (var held in _held)
                    foreach (var column in held?.Columns ?? [])
                        column?.Dispose();
            _held = null;
            _heldBytes = 0;
            _filled = 0;
            return bytes;
        }
    }

    internal override async ValueTask<(ColumnBatch Batch, int[]? Kept)> ReadKeptAsync(int block, IReadOnlyList<int> columns,
        IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        lock (_gate)
            if (_held?[block] is { } held && columns.All(c => held.Columns[c] is not null))
                return (new ColumnBatch(schema, [.. columns.Select(c => held.Columns[c]!.Retain())], held.Rows, block,
                    held.Sources), held.Kept);

        var (leaf, local) = _blocks[block];
        var chain = ChainOf(leaf, columns);
        var (batch, kept) = await _leaves[leaf].Scan.ReadKeptAsync(local, chain.SourceColumns, chain.Pushed, pool, ct).ConfigureAwait(false);
        (batch, kept) = chain.Apply(batch, kept, pool);
        using (batch)
        {
            // The steps give their columns in the source's order, and they are asked for in any.
            var given = columns.Distinct().Order().ToList();
            var result = new ColumnBatch(schema, [.. columns.Select(c => batch[given.IndexOf(c)].Retain())], batch.Rows, block,
                batch.Sources);
            TryKeep(block, columns, result, kept);
            return (result, kept);
        }
    }

    private void TryKeep(int block, IReadOnlyList<int> columns, ColumnBatch batch, int[]? kept)
    {
        lock (_gate)
        {
            if (_held is null)
                return;
            if (_held[block] is null)
                _filled++;
            var held = _held[block] ??= new(new ColumnData?[Schema.Count], batch.Rows, batch.Sources, kept);
            var memory = new HashSet<Block>();
            for (int i = 0; i < columns.Count; i++)
                if (held.Columns[columns[i]] is null)
                {
                    held.Columns[columns[i]] = batch[i].Retain();
                    batch[i].PoolMemory(memory);
                }
            _heldBytes += memory.Sum(b => (long)b.Size);
            if (_heldBytes > _most)
                Forget();
        }
    }

    private sealed record Held(ColumnData?[] Columns, int Rows, RowPositions Sources, int[]? Kept);

    private Chain ChainOf(int leaf, IReadOnlyList<int> columns)
    {
        var key = (leaf, string.Join(',', columns));
        lock (_gate)
        {
            if (!_chains.TryGetValue(key, out var chain))
                _chains[key] = chain = new(_leaves[leaf].Scan, _leaves[leaf].Steps, [.. columns.Distinct().Order()]);
            return chain;
        }
    }

    public override async ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
        => (await ReadKeptAsync(block, columns, filters, pool, ct).ConfigureAwait(false)).Batch;

    public void Dispose()
    {
        _registration?.Dispose();
        Forget();
    }
}
