namespace HPD.ML.Core;

using System.Security.Cryptography;
using System.Text;
using HPD.ML.Abstractions;

/// <summary>
/// The sizes that decide how training data is shuffled and what of it is kept. The first two change the order of
/// training, so they are constants: they depend on nothing about the machine. The tests change them.
/// </summary>
internal sealed record PassLimits
{
    private static readonly AsyncLocal<PassLimits?> Override = new();

    public static PassLimits Current
    {
        get => Override.Value ?? new();
        set => Override.Value = value;
    }

    /// <summary>Data of up to this many rows, and <see cref="ShuffleBytes"/>, is shuffled fully.</summary>
    public long ShuffleRows { get; init; } = 1_000_000;

    /// <summary>Larger data is shuffled in blocks and mixed within a window of at most these rows and bytes.</summary>
    public long ShuffleBytes { get; init; } = 256 << 20;

    /// <summary>
    /// The most pool memory that computed rows are kept in; more are computed again in every pass. Null keeps up to a
    /// quarter of the pool's budget. It never changes what is read.
    /// </summary>
    public long? CacheBytes { get; init; }

    /// <summary>
    /// The most bytes of rows that a classical learner holds in arrays; more are read again in every pass. Null holds
    /// up to half of the pool's budget. It never changes what is learned.
    /// </summary>
    public long? HeldBytes { get; init; }

    /// <summary>
    /// The most bytes for what is worked out of rows that are not held: counts for exact quantiles, and a model of
    /// DBSCAN. Null takes a quarter of the pool's budget. It never changes what is learned.
    /// </summary>
    public long? WorkBytes { get; init; }
}

/// <summary>
/// What a learner reads its training data through. Its first pass reads all rows once, in their order: it lets the
/// learner check them, runs the learner's totals, counts them, and fingerprints their values if asked. Later passes give
/// them shuffled or in their order. Rows that are costly to compute are kept in memory where they fit and computed again
/// where they do not, with the same batches either way.
/// </summary>
/// <remarks>
/// A stream, which cannot be read in another order, is read into memory first, which spills to disk when the pool is
/// short of it.
/// </remarks>
internal sealed class TrainingPasses : IDisposable
{
    private readonly BatchPool _pool;
    private readonly PlanBlocks _blocks;
    private readonly SpillTable? _spill;

    private TrainingPasses(BatchPool pool, PlanBlocks blocks, SpillTable? spill)
        => (_pool, _blocks, _spill) = (pool, blocks, spill);

    /// <summary>The number of rows.</summary>
    public long Rows { get; private set; }

    /// <summary>The rows within which a shuffled pass mixes, or null where it shuffles them all.</summary>
    public long? Window { get; private set; }

    /// <summary>A hash of every value that <c>fingerprint</c> gave, with the number of rows; null if there was none.</summary>
    public string? Values { get; private set; }

    /// <summary>
    /// A hash of the plan (its steps and columns) and of what decides the order of a shuffled pass: the number of the
    /// sources' rows, and where there is a window, the window, the source's identity and its blocks.
    /// </summary>
    public string Layout { get; private set; } = "";

    /// <summary>How many bytes of computed rows are kept.</summary>
    internal long KeptBytes => _blocks.HeldBytes;

    /// <param name="columns">The columns that the passes give.</param>
    /// <param name="check">Called in the first pass with each batch, in order; it throws for rows that cannot be learned from.</param>
    /// <param name="totals">What the first pass gathers.</param>
    /// <param name="fingerprint">Adds the values of a batch to the fingerprint, after <paramref name="check"/>.</param>
    public static TrainingPasses Read(
        IDataHandle data, IReadOnlyList<string> columns, Action<ColumnBatch>? check = null,
        IReadOnlyList<IAggregator>? totals = null, Action<ColumnBatch, IncrementalHash>? fingerprint = null,
        BatchPool? pool = null, CancellationToken ct = default)
    {
        pool ??= BatchPool.Shared;
        var plan = new SelectNode(data, columns);
        Prepare(plan, pool, ct);
        var blocks = PlanBlocks.TryOf(plan);
        SpillTable? spill = null;
        TrainingPasses? passes = null;
        try
        {
            if (blocks is null)
            {
                spill = Held(plan, pool, ct);
                blocks = PlanBlocks.TryOf(spill)!;
            }
            passes = new(pool, blocks, spill);
            passes.First(PlanText.Whole(plan), check, totals ?? [], fingerprint, ct).GetAwaiter().GetResult();
            return passes;
        }
        catch
        {
            passes?.Dispose();
            spill?.Dispose();
            blocks?.Dispose();
            throw;
        }
    }

    internal static void Prepare(PlanNode node, BatchPool pool, CancellationToken ct)
    {
        while (node is StepNode step)
            node = step.Input;
        if (node is OperatorNode operation)
            operation.PreparedAsync(pool, ct).AsTask().GetAwaiter().GetResult();
        else if (node is ConcatNode concat)
            foreach (var source in concat.Sources)
                Prepare(PlanNode.Of(source), pool, ct);
    }

    // Read in batches of one size, so that the blocks, and with them the order, do not depend on how a stream comes.
    internal static SpillTable Held(PlanNode plan, BatchPool pool, CancellationToken ct)
    {
        var spill = new SpillTable(plan.Schema, plan.StampIdentity(), pool);
        try
        {
            Add().GetAwaiter().GetResult();
            return spill;
        }
        catch
        {
            spill.Dispose();
            throw;
        }

        async Task Add()
        {
            await using var reader = plan.Read(new() { Pool = pool });
            while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
                spill.Add(batch);
        }
    }

    private async Task First(
        string plan, Action<ColumnBatch>? check, IReadOnlyList<IAggregator> totals,
        Action<ColumnBatch, IncrementalHash>? fingerprint, CancellationToken ct)
    {
        var limits = PassLimits.Current;
        long most = limits.CacheBytes ?? _pool.Budget / 4;
        // What is at hand anyway is not kept twice.
        if (_spill is null && !_blocks.IsImmediate)
            _blocks.Keep(most, _pool);
        int[] columns = [.. Enumerable.Range(0, _blocks.Schema.Count)];
        // One block alone first; then as many at once as there are cores and plenty of room for, with what reading
        // takes beside its result. So a tight budget is not run short by the number of cores.
        int cores = _blocks.IsImmediate ? 1 : Math.Clamp(Environment.ProcessorCount, 1, 32), ahead = 1;
        using var hash = fingerprint is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var loading = new Queue<(int Block, Task<(ColumnBatch Batch, int[]? Kept)> Task)>();
        long rows = 0, bytes = 0;
        try
        {
            for (int block = 0, next = 0; block < _blocks.BlockCount; block++)
            {
                ct.ThrowIfCancellationRequested();
                for (; next < _blocks.BlockCount && loading.Count < ahead; next++)
                {
                    int at = next;
                    loading.Enqueue((at, ahead == 1 ? Load(at) : Task.Run(() => Load(at), ct)));
                }
                var (_, task) = loading.Dequeue();
                ColumnBatch batch;
                try
                {
                    (batch, _) = await task.ConfigureAwait(false);
                }
                // Several read at once may not fit where one does.
                catch (MemoryBudgetException) when (loading.Count > 0)
                {
                    cores = ahead = 1;
                    await Drop().ConfigureAwait(false);
                    next = block + 1;
                    (batch, _) = await Load(block).ConfigureAwait(false);
                }
                using (batch)
                {
                    check?.Invoke(batch);
                    if (hash is not null)
                        fingerprint!(batch, hash);
                    foreach (var total in totals)
                        total.Update(batch);
                    rows += batch.Rows;
                    long size = Bytes(batch);
                    bytes += size;
                    ahead = (int)Math.Clamp((_pool.Budget - _pool.Used) / (8 * Math.Max(size, 1)), 1, cores);
                }
            }
        }
        finally
        {
            await Drop().ConfigureAwait(false);
        }

        Rows = rows;
        // Counted in the source's rows, of which filtered ones take their places in the order too.
        long source = _blocks.BlockStart(_blocks.BlockCount);
        Window = source <= limits.ShuffleRows && bytes <= limits.ShuffleBytes ? null
            : Math.Clamp((long)(limits.ShuffleBytes / Math.Max((double)bytes / Math.Max(source, 1), 1)), 1,
                Math.Max(limits.ShuffleRows, 1));
        // All rows are shuffled alike however they are in blocks; where there is a window, the blocks are shuffled.
        if (Window is null)
            _blocks.OrderByRowsAlone();
        if (hash is not null)
            Values = $"{rows} rows, {Convert.ToHexString(hash.GetHashAndReset())}";

        var layout = new StringBuilder(plan).Append('|').Append(_blocks.Identity).Append('|').Append(Window ?? 0);
        for (int block = Window is null ? _blocks.BlockCount : 0; block <= _blocks.BlockCount; block++)
            layout.Append('|').Append(_blocks.BlockStart(block));
        Layout = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(layout.ToString())));

        Task<(ColumnBatch, int[]?)> Load(int block) => _blocks.ReadKeptAsync(block, columns, [], _pool, ct).AsTask();

        async Task Drop()
        {
            while (loading.TryDequeue(out var one))
            {
                await ((Task)one.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (one.Task.IsCompletedSuccessfully)
                    one.Task.Result.Batch.Dispose();
            }
        }
    }

    private static long Bytes(ColumnBatch batch)
    {
        long sum = 0;
        for (int c = 0; c < batch.Schema.Count; c++)
            if (ColumnData.FixedRowBytes(batch.Schema[c].Type) is { } width)
                sum += width * batch.Rows;
            else
                for (int row = 0; row < batch.Rows; row++)
                    sum += batch[c].RowBytes(row);
        return sum;
    }

    /// <summary>
    /// A pass over the rows in a random order, which the seed decides, with the data and nothing else: in batches of
    /// <paramref name="batchRows"/>, the last may be smaller. Read it with <see cref="Next"/>.
    /// </summary>
    /// <param name="from">Where an earlier such pass was, to go on from there.</param>
    /// <param name="columns">Fewer columns, for a pass that has the values of the others already; the order is the same.</param>
    public PlanReader Shuffled(int seed, int batchRows, ReadPosition? from = null, IReadOnlyList<string>? columns = null)
        => Open(batchRows, Window is { } window ? Order.Shuffled(seed, 0, checked((int)window)) : Order.FullShuffle(seed), from, columns);

    /// <summary>A pass over the rows in their own order.</summary>
    public PlanReader Stored(int batchRows) => Open(batchRows, Order.Stored, null);

    /// <summary>A pass over the rows in their own order, which hands each batch to <paramref name="work"/>.</summary>
    public void Each(Action<ColumnBatch> work, CancellationToken ct = default)
    {
        var reader = Stored(65_536);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var batch = reader.NextAsync(ct).AsTask().GetAwaiter().GetResult();
                if (batch is null)
                    return;
                work(batch);
            }
        }
        finally
        {
            reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private PlanReader Open(int batchRows, Order order, ReadPosition? from, IReadOnlyList<string>? columns = null)
        => (PlanReader)_blocks.Read(new() { Order = order, BatchRows = batchRows, BatchBytes = long.MaxValue, From = from, Pool = _pool, Columns = columns });

    /// <summary>Where the rows of the next batch of a pass are, or null at its end. They last until the next call.</summary>
    public PlanReader.PlacedRows? Next(PlanReader reader, CancellationToken ct = default)
    {
        try
        {
            var next = reader.NextPlacesAsync(ct);
            return next.IsCompletedSuccessfully ? next.Result : next.AsTask().GetAwaiter().GetResult();
        }
        catch (MemoryBudgetException error)
        {
            throw new MemoryBudgetException(
                $"The training data is shuffled within a window of {Window ?? Rows:N0} rows, which does not fit the memory budget " +
                $"of {_pool.Budget:N0} bytes. Raise BatchPool.Shared.Budget. {error.Message}");
        }
    }

    public void Dispose()
    {
        _blocks.Dispose();
        _spill?.Dispose();
    }
}
