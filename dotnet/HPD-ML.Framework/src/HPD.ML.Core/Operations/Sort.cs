namespace HPD.ML.Core;

using System.Buffers.Binary;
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

    /// <summary>The keys of a batch, one after another.</summary>
    private readonly struct BatchKeys
    {
        private readonly byte[] _bytes;
        private readonly int[] _starts;

        public BatchKeys(ColumnBatch batch, SortColumn[] by, BatchPool pool)
        {
            using var keys = Keys.SortKeys([.. by.Select(c => (batch[c.Name], c.Descending))], pool);
            _starts = new int[keys.Length + 1];
            for (int row = 0; row < keys.Length; row++)
                _starts[row + 1] = checked(_starts[row] + keys.Utf8(row).Length);
            _bytes = new byte[_starts[^1]];
            for (int row = 0; row < keys.Length; row++)
                keys.Utf8(row).CopyTo(_bytes.AsSpan(_starts[row]));
        }

        public ReadOnlySpan<byte> this[int row] => _bytes.AsSpan(_starts[row].._starts[row + 1]);
        public long Size => _bytes.Length + _starts.Length * 4L;
    }

    /// <summary>A row of a run, with the first bytes of its key, which settle most comparisons.</summary>
    private readonly record struct Entry(ulong First, ulong Second, int Batch, int Row);

    // No two entries are equal: rows with one key come in the order in which they arrived. So the order does not depend
    // on how the work is cut.
    private readonly struct ByKey(BatchKeys[] keys) : IComparer<Entry>
    {
        public int Compare(Entry x, Entry y)
        {
            int order = x.First.CompareTo(y.First);
            if (order != 0)
                return order;
            order = x.Second.CompareTo(y.Second);
            if (order != 0)
                return order;
            order = keys[x.Batch][x.Row].SequenceCompareTo(keys[y.Batch][y.Row]);
            if (order != 0)
                return order;
            order = x.Batch.CompareTo(y.Batch);
            return order != 0 ? order : x.Row.CompareTo(y.Row);
        }
    }

    /// <summary>
    /// Gathers rows until they fill their share of the budget, then writes them sorted to a file, and at the end merges
    /// the files. Of a limit, only that many rows of each part are kept.
    /// </summary>
    private sealed class Sorter : IDisposable
    {
        private const int MostRows = 1 << 24;

        private readonly DataSchema _schema;
        private readonly SortColumn[] _by;
        private readonly long _limit;
        private readonly BatchPool _pool;
        private readonly long _share;                   // the most bytes of rows that are sorted at once
        private readonly List<ColumnBatch> _batches = [];
        private readonly List<BatchKeys> _keys = [];
        private readonly MemoryReservation _memory;
        private readonly List<SpillTable> _runs = [];
        private int _rows;
        private long _bytes;

        public Sorter(DataSchema schema, SortColumn[] by, long limit, BatchPool pool)
        {
            (_schema, _by, _limit, _pool) = (schema, by, limit, pool);
            _share = Math.Max(pool.Budget / 4, 1);
            _memory = pool.Reserve();
        }

        /// <summary>Takes a batch: do not use it afterwards.</summary>
        public void Add(ColumnBatch batch, CancellationToken ct)
        {
            if (batch.Rows == 0 || _limit == 0)
            {
                batch.Dispose();
                return;
            }
            _batches.Add(batch);
            var keys = new BatchKeys(batch, _by, _pool);
            _keys.Add(keys);
            _rows += batch.Rows;

            // What is not the pool's, such as a table's memory, the keys and the entries to sort are reserved.
            var blocks = new HashSet<Block>();
            for (int c = 0; c < batch.Schema.Count; c++)
                batch[c].PoolMemory(blocks);
            long other = JoinNode.Unpooled(batch) + keys.Size + batch.Rows * 48L;
            _bytes += blocks.Sum(b => (long)b.Size) + other;
            bool short_ = !_memory.TryGrow(other);

            if (short_ || _bytes >= _share || _pool.Budget - _pool.Used < _share / 2 || _rows >= MostRows)
                Cut(ct);
            // Of a few wanted rows, the rest is let go early.
            else if (_limit < _rows / 4 && _rows >= 1 << 16)
                Compact(Sorted(ct));
        }

        public async ValueTask FinishAsync(SpillTable result, CancellationToken ct)
        {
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

        /// <summary>The rows in order, as many of them as are wanted.</summary>
        private Entry[] Sorted(CancellationToken ct)
        {
            var entries = new Entry[_rows];
            int at = 0;
            Span<byte> first = stackalloc byte[16];
            for (int b = 0; b < _keys.Count; b++)
            {
                var keys = _keys[b];
                for (int row = 0; row < _batches[b].Rows; row++)
                {
                    var key = keys[row];
                    first.Clear();
                    key[..Math.Min(key.Length, 16)].CopyTo(first);
                    entries[at++] = new(
                        BinaryPrimitives.ReadUInt64BigEndian(first), BinaryPrimitives.ReadUInt64BigEndian(first[8..]), b, row);
                }
            }

            var compare = new ByKey([.. _keys]);
            int parts = Math.Clamp(entries.Length / 16_384, 1, Environment.ProcessorCount);
            var starts = new int[parts + 1];
            for (int p = 0; p <= parts; p++)
                starts[p] = (int)((long)entries.Length * p / parts);
            var options = new ParallelOptions { CancellationToken = ct };
            Parallel.For(0, parts, options, p => entries.AsSpan(starts[p]..starts[p + 1]).Sort(compare));

            var from = entries;
            var to = parts > 1 ? new Entry[entries.Length] : entries;
            for (int width = 1; width < parts; width *= 2)
            {
                Parallel.For(0, (parts + 2 * width - 1) / (2 * width), options, pair =>
                {
                    int low = starts[pair * 2 * width], middle = starts[Math.Min(parts, pair * 2 * width + width)],
                        high = starts[Math.Min(parts, pair * 2 * width + 2 * width)];
                    int left = low, right = middle;
                    for (int i = low; i < high; i++)
                        to[i] = right >= high || left < middle && compare.Compare(from[left], from[right]) < 0
                            ? from[left++] : from[right++];
                });
                (from, to) = (to, from);
            }
            return from.Length > _limit ? from[..(int)_limit] : from;
        }

        /// <summary>Puts the rows of an order into blocks of a table.</summary>
        private void Emit(Entry[] order, SpillTable into, int blockRows, CancellationToken ct, bool spill = false)
        {
            var starts = new long[_batches.Count];
            for (int b = 1; b < starts.Length; b++)
                starts[b] = starts[b - 1] + _batches[b - 1].Rows;
            // Several blocks are gathered at once where there is room for them, and added in their order.
            long blockBytes = (long)((double)_bytes / Math.Max(_rows, 1) * blockRows) + 1;
            int atOnce = (int)Math.Clamp((_pool.Budget - _pool.Used) / 4 / blockBytes, 1, Environment.ProcessorCount);
            var made = new ColumnBatch?[atOnce];
            int blocks = (int)((order.Length + (long)blockRows - 1) / blockRows);
            try
            {
                for (int first = 0; first < blocks; first += atOnce)
                {
                    ct.ThrowIfCancellationRequested();
                    int some = Math.Min(atOnce, blocks - first);
                    if (some == 1)
                        Make(0);
                    else
                        Parallel.For(0, some, Make);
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
                        int from = (first + i) * blockRows;
                        var places = new long[Math.Min(blockRows, order.Length - from)];
                        for (int row = 0; row < places.Length; row++)
                            places[row] = starts[order[from + row].Batch] + order[from + row].Row;
                        made[i] = ColumnBatch.Gather(_batches, places, first + i, _pool);
                    }
                }
            }
            finally
            {
                foreach (var block in made)
                    block?.Dispose();
            }
        }

        private void Compact(Entry[] order)
        {
            var starts = new long[_batches.Count];
            for (int b = 1; b < starts.Length; b++)
                starts[b] = starts[b - 1] + _batches[b - 1].Rows;
            var places = new long[order.Length];
            for (int i = 0; i < places.Length; i++)
                places[i] = starts[order[i].Batch] + order[i].Row;
            var kept = ColumnBatch.Gather(_batches, places, pool: _pool);
            Clear();
            _batches.Add(kept);
            var keys = new BatchKeys(kept, _by, _pool);
            _keys.Add(keys);
            _rows = kept.Rows;

            var blocks = new HashSet<Block>();
            for (int c = 0; c < kept.Schema.Count; c++)
                kept[c].PoolMemory(blocks);
            long other = keys.Size + _rows * 48L;
            _bytes = blocks.Sum(b => (long)b.Size) + other;
            _memory.TryGrow(other);
        }

        // Blocks of a run are small where rows are wide, because a merge holds one of each run.
        private long BlockBytes => Math.Clamp(_share / 64, 1 << 14, 1 << 21);

        private void Write(Entry[] order, CancellationToken ct)
        {
            var run = new SpillTable(_schema, pool: _pool);
            _runs.Add(run);
            int blockRows = (int)Math.Clamp(BlockBytes * _rows / Math.Max(_bytes, 1), 1, BlockRows);
            Emit(order, run, blockRows, ct, spill: true);
            Clear();
        }

        private void Clear()
        {
            foreach (var batch in _batches)
                batch.Dispose();
            _batches.Clear();
            _keys.Clear();
            _memory.Dispose();
            (_rows, _bytes) = (0, 0);
        }

        /// <summary>Merges neighbouring runs until few enough are left to be merged into the result.</summary>
        private async ValueTask MergeAsync(SpillTable result, CancellationToken ct)
        {
            // A block of each run and its keys, and as much again for those that wait to be gathered.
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

        private sealed class Cursor(SpillTable run, int number)
        {
            public SpillTable Run => run;
            public int Number => number;
            public int Block = -1, Row, Slot;
            public ColumnBatch? Batch;
            public ColumnData? Keys;
        }

        // Of equal keys, the earlier run comes first, whose rows arrived first.
        private sealed class ByHead : IComparer<Cursor>
        {
            public int Compare(Cursor? x, Cursor? y)
            {
                int order = x!.Keys!.Utf8(x.Row).SequenceCompareTo(y!.Keys!.Utf8(y.Row));
                return order != 0 ? order : x.Number.CompareTo(y.Number);
            }
        }

        private async ValueTask MergeAsync(List<SpillTable> runs, SpillTable into, bool final, CancellationToken ct)
        {
            int[] columns = [.. Enumerable.Range(0, _schema.Count)];
            var held = new List<ColumnBatch>();         // the batches that the rows of the next block are in
            var starts = new List<long>();
            var done = new List<ColumnBatch>();         // of these, those that are read through
            var pieces = new List<ColumnBatch>();       // rows of the next block that are gathered already
            int gathered = 0;
            var places = new List<long>(BlockRows);
            var cursors = runs.Select((run, i) => new Cursor(run, i)).ToArray();
            var heap = new PriorityQueue<Cursor, Cursor>(new ByHead());
            long wanted = _limit;
            int block = 0;
            // Runs that are merged on the way keep small blocks; the result has blocks of one size.
            int blockRows = BlockRows;
            if (!final)
                blockRows = Math.Max(1, cursors.Max(c => c.Run.BlockCount > 1 ? (int)c.Run.BlockStart(1) : BlockRows));

            try
            {
                foreach (var cursor in cursors)
                    if (await Load(cursor).ConfigureAwait(false))
                        heap.Enqueue(cursor, cursor);

                while (wanted > 0 && heap.Count > 0)
                {
                    var cursor = heap.Peek();
                    places.Add(starts[cursor.Slot] + cursor.Row);
                    wanted--;
                    // Taken out and put back, since its place in the heap is what it stands on now.
                    heap.Dequeue();
                    if (++cursor.Row < cursor.Batch!.Rows || await Load(cursor).ConfigureAwait(false))
                        heap.Enqueue(cursor, cursor);
                    if (gathered + places.Count == blockRows)
                        Flush();
                    // Batches that are read through are let go of, however small they are next to the next block.
                    else if (done.Count >= cursors.Length)
                        Piece();
                }
                Flush();
            }
            finally
            {
                foreach (var batch in done.Concat(pieces))
                    batch.Dispose();
                foreach (var cursor in cursors)
                {
                    cursor.Batch?.Dispose();
                    cursor.Keys?.Dispose();
                }
            }

            // The next block of a run, or false at its end.
            async ValueTask<bool> Load(Cursor cursor)
            {
                ct.ThrowIfCancellationRequested();
                if (cursor.Batch is { } old)
                {
                    done.Add(old);
                    cursor.Batch = null;
                    cursor.Keys!.Dispose();
                    cursor.Keys = null;
                }
                if (++cursor.Block >= cursor.Run.BlockCount)
                    return false;
                cursor.Batch = await cursor.Run.ReadBlockAsync(cursor.Block, columns, [], _pool, ct).ConfigureAwait(false);
                cursor.Keys = Keys.SortKeys([.. _by.Select(c => (cursor.Batch[c.Name], c.Descending))], _pool);
                cursor.Row = 0;
                Hold(cursor);
                return true;
            }

            void Hold(Cursor cursor)
            {
                cursor.Slot = held.Count;
                starts.Add(held.Count == 0 ? 0 : starts[^1] + held[^1].Rows);
                held.Add(cursor.Batch!);
            }

            void Flush()
            {
                Piece();
                if (pieces.Count == 0)
                    return;
                ColumnBatch whole;
                if (pieces.Count == 1)
                    whole = pieces[0];
                else
                {
                    var all = new long[gathered];
                    for (int i = 0; i < all.Length; i++)
                        all[i] = i;
                    whole = ColumnBatch.Gather(pieces, all, block, _pool);
                    foreach (var piece in pieces)
                        piece.Dispose();
                }
                pieces.Clear();
                gathered = 0;
                block++;
                into.Add(whole);
                into.Spill();
            }

            void Piece()
            {
                if (places.Count > 0)
                {
                    pieces.Add(ColumnBatch.Gather(held, CollectionsMarshal.AsSpan(places), block, _pool));
                    gathered += places.Count;
                    places.Clear();
                }
                foreach (var batch in done)
                    batch.Dispose();
                done.Clear();
                held.Clear();
                starts.Clear();
                foreach (var cursor in cursors)
                    if (cursor.Batch is not null)
                        Hold(cursor);
            }
        }

        public void Dispose()
        {
            Clear();
            foreach (var run in _runs)
                run.Dispose();
        }
    }
}
