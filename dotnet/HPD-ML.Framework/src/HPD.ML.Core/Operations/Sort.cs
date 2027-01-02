namespace HPD.ML.Core;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>A column to sort by, and in which direction. A name alone sorts from low to high.</summary>
public readonly record struct SortColumn(string Name, bool Descending = false)
{
    /// <summary>The column from high to low.</summary>
    public static SortColumn Desc(string column) => new(column, true);
    public static SortColumn Desc(Expr column) => new(NameOf(column), true);

    public static implicit operator SortColumn(string column) => new(column);
    public static implicit operator SortColumn(Expr column) => new(NameOf(column));

    private static string NameOf(Expr column) => column is IColumnName named ? named.Name
        : throw new ArgumentException($"A sort is by columns, not by '{column}'. Compute it as a column first.");
}

/// <summary>Sorting, and the first rows of a sorted order.</summary>
/// <remarks>
/// <para>Rows are ordered by the first column, rows that are equal in it by the next, and so on, each from low to high or
/// from high to low. In both directions NaN comes after the numbers and missing values after that. Text goes by its bytes.
/// Rows that are equal in all of them keep their order.</para>
/// <para>The rows need not fit in memory: sorted parts are written to temporary files and merged. The result is the same
/// whatever the memory and the threads.</para>
/// </remarks>
public static class SortExtensions
{
    extension(IDataHandle data)
    {
        public IDataHandle Sort(params ReadOnlySpan<SortColumn> by) => new SortNode(data, [.. by], null);

        public IDataHandle Sort(SortColumn by) => new SortNode(data, [by], null);

        /// <summary>
        /// The first <paramref name="count"/> rows of the sorted order, or all if there are fewer. For the largest ones,
        /// sort from high to low with <see cref="SortColumn.Desc(string)"/>. It needs room for about that many rows only.
        /// </summary>
        public IDataHandle Top(long count, params ReadOnlySpan<SortColumn> by) => new SortNode(data, [.. by], count);

        public IDataHandle Top(long count, SortColumn by) => new SortNode(data, [by], count);
    }
}

internal sealed class SortNode : OperatorNode
{
    private const int BlockRows = 4096;

    private readonly SortColumn[] _by;
    private readonly long? _limit;

    public SortNode(IDataHandle data, SortColumn[] by, long? limit) : base(data)
    {
        if (by.Length == 0)
            throw new ArgumentException("A sort needs at least one column.", nameof(by));
        if (limit is { } count)
            ArgumentOutOfRangeException.ThrowIfNegative(count, "count");
        foreach (var column in by)
        {
            var type = Schema[Schema.IndexOf(column.Name)].Type;
            if (type.Kind is not (DataKind.Text or DataKind.Bytes) && (type.ByteWidth == 0
                || type.Kind is DataKind.Vector or DataKind.List or DataKind.Map or DataKind.Struct or DataKind.Sparse or DataKind.Large))
                throw new InvalidOperationException($"Column '{column.Name}' holds {type}, which has no order to sort by.");
        }
        (_by, _limit) = (by, limit);
    }

    public override DataSchema Schema => Inputs[0].Schema;

    public override long? RowCount
        => Inputs[0].RowCount is { } rows ? Math.Min(rows, _limit ?? rows) : base.RowCount;

    // Each name says its length, so that no two lists of columns read alike.
    internal override string Settings
        => $"{_limit}|{string.Concat(_by.Select(c => $"{c.Name.Length}:{c.Name}{(c.Descending ? '-' : '+')}"))}";

    protected override async ValueTask<ScanNode> PrepareAsync(BatchPool pool, CancellationToken ct)
    {
        var result = new SpillTable(Schema, pool: pool);
        try
        {
            using var sorter = new Sorter(Schema, _by, _limit ?? long.MaxValue, pool);
            await using (var reader = Inputs[0].Read(new() { Pool = pool }))
                while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
                {
                    ct.ThrowIfCancellationRequested();
                    sorter.Add(batch, ct);
                }
            await sorter.FinishAsync(result, ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gathers rows until they fill their share of the budget, then writes them sorted to a file, and at the end merges
    /// the files. Of a limit, only that many rows of each part are kept, and rows that come after the last of them are let
    /// go of as they arrive.
    /// </summary>
    private sealed class Sorter : IDisposable
    {
        private const int MostRows = 1 << 24;
        private const int Stretch = 1 << 14;            // rows that one thread makes keys of at once
        private const int MakeAgain = 1 << 11;          // rows of equal words that get new ones

        private readonly DataSchema _schema;
        private readonly SortColumn[] _by;
        private readonly long _limit;
        private readonly BatchPool _pool;
        private readonly long _share;                   // the most bytes of rows that are sorted at once
        private readonly List<ColumnBatch> _batches = [];
        private readonly MemoryReservation _memory;
        private readonly List<SpillTable> _runs = [];
        private readonly KeyStats[] _stats;             // of the rows that are held
        private readonly KeyStats[] _written;           // of the rows that are written, by which the runs are merged
        private ColumnBatch? _last;                     // the last wanted row of those sorted so far
        private long _rowBytes = 1;                     // about what a row of the runs takes
        private int _rows;
        private long _bytes, _records;

        public Sorter(DataSchema schema, SortColumn[] by, long limit, BatchPool pool)
        {
            (_schema, _by, _limit, _pool) = (schema, by, limit, pool);
            _share = Math.Max(pool.Budget / 2, 1);
            _memory = pool.Reserve();
            _stats = NewStats();
            _written = NewStats();
        }

        private KeyStats[] NewStats() => [.. _by.Select(c => new KeyStats(_schema[_schema.IndexOf(c.Name)].Type))];

        /// <summary>Takes a batch: do not use it afterwards.</summary>
        public void Add(ColumnBatch batch, CancellationToken ct)
        {
            if (batch.Rows == 0 || _limit == 0)
            {
                batch.Dispose();
                return;
            }
            if (_last is not null && Before(batch) is var kept && kept != batch)
            {
                batch.Dispose();
                if (kept is null)
                    return;
                batch = kept;
            }
            _batches.Add(batch);
            for (int c = 0; c < _by.Length; c++)
                _stats[c].Add(batch[_by[c].Name]);
            _rows += batch.Rows;

            // What is not the pool's, such as a table's memory, and the records to sort are reserved.
            var blocks = new HashSet<Block>();
            for (int c = 0; c < batch.Schema.Count; c++)
                batch[c].PoolMemory(blocks);
            long records = SortBytes() * _rows;
            long other = JoinNode.Unpooled(batch) + Math.Max(records - _records, 0);
            _records = Math.Max(records, _records);
            _bytes += blocks.Sum(b => (long)b.Size) + other;
            bool short_ = !_memory.TryGrow(other);

            if (short_ || _bytes >= _share || _pool.Budget - _pool.Used < _share / 2 || _rows >= MostRows)
                Cut(ct);
            // Of a few wanted rows, the rest is let go early.
            else if (_limit <= _rows / 2 && _rows >= 1 << 13)
                Compact(Sorted(ct));
        }

        // What sorting takes for each row: its record, the room to move it, and where it came out.
        private long SortBytes() => 2L * 8 * (new KeyLayout(_by, _stats).Words + 1) + 8;

        // The rows of a batch that come before the last wanted one: one that is equal to it came later, so does not.
        private ColumnBatch? Before(ColumnBatch batch)
        {
            var last = _last!;
            var kept = new int[batch.Rows];
            int count = 0;
            ColumnData[] here = Columns(batch), there = Columns(last);
            ColumnData first = here[0], bound = there[0];
            // Most rows are told apart by their first column, which for numbers is quick to look at.
            if (first.Type.Kind is DataKind.Float64 && !bound.IsMissing(0) && !double.IsNaN(bound.Fixed<double>()[0]))
            {
                var values = first.Fixed<double>();
                var valid = first.Validity;
                double than = bound.Fixed<double>()[0];
                bool descending = _by[0].Descending;
                for (int row = 0; row < values.Length; row++)
                    if (valid[row] && (descending ? values[row] >= than : values[row] <= than)
                        && KeyLayout.Compare(_by, 0, here, row, there, 0) < 0)
                        kept[count++] = row;
            }
            else
            {
                for (int row = 0; row < batch.Rows; row++)
                    if (KeyLayout.Compare(_by, 0, here, row, there, 0) < 0)
                        kept[count++] = row;
            }
            return count == batch.Rows ? batch : count == 0 ? null : batch.Gather(kept.AsSpan(0, count), _pool);
        }

        private ColumnData[] Columns(ColumnBatch batch) => Array.ConvertAll(_by, c => batch[c.Name]);

        public async ValueTask FinishAsync(SpillTable result, CancellationToken ct)
        {
            _last?.Dispose();
            _last = null;
            if (_runs.Count == 0)
            {
                if (_rows > 0)
                    Emit(Sorted(ct), result, BlockRows, ct);
                return;
            }
            if (_rows > 0)
                Write(Sorted(ct), ct);
            await MergeAsync(result, ct).ConfigureAwait(false);
        }

        /// <summary>Makes room: keeps only the wanted rows if they are few, and otherwise writes the sorted rows.</summary>
        private void Cut(CancellationToken ct)
        {
            var order = Sorted(ct);
            if (order.Length < _rows && (double)_bytes * order.Length / _rows <= Math.Min(_share / 2, 1 << 28)
                && _pool.Budget - _pool.Used >= _share / 2)
                Compact(order);
            else
                Write(order, ct);
        }

        /// <summary>Where the rows are, in order, as many of them as are wanted.</summary>
        private Pick[] Sorted(CancellationToken ct)
        {
            var layout = new KeyLayout(_by, _stats);
            return layout.Words switch
            {
                1 => Sorted<Record1>(layout, ct),
                2 => Sorted<Record2>(layout, ct),
                3 => Sorted<Record3>(layout, ct),
                _ => Sorted<Record4>(layout, ct)
            };
        }

        private Pick[] Sorted<T>(KeyLayout layout, CancellationToken ct) where T : unmanaged, ISortRecord
        {
            var records = GC.AllocateUninitializedArray<T>(_rows);
            // Keys are made by several threads, each for some rows of a batch.
            var stretches = new List<(int Batch, int First, int Rows, int At)>();
            int at = 0;
            for (int b = 0; b < _batches.Count; b++)
                for (int first = 0; first < _batches[b].Rows; first += Stretch)
                {
                    int some = Math.Min(Stretch, _batches[b].Rows - first);
                    stretches.Add((b, first, some, at));
                    at += some;
                }
            var options = new ParallelOptions { CancellationToken = ct };
            Parallel.For(0, stretches.Count, options, s =>
            {
                var (batch, first, rows, place) = stretches[s];
                Encode(layout, _batches[batch], first, rows, records.AsSpan(place, rows), batch);
            });

            var other = GC.AllocateUninitializedArray<T>(_rows);
            Order(records, other, 0, _rows, layout, [.. _batches.Select(Columns)], _limit, 0, ct);
            var order = new Pick[(int)Math.Min(_rows, _limit)];
            Places<T>(records, order);
            return order;
        }

        private void Encode<T>(KeyLayout layout, ColumnBatch batch, int first, int rows, Span<T> records, int number)
            where T : unmanaged, ISortRecord
        {
            int stride = T.Words + 1;
            records.Clear();
            var words = MemoryMarshal.Cast<T, ulong>(records);
            layout.Encode(Columns(batch), first, rows, words, stride);
            for (int row = 0; row < rows; row++)
                words[row * stride + T.Words] = (ulong)number << 32 | (uint)(first + row);
        }

        private static void Places<T>(ReadOnlySpan<T> records, Span<Pick> into) where T : unmanaged, ISortRecord
        {
            var words = MemoryMarshal.Cast<T, ulong>(records);
            for (int i = 0; i < into.Length; i++)
            {
                ulong place = words[i * (T.Words + 1) + T.Words];
                into[i] = new((int)(place >> 32), (int)(uint)place);
            }
        }

        // Sorts records by their words. Where the words do not hold the whole keys, rows of equal words are sorted on:
        // a large number of them by new words made from what these rows alone hold, such as the part of a text past what
        // they all begin with, and a few by comparing them.
        private void Order<T>(T[] records, T[] other, int low, int count, KeyLayout layout, List<ColumnData[]> columns,
            long limit, int depth, CancellationToken ct) where T : unmanaged, ISortRecord
        {
            RecordSort<T>.Sort(records, other, low, count, limit, ct);
            if (layout.Exact)
                return;
            var equal = new List<(int Low, int Count)>();
            for (int first = low, i = low + 1; i <= low + count && first < limit; i++)
                if (i == low + count || RecordSort<T>.Compare(records[first], records[i], null) != 0)
                {
                    if (i - first > 1)
                        equal.Add((first, i - first));
                    first = i;
                }
            TieBreak tie = (left, right) => KeyLayout.Compare(_by, layout.From,
                columns[(int)(left >> 32)], (int)(uint)left, columns[(int)(right >> 32)], (int)(uint)right);
            // New words are made a few times at most: rows that they do not part are compared.
            bool Again((int Low, int Count) range) => range.Count >= MakeAgain && depth < 6;
            Parallel.ForEach(equal.Where(range => !Again(range)), new ParallelOptions { CancellationToken = ct },
                range => RecordSort<T>.Settle(records, other, range.Low, range.Count, tie, ct));
            foreach (var (first, some) in equal.Where(Again))
            {
                var next = Rekey(records, first, some, layout.From, columns, ct);
                Order(records, other, first, some, next, columns, limit, depth + 1, ct);
            }
        }

        // Makes the words of some records again, from the stats of their own rows.
        private KeyLayout Rekey<T>(T[] records, int low, int count, int from, List<ColumnData[]> columns,
            CancellationToken ct) where T : unmanaged, ISortRecord
        {
            const int Stride = 1 << 14;
            int stride = T.Words + 1, parts = (count + Stride - 1) / Stride;
            var options = new ParallelOptions { CancellationToken = ct };
            var seen = new KeyStats[parts][];
            Parallel.For(0, parts, options, p =>
            {
                var stats = NewStats();
                var words = MemoryMarshal.Cast<T, ulong>(records.AsSpan(low + p * Stride, Math.Min(Stride, count - p * Stride)));
                for (int at = T.Words; at < words.Length; at += stride)
                    for (int c = from; c < _by.Length; c++)
                        stats[c].Add(columns[(int)(words[at] >> 32)][c], (int)(uint)words[at], 1);
                seen[p] = stats;
            });
            var all = NewStats();
            foreach (var stats in seen)
                for (int c = from; c < _by.Length; c++)
                    all[c].Add(stats[c]);
            var layout = new KeyLayout(_by, all, from, T.Words);
            Parallel.For(0, parts, options, p =>
            {
                var words = MemoryMarshal.Cast<T, ulong>(records.AsSpan(low + p * Stride, Math.Min(Stride, count - p * Stride)));
                for (int at = 0; at < words.Length; at += stride)
                {
                    ulong place = words[at + T.Words];
                    var key = words.Slice(at, T.Words);
                    key.Clear();
                    layout.Encode(columns[(int)(place >> 32)], (int)(uint)place, 1, key, stride);
                }
            });
            return layout;
        }

        /// <summary>Puts the rows of an order into blocks of a table.</summary>
        private void Emit(Pick[] order, SpillTable into, int blockRows, CancellationToken ct, bool spill = false)
        {
            var rows = new ColumnBatch.Gatherer(_batches);
            int blocks = (int)((order.Length + (long)blockRows - 1) / blockRows);
            long blockBytes = (long)((double)_bytes / Math.Max(_rows, 1) * blockRows) + 1;
            Gather(rows, order, 0, blocks, blockRows, blockBytes, 0, into, spill, ct);
        }

        // Several blocks are gathered at once where there is room for them, and added in their order.
        private void Gather(ColumnBatch.Gatherer rows, Pick[] order, int start, int blocks, int blockRows, long blockBytes,
            long sequence, SpillTable into, bool spill, CancellationToken ct)
        {
            int atOnce = (int)Math.Clamp((_pool.Budget - _pool.Used) / 4 / blockBytes, 1, 16 * Environment.ProcessorCount);
            var made = new ColumnBatch?[atOnce];
            try
            {
                for (int first = 0; first < blocks; first += atOnce)
                {
                    ct.ThrowIfCancellationRequested();
                    int some = Math.Min(atOnce, blocks - first);
                    if (some == 1)
                        Make(0);
                    else
                        Parallelism.InBlocks(some, Make);
                    for (int i = 0; i < some; i++)
                    {
                        var block = made[i]!;
                        made[i] = null;
                        into.Add(block);
                        if (spill)
                            into.Spill();
                    }

                    void Make(int i)
                    {
                        int from = start + (first + i) * blockRows;
                        made[i] = rows.Gather(order.AsSpan(from, Math.Min(blockRows, order.Length - from)),
                            sequence + first + i, _pool);
                    }
                }
            }
            finally
            {
                foreach (var block in made)
                    block?.Dispose();
            }
        }

        private void Compact(Pick[] order)
        {
            var kept = new ColumnBatch.Gatherer(_batches).Gather(order, 0, _pool);
            Clear();
            _batches.Add(kept);
            _rows = kept.Rows;
            // No later row can be wanted that does not come before this one.
            if (kept.Rows == _limit)
                Last(kept, kept.Rows - 1);

            var blocks = new HashSet<Block>();
            for (int c = 0; c < kept.Schema.Count; c++)
                kept[c].PoolMemory(blocks);
            _records = SortBytes() * _rows;
            _bytes = blocks.Sum(b => (long)b.Size) + _records;
            _memory.TryGrow(_records);
        }

        private void Last(ColumnBatch batch, int row)
        {
            var last = batch.Gather([row], _pool);
            _last?.Dispose();
            _last = last;
        }

        // Blocks of a run are small where rows are wide, because a merge holds some of each run.
        private long BlockBytes => Math.Clamp(_share / 128, 1 << 14, 1 << 21);

        private void Write(Pick[] order, CancellationToken ct)
        {
            var run = new SpillTable(_schema, pool: _pool);
            _runs.Add(run);
            int blockRows = (int)Math.Clamp(BlockBytes * _rows / Math.Max(_bytes, 1), 1, BlockRows);
            _rowBytes = Math.Max(_rowBytes, _bytes / Math.Max(_rows, 1));
            Emit(order, run, blockRows, ct, spill: true);
            if (order.Length == _limit)
                Last(_batches[order[^1].Source], order[^1].Row);
            for (int c = 0; c < _by.Length; c++)
                _written[c].Add(_stats[c]);
            Clear();
        }

        private void Clear()
        {
            foreach (var batch in _batches)
                batch.Dispose();
            _batches.Clear();
            _memory.Dispose();
            (_rows, _bytes, _records) = (0, 0, 0);
        }

        /// <summary>Merges neighbouring runs until few enough are left to be merged into the result.</summary>
        private async ValueTask MergeAsync(SpillTable result, CancellationToken ct)
        {
            // Blocks of each run and their keys, and as much again for those that wait to be gathered.
            int most = (int)Math.Clamp(_share / (4 * BlockBytes), 2, 128);
            while (_runs.Count > most)
            {
                for (int first = 0; first < _runs.Count - 1; first++)
                {
                    int count = Math.Min(most, _runs.Count - first);
                    var merged = new SpillTable(_schema, pool: _pool);
                    try
                    {
                        await MergeAsync(_runs.GetRange(first, count), merged, final: false, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        merged.Dispose();
                        throw;
                    }
                    for (int i = first; i < first + count; i++)
                        _runs[i].Dispose();
                    _runs.RemoveRange(first, count);
                    _runs.Insert(first, merged);
                }
            }
            // Rows that did not fit are not kept in memory now either, which would leave the pool short at every turn.
            await MergeAsync(_runs, result, final: true, ct).ConfigureAwait(false);
        }

        private ValueTask MergeAsync(List<SpillTable> runs, SpillTable into, bool final, CancellationToken ct)
        {
            var layout = new KeyLayout(_by, _written);
            return layout.Words switch
            {
                1 => MergeAsync<Record1>(layout, runs, into, final, ct),
                2 => MergeAsync<Record2>(layout, runs, into, final, ct),
                3 => MergeAsync<Record3>(layout, runs, into, final, ct),
                _ => MergeAsync<Record4>(layout, runs, into, final, ct)
            };
        }

        /// <summary>A block of a run that is in memory, with its keys.</summary>
        private sealed class Loaded<T>
        {
            public required ColumnBatch Batch;
            public required T[] Records;
            public int Next;                            // the first row that is not given yet
        }

        private sealed class Cursor<T>(SpillTable run)
        {
            public SpillTable Run => run;
            public int Block;                           // the next one to load
            public readonly List<Loaded<T>> Held = [];
        }

        // The runs are merged many rows at a time. The rows that can go out are those that come no later than the last
        // loaded row of any run that has more on disk: no row that is still to be loaded comes before them. They are put
        // together in the order of their runs and sorted as rows in memory are, which leaves equal ones in that order.
        private async ValueTask MergeAsync<T>(KeyLayout layout, List<SpillTable> runs, SpillTable into, bool final,
            CancellationToken ct) where T : unmanaged, ISortRecord
        {
            int[] columns = [.. Enumerable.Range(0, _schema.Count)];
            var cursors = runs.Select(run => new Cursor<T>(run)).ToArray();
            var held = new List<ColumnBatch>();         // the batches that the rows of this step are in
            var pieces = new List<ColumnBatch>();       // rows of the next block that are gathered already
            var work = Array.Empty<T>();
            var other = Array.Empty<T>();
            int gathered = 0;
            long wanted = _limit, sequence = 0;
            // Runs that are merged on the way keep small blocks; the result has blocks of one size.
            int blockRows = BlockRows;
            if (!final)
                blockRows = Math.Max(1, cursors.Max(c => c.Run.BlockCount > 1 ? (int)c.Run.BlockStart(1) : BlockRows));
            // How many blocks of each run are held, so that a step has rows for several threads where there is room.
            int ahead = (int)Math.Clamp(_share / (4 * BlockBytes * runs.Count), 1, 8);
            using var keys = _pool.Reserve();
            keys.TryGrow((long)ahead * runs.Count * cursors.Max(c => c.Run.BlockCount > 1 ? (int)c.Run.BlockStart(1) : BlockRows)
                * 3 * Unsafe.SizeOf<T>());
            var heldColumns = new List<ColumnData[]>();

            try
            {
                while (wanted > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    await LoadAsync().ConfigureAwait(false);

                    // The earliest of the last loaded rows of the runs that go on.
                    Loaded<T>? bound = null;
                    int boundRun = 0;
                    for (int r = 0; r < cursors.Length; r++)
                        if (cursors[r].Block < cursors[r].Run.BlockCount)
                        {
                            var end = cursors[r].Held[^1];
                            if (bound is null || Compare(end, end.Records.Length - 1, bound) < 0)
                                (bound, boundRun) = (end, r);
                        }

                    held.Clear();
                    heldColumns.Clear();
                    int count = 0;
                    for (int r = 0; r < cursors.Length; r++)
                        foreach (var block in cursors[r].Held)
                        {
                            // Rows equal to the bound go out for the runs up to its own, whose rows arrived earlier.
                            int low = block.Next, high = block.Records.Length;
                            if (bound is not null)
                                while (low < high)
                                {
                                    int middle = (low + high) >>> 1;
                                    int order = Compare(block, middle, bound);
                                    if (order < 0 || order == 0 && r <= boundRun)
                                        low = middle + 1;
                                    else
                                        high = middle;
                                }
                            else
                                low = high;
                            int some = low - block.Next;
                            if (some > 0)
                            {
                                if (count + some > work.Length)
                                    Array.Resize(ref work, Math.Max(count + some, work.Length * 2));
                                block.Records.AsSpan(block.Next, some).CopyTo(work.AsSpan(count));
                                var words = MemoryMarshal.Cast<T, ulong>(work.AsSpan(count, some));
                                for (int i = 0; i < some; i++)
                                    words[i * (T.Words + 1) + T.Words] = (ulong)held.Count << 32 | (uint)(block.Next + i);
                                held.Add(block.Batch);
                                heldColumns.Add(Columns(block.Batch));
                                count += some;
                                block.Next = low;
                            }
                            if (low < block.Records.Length)
                                break;
                        }
                    if (count == 0)
                        break;

                    if (other.Length < work.Length)
                        other = new T[work.Length];
                    Order(work, other, 0, count, layout, heldColumns, wanted, 0, ct);
                    var step = new Pick[(int)Math.Min(count, wanted)];
                    Places<T>(work, step);
                    wanted -= step.Length;
                    Give(step);

                    foreach (var cursor in cursors)
                        while (cursor.Held.Count > 0 && cursor.Held[0].Next == cursor.Held[0].Records.Length)
                        {
                            cursor.Held[0].Batch.Dispose();
                            cursor.Held.RemoveAt(0);
                        }
                }
                Flush();
            }
            finally
            {
                foreach (var batch in pieces)
                    batch.Dispose();
                foreach (var cursor in cursors)
                    foreach (var block in cursor.Held)
                        block.Batch.Dispose();
            }

            int Compare(Loaded<T> block, int row, Loaded<T> bound)
            {
                int order = RecordSort<T>.Compare(block.Records[row], bound.Records[^1], null);
                return order != 0 || layout.Exact ? order
                    : KeyLayout.Compare(_by, layout.From, Columns(block.Batch), row, Columns(bound.Batch), bound.Records.Length - 1);
            }

            // Fills up the runs that are half read or more, several blocks at once.
            async ValueTask LoadAsync()
            {
                var loads = new List<(Cursor<T> Cursor, int Block)>();
                foreach (var cursor in cursors)
                    if (cursor.Held.Count <= ahead / 2)
                        for (int i = cursor.Held.Count; i < ahead && cursor.Block < cursor.Run.BlockCount; i++)
                            loads.Add((cursor, cursor.Block++));
                if (loads.Count == 0)
                    return;
                var made = new Loaded<T>?[loads.Count];
                try
                {
                    if (loads.Count == 1)
                        made[0] = await OneAsync(loads[0]).ConfigureAwait(false);
                    else
                        await Parallel.ForAsync(0, loads.Count, ct,
                            async (i, _) => made[i] = await OneAsync(loads[i]).ConfigureAwait(false)).ConfigureAwait(false);
                }
                catch
                {
                    foreach (var block in made)
                        block?.Batch.Dispose();
                    throw;
                }
                for (int i = 0; i < made.Length; i++)
                    loads[i].Cursor.Held.Add(made[i]!);
            }

            async ValueTask<Loaded<T>> OneAsync((Cursor<T> Cursor, int Block) load)
            {
                var batch = await load.Cursor.Run.ReadBlockAsync(load.Block, columns, [], _pool, ct).ConfigureAwait(false);
                var records = GC.AllocateUninitializedArray<T>(batch.Rows);
                Encode<T>(layout, batch, 0, batch.Rows, records, 0);
                return new() { Batch = batch, Records = records };
            }

            // The rows of a step go into blocks; what does not fill one is gathered now, since its batches are let go of.
            void Give(Pick[] step)
            {
                var rows = new ColumnBatch.Gatherer(held);
                int at = 0;
                if (gathered > 0)
                {
                    at = Math.Min(blockRows - gathered, step.Length);
                    Piece(rows, step.AsSpan(0, at));
                    if (gathered == blockRows)
                        Flush();
                }
                int whole = (step.Length - at) / blockRows;
                if (whole > 0)
                {
                    Gather(rows, step, at, whole, blockRows, _rowBytes * blockRows, sequence, into, true, ct);
                    sequence += whole;
                    at += whole * blockRows;
                }
                if (at < step.Length)
                    Piece(rows, step.AsSpan(at));
            }

            void Piece(ColumnBatch.Gatherer rows, ReadOnlySpan<Pick> picks)
            {
                pieces.Add(rows.Gather(picks, sequence, _pool));
                gathered += picks.Length;
            }

            void Flush()
            {
                if (pieces.Count == 0)
                    return;
                ColumnBatch block;
                if (pieces.Count == 1)
                    block = pieces[0];
                else
                {
                    var all = new Pick[gathered];
                    int at = 0;
                    for (int p = 0; p < pieces.Count; p++)
                        for (int row = 0; row < pieces[p].Rows; row++)
                            all[at++] = new(p, row);
                    block = new ColumnBatch.Gatherer(pieces).Gather(all, sequence, _pool);
                    foreach (var piece in pieces)
                        piece.Dispose();
                }
                pieces.Clear();
                gathered = 0;
                sequence++;
                into.Add(block);
                into.Spill();
            }
        }

        public void Dispose()
        {
            _last?.Dispose();
            Clear();
            foreach (var run in _runs)
                run.Dispose();
        }
    }
}
