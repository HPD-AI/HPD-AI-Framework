namespace HPD.ML.Core;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>
/// The one reader. The source's rows are put in order as <b>pieces</b> (a block, or a window of mixed rows) with the
/// plan's steps applied; a pass then cuts them into batches, which the parts take in turn.
/// </summary>
internal sealed class PlanReader : IBatchReader
{
    private readonly ReadOptions _options;
    private readonly BatchPool _pool;
    private readonly DataSchema _schema;
    private readonly int[] _output;                     // for each column given, its place in a piece's batches
    private int[] _sourceColumns = [];
    private readonly List<(StepNode Node, int[] From, int[] To, DataSchema Schema)> _steps = [];
    private readonly List<Expr<bool>> _pushed = [];
    private readonly ulong _data;
    private readonly ulong _identity;                   // of a source in blocks
    private readonly ulong? _version = 0;
    private readonly CancellationTokenSource _stop = new();

    // A source in blocks.
    private readonly ScanNode? _scan;
    private readonly int[] _blocks = [];                // the source's blocks in the order of reading
    private readonly long[] _starts = [0];              // the rows before each of them in that order
    private readonly long _window;                      // 0 where each block is a window of its own
    private readonly Dictionary<int, Task<(ColumnBatch Batch, int[]? Rows)>> _loading = [];

    // A source that is a stream.
    private readonly StreamNode? _stream;
    private IAsyncEnumerator<ColumnBatch>? _batches;
    private long _streamed;

    private long _next;                                 // the place in the order from which pieces are still to be made
    private Piece? _piece;
    private readonly List<List<Run>> _step = [[]];      // a chunk of rows for each part
    private readonly List<Piece> _used = [];
    private long _stepRows, _chunkRows, _chunkBytes;
    private long _row, _taken, _count;                  // the position
    private bool _ended;
    private Exception? _failed;

    public PlanReader(PlanNode node, ReadOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BatchRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BatchBytes);
        if (options.Limit is < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.Limit, "A limit is not negative.");
        _options = options;
        _pool = options.Pool ?? BatchPool.Shared;

        foreach (var condition in options.Filters)
            node = new FilterNode(node, condition);
        int[] asked = options.Columns is { } names
            ? [.. names.Select(node.Schema.IndexOf)]
            : [.. Enumerable.Range(0, node.Schema.Count)];
        _schema = options.Columns is null ? node.Schema : new(asked.Select(c => node.Schema[c]));

        int[] needed = [.. asked.Distinct().Order()];
        _output = Array.ConvertAll(asked, c => Array.IndexOf(needed, c));
        var steps = new List<StepNode>();
        for (; node is StepNode step; node = step.Input)
            steps.Add(step);
        steps.Reverse();
        var operation = node as OperatorNode;           // prepared by now
        _scan = operation?.Prepared ?? node as ScanNode;
        _stream = node as StreamNode;
        Push(steps);

        // From the last step to the source, what each has to give.
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            int[] before = [.. steps[i].Needs(needed).Distinct().Order()];
            _steps.Insert(0, (steps[i], before, needed, new DataSchema(needed.Select(c => steps[i].Schema[c]))));
            needed = before;
        }
        _sourceColumns = needed;

        var order = options.Order;
        if (_scan is null)
        {
            if (order.Kind != OrderKind.Stored)
                throw new InvalidOperationException(
                    "This data is a stream and can only be read in its stored order. Read it into a table first (ToTable), and shuffle that.");
            _data = SeededRandom.Key(_stream!.Identity);
        }
        else
        {
            (_identity, _version) = (operation ?? (PlanNode)_scan).Stamp();
            _blocks = [.. Enumerable.Range(0, _scan.BlockCount)];
            if (order.Kind == OrderKind.Shuffled)
                SeededRandom.Shuffle<int>(_blocks, Key(_identity, 0));
            _starts = new long[_blocks.Length + 1];
            for (int i = 0; i < _blocks.Length; i++)
                _starts[i + 1] = _starts[i] + Length(_blocks[i]);
            _window = order.Kind switch
            {
                OrderKind.Shuffled => order.Window ?? _scan.DefaultWindow,
                OrderKind.FullShuffle => Math.Max(_starts[^1], 1),
                _ => 0
            };
            _data = SeededRandom.Key(_identity, (ulong)_starts[^1], (ulong)order.Kind, (ulong)order.Seed, (ulong)order.Epoch, (ulong)_window);
        }

        // The default position is the start, which a reader that has not prepared its data gives.
        if (options.From is { } from && from != default)
        {
            if (from.Data != _data)
                throw new InvalidOperationException(
                    "The position was saved over other data or in another order. The files may have changed, or the seed, epoch " +
                    "or window differ. Read with the same data and Order, or start without a position.");
            if (_version is null)
                throw new InvalidOperationException(
                    "This data cannot tell whether it has changed since the position was saved. Name its version yourself " +
                    "(for Parquet, ParquetOptions.Version), or start without a position.");
            if (from.Version != _version)
                throw new InvalidOperationException(
                    "The files have been written since the position was saved, or their version is named differently. If they " +
                    "are copies of the same files, keep their write times or name their version yourself (for Parquet, " +
                    "ParquetOptions.Version, when saving and when resuming); otherwise start without a position.");
            (_row, _taken, _count) = (from.Row, from.Taken, from.Batches);
            _next = _row;
        }
    }

    public ReadPosition Position => new(_data, _version, _row, _taken, _count);

    private ulong Key(ulong identity, ulong window)
        => SeededRandom.Key(identity, (ulong)_options.Order.Seed, (ulong)_options.Order.Epoch, window);

    private int Length(int block) => checked((int)(_scan!.BlockStart(block + 1) - _scan.BlockStart(block)));

    /// <summary>
    /// Offers the source the conditions that come before anything else. Steps whose condition it applies exactly are
    /// removed, so that the columns that only they read are not asked of it.
    /// </summary>
    private void Push(List<StepNode> steps)
    {
        for (int i = 0; _scan is not null && i < steps.Count; i++)
        {
            if (steps[i] is SelectNode { KeepsNames: true })
                continue;
            if (steps[i] is not FilterNode { Condition: { } condition })
                break;
            var use = _scan.Uses(condition);
            if (use != FilterUse.Ignored)
                _pushed.Add(condition);
            if (use == FilterUse.Exact)
                steps.RemoveAt(i--);
        }
    }

    public async ValueTask<ColumnBatch?> NextAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
        if (_failed is not null)
            throw new InvalidOperationException($"This reader failed and cannot go on: {_failed.Message}", _failed);
        ct.ThrowIfCancellationRequested();
        try
        {
            return await Step(ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _failed = error;
            throw;
        }
    }

    // A step is one batch for every part. A cancelled one is taken up again where it was.
    private async ValueTask<ColumnBatch?> Step(CancellationToken ct)
    {
        var part = _options.Part;
        bool full = false;
        while (!_ended && !full)
        {
            if (_options.Limit - _taken - _stepRows <= 0)
                break;
            if (_piece is null || _piece.At >= _piece.Count)
            {
                if (_piece is not null)
                    _used.Add(_piece);
                _piece = null;
                _piece = await NextPiece(ct).ConfigureAwait(false);
                if (_piece is null)
                    break;
                continue;
            }
            full = Fill(_piece);
        }

        long rows = _stepRows;
        if (rows == 0)
        {
            _ended = true;
            return null;
        }

        var last = _step.Last(chunk => chunk.Count > 0)[^1];
        List<Run> mine;
        _ended |= !full;
        // One part takes what there is. Sharing rows out, below, lists each of them.
        if (full || part.Count == 1)
            mine = _step[part.Index];
        else
        {
            // The last step: its rows are shared out evenly.
            int each = checked((int)(part.End == PartEnd.Drop ? rows / part.Count : (rows + part.Count - 1) / part.Count));
            var all = _step.SelectMany(chunk => chunk).SelectMany(run => Enumerable.Range(run.From, run.Count).Select(at => (run.Piece, at))).ToList();
            mine = [];
            for (int i = 0; i < each; i++)
            {
                var (piece, at) = all[(int)(((long)part.Index * each + i) % rows)];
                Add(mine, piece, at, 1);
            }
        }

        var batch = mine.Count == 0 ? null : Cut(mine);
        _row = last.Piece.Order(last.From + last.Count - 1) + 1;
        _taken += rows;
        _count += batch is null ? 0 : 1;
        _step.Clear();
        _step.Add([]);
        _stepRows = _chunkRows = _chunkBytes = 0;
        foreach (var piece in _used)
            piece.Dispose();
        _used.Clear();
        return batch;
    }

    /// <summary>Adds rows of a piece to the step. True once every part has its batch.</summary>
    private bool Fill(Piece piece)
    {
        long left = _options.Limit - _taken - _stepRows ?? long.MaxValue;
        while (piece.At < piece.Count && left > 0)
        {
            int most = (int)Math.Min(Math.Min(piece.Count - piece.At, _options.BatchRows - _chunkRows), left);
            int count = 0;
            if (piece.FixedBytes is { } width && width > 0)
            {
                count = (int)Math.Min(most, (_options.BatchBytes - _chunkBytes) / width);
                if (count == 0 && _chunkRows == 0 && most > 0)
                    count = 1;
                _chunkBytes += count * width;
            }
            else
                for (; count < most; count++)
                {
                    long bytes = piece.Bytes(piece.At + count);
                    if (_chunkRows + count > 0 && _chunkBytes + bytes > _options.BatchBytes)
                        break;
                    _chunkBytes += bytes;
                }
            Add(_step[^1], piece, piece.At, count);
            piece.At += count;
            _chunkRows += count;
            _stepRows += count;
            left -= count;

            // The chunk is closed when it is full, or when the next row does not fit.
            if (_chunkRows < _options.BatchRows && (piece.At >= piece.Count || left == 0))
                continue;
            if (_step.Count == _options.Part.Count)
                return true;
            _step.Add([]);
            _chunkRows = _chunkBytes = 0;
        }
        return false;
    }

    private static void Add(List<Run> chunk, Piece piece, int from, int count)
    {
        if (count == 0)
            return;
        if (chunk.Count > 0 && chunk[^1] is var run && run.Piece == piece && run.From + run.Count == from)
            chunk[^1] = run with { Count = run.Count + count };
        else
            chunk.Add(new(piece, from, count));
    }

    /// <summary>The batch of some rows: a slice where they follow one another in one block, and else a copy.</summary>
    private ColumnBatch Cut(List<Run> runs)
    {
        if (runs is [{ Piece: { Rows: null, Batches: [var only] } } run])
        {
            // One hold on each column, not one for a slice and another for what is given.
            return new(_schema, Array.ConvertAll(_output, c => only[c].Slice(run.From, run.Count)), run.Count, _count,
                only.Sources.Slice(run.From, run.Count));
        }

        var batches = new List<ColumnBatch>();
        var offsets = new Dictionary<Piece, long>();
        var indices = new long[runs.Sum(r => r.Count)];
        long total = 0;
        int i = 0;
        bool follow = true;
        foreach (var (piece, from, count) in runs)
        {
            if (!offsets.TryGetValue(piece, out long offset))
            {
                offsets[piece] = offset = total;
                batches.AddRange(piece.Batches);
                total += piece.Batches.Sum(b => (long)b.Rows);
            }
            for (int at = from; at < from + count; at++, i++)
            {
                indices[i] = offset + (piece.Rows?[at] ?? at);
                follow &= i == 0 || indices[i] == indices[i - 1] + 1;
            }
        }

        long start = indices[0];
        int b = 0;
        while (follow && start >= batches[b].Rows)
            start -= batches[b++].Rows;
        using var chosen = follow && start + indices.Length <= batches[b].Rows
            ? batches[b].Slice((int)start, indices.Length)
            : ColumnBatch.Gather(batches, indices, pool: _pool);
        return Give(chosen);
    }

    private ColumnBatch Give(ColumnBatch batch)
        => new(_schema, Array.ConvertAll(_output, c => batch[c].Retain()), batch.Rows, _count, batch.Sources);

    private ValueTask<Piece?> NextPiece(CancellationToken ct) => _scan is null ? FromStream(ct) : FromBlocks(ct);

    private async ValueTask<Piece?> FromStream(CancellationToken ct)
    {
        _batches ??= _stream!.ReadBatchesAsync(_sourceColumns, _pool, _stop.Token).GetAsyncEnumerator(_stop.Token);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!await _batches.MoveNextAsync().ConfigureAwait(false))
                return null;
            var batch = _batches.Current;
            long first = _streamed;
            _streamed += batch.Rows;
            if (_streamed <= _next)
            {
                batch.Dispose();
                continue;
            }
            var (result, kept) = Apply(batch, null);
            var piece = InOrder(result, kept, first);
            _next = _streamed;
            return piece;
        }
    }

    private async ValueTask<Piece?> FromBlocks(CancellationToken ct)
    {
        if (_next >= _starts[^1])
            return null;

        long number, from, to;
        if (_window == 0)
        {
            number = BlockAt(_next);
            (from, to) = (_starts[number], _starts[number + 1]);
        }
        else
        {
            number = _next / _window;
            (from, to) = (number * _window, Math.Min((number + 1) * _window, _starts[^1]));
        }
        int first = BlockAt(from), last = BlockAt(to - 1);

        var blocks = new (ColumnBatch Batch, int[]? Rows)[last - first + 1];
        MemoryReservation? reservation = null;
        try
        {
            if (_options.Order.Kind != OrderKind.Stored)
                reservation = _pool.Reserve((to - from) * (sizeof(int) + 2 * sizeof(long)));
            Start(first, last);
            for (int i = first; i <= last; i++)
                blocks[i - first] = await _loading[i].WaitAsync(ct).ConfigureAwait(false);
        }
        catch (MemoryBudgetException error) when (_options.Order.Kind == OrderKind.FullShuffle)
        {
            reservation?.Dispose();
            throw new MemoryBudgetException(
                $"A full shuffle holds all {_starts[^1]:N0} rows at once, and they do not fit. Use Order.Shuffled with a window, " +
                $"or raise the pool's Budget. {error.Message}");
        }
        catch
        {
            reservation?.Dispose();
            throw;
        }

        var piece = _options.Order.Kind == OrderKind.Stored ? InOrder(blocks[0].Batch.Retain(), blocks[0].Rows, from) : Mixed(blocks, first, from, to, Key(_identity, (ulong)number + 1), reservation!);
        _next = to;
        int keep = to < _starts[^1] ? BlockAt(to) : _blocks.Length;
        foreach (int i in _loading.Keys.Where(i => i < keep).ToArray())
        {
            (await _loading[i].ConfigureAwait(false)).Batch.Dispose();
            _loading.Remove(i);
        }
        return piece;
    }

    /// <summary>The place, in the order of reading, of the block that holds a row of that order.</summary>
    private int BlockAt(long row)
    {
        int at = Array.BinarySearch(_starts, row);
        if (at < 0)
            return ~at - 1;
        while (at + 1 < _starts.Length && _starts[at + 1] == row)
            at++;                                       // past empty blocks
        return at;
    }

    /// <summary>A block, or a batch of a stream, from where the pass stands. The batch is now the piece's.</summary>
    private Piece InOrder(ColumnBatch batch, int[]? kept, long start)
    {
        int wanted = (int)Math.Max(_next - start, 0);
        int skip = kept is null ? Math.Min(wanted, batch.Rows) : kept.AsSpan().BinarySearch(wanted);
        skip = skip < 0 ? ~skip : skip;
        var order = kept is null ? null : Array.ConvertAll(kept, row => start + row);
        return new(_output, [batch], batch.Rows, null, order, start, null) { At = skip };
    }

    private Piece Mixed((ColumnBatch Batch, int[]? Rows)[] blocks, int first, long from, long to, ulong key, MemoryReservation reservation)
    {
        // Where each row of the blocks went when rows were left out, -1 for those.
        var places = new int[blocks.Length][];
        var offsets = new long[blocks.Length];
        long total = 0;
        for (int b = 0; b < blocks.Length; b++)
        {
            places[b] = new int[Length(_blocks[first + b])];
            places[b].AsSpan().Fill(-1);
            for (int i = 0; i < blocks[b].Batch.Rows; i++)
                places[b][blocks[b].Rows?[i] ?? i] = i;
            offsets[b] = total;
            total += blocks[b].Batch.Rows;
        }

        var shuffled = new int[checked((int)(to - from))];
        for (int i = 0; i < shuffled.Length; i++)
            shuffled[i] = i;
        SeededRandom.Shuffle<int>(shuffled, key);

        var rows = new List<long>(shuffled.Length);
        var order = new List<long>(shuffled.Length);
        for (long at = Math.Max(_next, from); at < to; at++)
        {
            long row = from + shuffled[at - from];
            int b = BlockAt(row) - first;
            int place = places[b][row - _starts[first + b]];
            if (place < 0)
                continue;
            rows.Add(offsets[b] + place);
            order.Add(at);
        }
        return new(_output, Array.ConvertAll(blocks, b => b.Batch.Retain()), rows.Count, [.. rows], [.. order], 0, reservation);
    }

    /// <summary>Starts reading the blocks of a window, and some after it.</summary>
    private void Start(int first, int last)
    {
        // Steps over memory are worth the threads, which reading it is not.
        int threads = _scan!.IsImmediate && _steps.Count == 0 ? 1 : Math.Clamp(_options.Threads ?? Environment.ProcessorCount, 1, 32);
        int until = Math.Min(Math.Max(last, first + threads - 1), _blocks.Length - 1);
        for (int i = first; i <= until; i++)
        {
            int block = _blocks[i];
            if (!_loading.ContainsKey(i))
                _loading[i] = threads == 1 ? Load(block) : Task.Run(() => Load(block));
        }
    }

    private async Task<(ColumnBatch, int[]?)> Load(int block)
    {
        var batch = await _scan!.ReadBlockAsync(block, _sourceColumns, _pushed, _pool, _stop.Token).ConfigureAwait(false);
        int length = Length(block);
        int[]? rows = null;
        if (batch.Rows != length)
        {
            if (_pushed.Count == 0)
            {
                int given = batch.Rows;
                batch.Dispose();
                throw new InvalidOperationException($"The source gave {given} rows for block {block}, which has {length}.");
            }
            rows = new int[batch.Rows];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = checked((int)(batch.Sources[i].Row - _scan.BlockStart(block)));
        }
        return Apply(batch, rows);
    }

    /// <summary>
    /// The plan's steps over a batch, which is used up. <paramref name="rows"/> says which rows of the block are there,
    /// null for all, and so does what is returned.
    /// </summary>
    private (ColumnBatch, int[]?) Apply(ColumnBatch batch, int[]? rows)
    {
        foreach (var (node, from, to, schema) in _steps)
        {
            var input = batch;
            using (input)
            {
                (batch, var kept) = node.Apply(input, from, to, schema, _pool);
                if (kept is not null)
                    rows = rows is null ? kept : Array.ConvertAll(kept, i => rows[i]);
            }
        }
        return (batch, rows);
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
            return;
        _stop.Cancel();
        foreach (var task in _loading.Values)
        {
            await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (task.IsCompletedSuccessfully)
                task.Result.Batch.Dispose();
        }
        foreach (var piece in _step.SelectMany(c => c).Select(r => r.Piece).Concat(_used).Append(_piece!).Where(p => p is not null).Distinct())
            piece.Dispose();
        if (_batches is not null)
            await _batches.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    /// <summary>Rows of a piece that follow one another.</summary>
    private readonly record struct Run(Piece Piece, int From, int Count);

    /// <summary>
    /// Rows in their order, with their places in it. <see cref="Rows"/> says which of the batches' rows (numbered as if one
    /// batch followed the other) they are; null where they are the rows of the one batch as they stand.
    /// </summary>
    private sealed class Piece : IDisposable
    {
        private readonly int[] _columns;
        private readonly long[]? _order;                // null where the places follow one another from the start
        private readonly long _start;
        private readonly MemoryReservation? _reservation;
        private bool _disposed;

        /// <param name="columns">The places in the batches of the columns that are given.</param>
        public Piece(int[] columns, ColumnBatch[] batches, int count, long[]? rows, long[]? order, long start, MemoryReservation? reservation)
        {
            (Batches, Count, Rows, _columns, _order, _start, _reservation) = (batches, count, rows, columns, order, start, reservation);
            long? sum = 0;
            foreach (int column in columns)
                sum += ColumnData.FixedRowBytes(batches[0].Schema[column].Type);
            FixedBytes = sum;
        }

        public ColumnBatch[] Batches { get; }
        public int Count { get; }
        public long[]? Rows { get; }
        /// <summary>The bytes of every row, or null where they differ.</summary>
        public long? FixedBytes { get; }
        /// <summary>The next row to give.</summary>
        public int At { get; set; }

        public long Order(int at) => _order?[at] ?? _start + at;

        public long Bytes(int at)
        {
            if (FixedBytes is { } bytes)
                return bytes;
            long row = Rows?[at] ?? at;
            int b = 0;
            while (row >= Batches[b].Rows)
                row -= Batches[b++].Rows;
            long sum = 0;
            foreach (int column in _columns)
                sum += Batches[b][column].RowBytes((int)row);
            return sum;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var batch in Batches)
                batch.Dispose();
            _reservation?.Dispose();
        }
    }
}
