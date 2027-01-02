namespace HPD.ML.Core;

using System.Collections.Concurrent;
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
    private readonly Chain _chain;
    private readonly ulong _data;
    private readonly ulong _identity;                   // of a source in blocks
    private readonly Lazy<ulong?> _version;             // asked only for a position
    private readonly CancellationTokenSource _stop = new();

    // A source in blocks.
    private readonly ScanNode? _scan;
    private readonly int[] _blocks = [];                // the source's blocks in the order of reading
    private readonly long[] _starts = [0];              // the rows before each of them in that order
    private readonly long _window;                      // 0 where each block is a window of its own
    private readonly Dictionary<int, Task<(ColumnBatch Batch, int[]? Rows)>> _loading = [];   // those needed
    // Those read before they are needed, which are given up when the pool is short of memory.
    private readonly ConcurrentDictionary<int, Task<(ColumnBatch Batch, int[]? Rows)>> _ahead = new(concurrencyLevel: 1, capacity: 0);
    private readonly IDisposable? _shortage;
    private volatile bool _tight;                       // once short of memory: one block at a time, and none ahead
    private double _rowBytes;                           // of the pool's memory, in the blocks read last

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
        var plan = node;
        _version = new(plan.StampVersion);

        int[] needed = [.. asked.Distinct().Order()];
        _output = Array.ConvertAll(asked, c => Array.IndexOf(needed, c));
        var steps = new List<StepNode>();
        for (; node is StepNode step; node = step.Input)
            steps.Add(step);
        steps.Reverse();
        var operation = node as OperatorNode;           // prepared by now
        _scan = operation?.Prepared ?? node as ScanNode;
        // A concatenation of sources in blocks is read as one, so that it can be shuffled.
        if (node is ConcatNode concat)
            _scan = PlanBlocks.TryOf(concat);
        _stream = _scan is null ? node as StreamNode : null;
        _chain = new(_scan, steps, needed);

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
            _identity = (operation ?? (PlanNode)_scan).StampIdentity();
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
            if (!_scan.IsImmediate || _chain.HasSteps)
                _shortage = _pool.WhenShort(_ => GiveUpAhead());
        }

        // The default position is the start, which a reader that has not prepared its data gives.
        if (options.From is { } from && from != default)
        {
            if (from.Data != _data)
                throw new InvalidOperationException(
                    "The position was saved over other data or in another order. The files may have changed, or the seed, epoch " +
                    "or window differ. Read with the same data and Order, or start without a position.");
            if (_version.Value is null)
                throw new InvalidOperationException(
                    "This data cannot tell whether it has changed since the position was saved. Name its version yourself " +
                    "(for Parquet, ParquetOptions.Version), or start without a position.");
            if (from.Version != _version.Value)
                throw new InvalidOperationException(
                    "The files have been written since the position was saved, or their version is named differently. If they " +
                    "are copies of the same files, keep their write times or name their version yourself (for Parquet, " +
                    "ParquetOptions.Version, when saving and when resuming); otherwise start without a position.");
            (_row, _taken, _count) = (from.Row, from.Taken, from.Batches);
            _next = _row;
        }
    }

    public ReadPosition Position => new(_data, _version.Value, _row, _taken, _count);

    private ulong Key(ulong identity, ulong window)
        => SeededRandom.Key(identity, (ulong)_options.Order.Seed, (ulong)_options.Order.Epoch, window);

    private int Length(int block) => checked((int)(_scan!.BlockStart(block + 1) - _scan.BlockStart(block)));

    public async ValueTask<ColumnBatch?> NextAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
        if (_failed is not null)
            throw new InvalidOperationException($"This reader failed and cannot go on: {_failed.Message}", _failed);
        ct.ThrowIfCancellationRequested();
        try
        {
            Finish();
            if (await Step(ct).ConfigureAwait(false) is not { } mine)
                return null;
            var batch = mine.Count == 0 ? null : Cut(mine);
            _count += batch is null ? 0 : 1;
            Finish();
            return batch;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _failed = error;
            throw;
        }
    }

    /// <summary>
    /// As <see cref="NextAsync"/>, without copying the rows together: says where in the batches that are in memory they
    /// are. Those batches last until the next call. For a pass that copies the values elsewhere itself.
    /// </summary>
    public async ValueTask<PlacedRows?> NextPlacesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Finish();
        if (await Step(ct).ConfigureAwait(false) is not { Count: > 0 } mine)
            return null;
        _count++;
        // The batches of the pieces, one piece after another, and each row as one of them and a row in it.
        var pieces = mine.Select(r => r.Piece).Distinct().ToList();
        var batches = pieces is [var only] ? only.Batches : [.. pieces.SelectMany(p => p.Batches)];
        var of = new int[mine.Sum(r => r.Count)];
        var rows = new int[of.Length];
        var original = pieces.Exists(p => p.Original is not null) ? new int[of.Length] : rows;
        int i = 0, offset = 0;
        foreach (var piece in pieces)
        {
            foreach (var run in mine)
            {
                if (run.Piece != piece)
                    continue;
                for (int at = run.From; at < run.From + run.Count; at++, i++)
                {
                    long row = piece.Rows?[at] ?? at;
                    (int batch, rows[i]) = piece.Place(row);
                    of[i] = offset + batch;
                    original[i] = piece.Original?[row] ?? rows[i];
                }
            }
            offset += piece.Batches.Length;
        }
        return new(batches, of, rows, original);
    }

    /// <summary>Lets go of what the step before this one needed.</summary>
    private void Finish()
    {
        if (_step.Count == 0)
        {
            _step.Add([]);
            foreach (var piece in _used)
                piece.Dispose();
            _used.Clear();
        }
    }

    // A step is one batch for every part. A cancelled one is taken up again where it was.
    private async ValueTask<List<Run>?> Step(CancellationToken ct)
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
                    _used.Add(_window > 0 ? Compact(_piece) : _piece);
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

        _row = last.Piece.Order(last.From + last.Count - 1) + 1;
        _taken += rows;
        _step.Clear();                                  // the caller has the runs; Finish frees their pieces
        _stepRows = _chunkRows = _chunkBytes = 0;
        return mine;
    }

    /// <summary>
    /// A step that goes on into the next window has rows of this one. They are copied out, so that two windows are not
    /// held at once: gives a piece of only those rows, and lets the window go.
    /// </summary>
    private Piece Compact(Piece piece)
    {
        var chosen = piece.Batches.Select(_ => new List<int>()).ToArray();
        var places = new List<(int Batch, int At)>();   // of each row taken: its batch, and its place in that
        var orders = new List<long>();
        var runs = new List<(List<Run> Chunk, int Run, int From)>();
        foreach (var chunk in _step)
            for (int r = 0; r < chunk.Count; r++)
            {
                if (chunk[r].Piece != piece)
                    continue;
                runs.Add((chunk, r, places.Count));
                for (int at = chunk[r].From; at < chunk[r].From + chunk[r].Count; at++)
                {
                    var (batch, row) = piece.Place(piece.Rows?[at] ?? at);
                    places.Add((batch, chosen[batch].Count));
                    chosen[batch].Add(row);
                    orders.Add(piece.Order(at));
                }
            }
        if (runs.Count == 0)
            return piece;

        var batches = new List<ColumnBatch>();
        var starts = new long[chosen.Length];
        var original = new int[places.Count];
        try
        {
            long total = 0;
            for (int b = 0; b < chosen.Length; b++)
            {
                if (chosen[b].Count == 0)
                    continue;
                starts[b] = total;
                batches.Add(piece.Batches[b].Gather(CollectionsMarshal.AsSpan(chosen[b]), _pool));
                total += chosen[b].Count;
            }
        }
        catch (MemoryBudgetException)
        {
            foreach (var batch in batches)
                batch.Dispose();
            return piece;                               // without room for the copy, both windows stay
        }

        var rows = new long[places.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            var (batch, at) = places[i];
            rows[i] = starts[batch] + at;
            original[rows[i]] = chosen[batch][at];
        }
        var small = new Piece(_output, [.. batches], rows.Length, rows, [.. orders], 0, null) { At = rows.Length, Original = original };
        foreach (var (chunk, r, from) in runs)
            chunk[r] = new(small, from, chunk[r].Count);
        piece.Dispose();
        return small;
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
        _batches ??= _stream!.ReadBatchesAsync(_chain.SourceColumns, _pool, _stop.Token).GetAsyncEnumerator(_stop.Token);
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
            var (result, kept) = _chain.Apply(batch, null, _pool);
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
            bool retreated = false;
            long bytes = 0, read = 0;
            for (int i = first; i <= last; i++)
            {
                while (true)
                {
                    if (!_loading.TryGetValue(i, out var loading))
                        _loading[i] = loading = _ahead.TryRemove(i, out var ahead) ? ahead : Load(_blocks[i]);
                    try
                    {
                        blocks[i - first] = await loading.WaitAsync(ct).ConfigureAwait(false);
                        break;
                    }
                    // Blocks read at once, or ahead, may not fit beside the ones that are needed.
                    catch (MemoryBudgetException) when (!retreated)
                    {
                        retreated = true;
                        await Retreat(first, last).ConfigureAwait(false);
                    }
                }
                if (_shortage is not null)
                {
                    bytes += Bytes(blocks[i - first].Batch);
                    read += blocks[i - first].Batch.Rows;
                }
            }
            if (read > 0)
                _rowBytes = (double)bytes / read;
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
        if (!_ahead.IsEmpty)
            foreach (var (i, _) in _ahead)
                if (i < keep && _ahead.TryRemove(i, out var passed))
                    _loading[i] = passed;
        foreach (int i in _loading.Keys.Where(i => i < keep).ToArray())
        {
            (await _loading[i].ConfigureAwait(false)).Batch.Dispose();
            _loading.Remove(i);
        }
        if (_window > 0 && _options.Limit is null && to < _starts[^1])
            ReadAhead(to, Math.Min(to + _window, _starts[^1]));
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
        var shuffled = new int[checked((int)(to - from))];
        for (int i = 0; i < shuffled.Length; i++)
            shuffled[i] = i;
        SeededRandom.Shuffle<int>(shuffled, key);

        // The window within the blocks, which it may start and end inside.
        int lead = checked((int)(from - _starts[first]));
        int skipped = (int)Math.Max(_next - from, 0);
        long[] rows;
        long[]? order = null;
        if (blocks.All(b => b.Rows is null))
        {
            // No row was left out, so a row's place in the blocks, one after another, is where it was.
            rows = new long[shuffled.Length - skipped];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = lead + shuffled[skipped + i];
        }
        else
        {
            // Where each row of the blocks went, -1 for those left out.
            var places = new int[checked((int)(_starts[first + blocks.Length] - _starts[first]))];
            places.AsSpan().Fill(-1);
            int total = 0;
            for (int b = 0; b < blocks.Length; b++)
            {
                int start = (int)(_starts[first + b] - _starts[first]);
                for (int i = 0; i < blocks[b].Batch.Rows; i++)
                    places[start + (blocks[b].Rows?[i] ?? i)] = total++;
            }

            int count = 0;
            rows = new long[shuffled.Length - skipped];
            order = new long[rows.Length];
            for (int at = skipped; at < shuffled.Length; at++)
                if (places[lead + shuffled[at]] is >= 0 and var place)
                    (rows[count], order[count++]) = (place, from + at);
            if (count < rows.Length)
            {
                Array.Resize(ref rows, count);
                Array.Resize(ref order, count);
            }
        }
        return new(_output, Array.ConvertAll(blocks, b => b.Batch.Retain()), rows.Length, rows, order, from + skipped, reservation);
    }

    // Steps over memory are worth the threads, which reading it is not. How many there are changes no result, and
    // what they take is given up when it is in the way.
    private int Threads => _tight || (_scan!.IsImmediate && !_chain.HasSteps) ? 1
        : Math.Clamp(_options.Threads ?? Environment.ProcessorCount, 1, 32);

    private static long Bytes(ColumnBatch batch)
    {
        var memory = new HashSet<Block>();
        for (int c = 0; c < batch.Schema.Count; c++)
            batch[c].PoolMemory(memory);
        return memory.Sum(b => (long)b.Size);
    }

    /// <summary>Reads the blocks of the next window while this one is in use, if they fit beside it.</summary>
    private void ReadAhead(long from, long to)
    {
        if (Threads == 1)
            return;
        int first = BlockAt(from), last = BlockAt(to - 1);
        long rows = 0;
        for (int i = first; i <= last; i++)
            if (!_loading.ContainsKey(i) && !_ahead.ContainsKey(i))
                rows += _starts[i + 1] - _starts[i];
        // Twice over, for what reading takes beside its result.
        if (2 * rows * _rowBytes > _pool.Budget - _pool.Used)
            return;
        for (int i = first; i <= last; i++)
            Ahead(i);
    }

    private void Ahead(int i)
    {
        if (_loading.ContainsKey(i) || _ahead.ContainsKey(i))
            return;
        int block = _blocks[i];
        _ahead[i] = Task.Run(() => Load(block));
    }

    /// <summary>Starts reading the blocks of a window, and some after it.</summary>
    private void Start(int first, int last)
    {
        int threads = Threads;
        for (int i = first; i <= last; i++)
        {
            if (_loading.ContainsKey(i))
                continue;
            int block = _blocks[i];
            _loading[i] = _ahead.TryRemove(i, out var ahead) ? ahead : threads == 1 ? Load(block) : Task.Run(() => Load(block));
            // One at a time: the next is started when this one has its memory.
            if (threads == 1)
                return;
        }
        for (int i = last + 1; i < Math.Min(first + threads, _blocks.Length); i++)
            if (2 * (_starts[i + 1] - _starts[i]) * _rowBytes <= _pool.Budget - _pool.Used)
                Ahead(i);
    }

    /// <summary>Gives up everything but the blocks of these that have been read, to read the rest one at a time.</summary>
    private async ValueTask Retreat(int first, int last)
    {
        _tight = true;
        foreach (var task in _loading.Values.Concat(_ahead.Values))
            await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        GiveUpAhead();
        foreach (var (i, task) in _loading.ToArray())
            if (!task.IsCompletedSuccessfully)
                _loading.Remove(i);
            else if (i < first || i > last)
            {
                task.Result.Batch.Dispose();
                _loading.Remove(i);
            }
    }

    // Asked by the pool, from any thread: only what is done with is taken, and nothing is waited for.
    private long GiveUpAhead()
    {
        _tight = true;
        long given = 0;
        foreach (var (i, task) in _ahead)
            if (task.IsCompleted && _ahead.TryRemove(new(i, task)) && task.IsCompletedSuccessfully)
            {
                given += Bytes(task.Result.Batch);
                task.Result.Batch.Dispose();
            }
        return given;
    }

    private async Task<(ColumnBatch, int[]?)> Load(int block)
    {
        var (batch, rows) = await _scan!.ReadKeptAsync(block, _chain.SourceColumns, _chain.Pushed, _pool, _stop.Token).ConfigureAwait(false);
        return _chain.Apply(batch, rows, _pool);
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
            return;
        _stop.Cancel();
        _shortage?.Dispose();
        foreach (var (i, _) in _ahead)                  // taken over, so that nothing else disposes them
            if (_ahead.TryRemove(i, out var ahead))
                _loading[i] = ahead;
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

    /// <summary>Where the rows of one batch are: for each, a batch in memory and the row in it.</summary>
    /// <param name="Original">Which row of its block each is, which is not <see cref="Rows"/> where rows were copied out.</param>
    internal readonly record struct PlacedRows(ColumnBatch[] Batches, int[] Of, int[] Rows, int[] Original)
    {
        public int Count => Rows.Length;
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

        private int _size = -1;                         // of all batches but the last, where they have as many rows
        private int[]? _batchOf;                        // else the batch of each row, and the rows before each batch
        private int[] _starts = [];

        /// <summary>The batch that a row of all batches is in, and the row in it.</summary>
        public (int Batch, int Row) Place(long row)
        {
            if (_size < 0)
                Index();
            if (_batchOf is not null)
            {
                int found = _batchOf[row];
                return (found, (int)row - _starts[found]);
            }
            int batch = _size == 0 ? 0 : (int)Math.Min(row / _size, Batches.Length - 1);
            return (batch, (int)(row - (long)batch * _size));
        }

        private void Index()
        {
            _size = Batches[0].Rows;
            // A first batch of no rows, as of a block that a filter emptied, gives no size to divide by.
            bool even = _size > 0 || Batches.Length == 1;
            for (int b = 1; even && b < Batches.Length - 1; b++)
                even = Batches[b].Rows == _size;
            if (even)
                return;
            _starts = new int[Batches.Length];
            for (int b = 1; b < Batches.Length; b++)
                _starts[b] = checked(_starts[b - 1] + Batches[b - 1].Rows);
            _batchOf = new int[checked(_starts[^1] + Batches[^1].Rows)];
            for (int b = 0; b < Batches.Length; b++)
                _batchOf.AsSpan(_starts[b], Batches[b].Rows).Fill(b);
        }

        /// <summary>Where the batches hold rows copied out of blocks: which row of its block each is.</summary>
        public int[]? Original { get; init; }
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
