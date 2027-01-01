namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Batches that are kept in the pool's memory and written to a temporary file when the pool is short of it: what an
/// operator that must see all rows first gives its answer in. It is a source of blocks, one for each batch, which can be
/// shuffled and resumed. Add all batches, then read; several threads may read. Disposing it deletes the file.
/// </summary>
/// <remarks>
/// Rows come back with their values and positions as added. A dictionary of texts comes back as the texts. The file holds
/// the rows as they are, not encrypted; on Unix only its owner can read it.
/// </remarks>
public sealed class SpillTable : ScanNode, IDisposable
{
    private readonly BatchPool _pool;
    private readonly string _directory;
    private readonly Lock _gate = new();
    private readonly List<Held> _blocks = [];
    private readonly List<long> _starts = [0];
    private readonly BatchSerializer _serializer = new();
    private readonly IDisposable _registration;
    private readonly ulong _identity;
    private FileStream? _file;
    private long _spilled;
    private int _oldest;                                // the first block that may still be in memory
    private bool _read, _disposed;

    /// <param name="identity">Stands for the data, which decides the shuffled order; see <see cref="ScanNode.Identity"/>.</param>
    /// <param name="pool">The pool whose shortage writes batches out; by default the shared one.</param>
    /// <param name="directory">Where the file is made; by default the temporary directory.</param>
    public SpillTable(DataSchema schema, ulong identity = 0, BatchPool? pool = null, string? directory = null)
    {
        Schema = schema;
        _identity = identity;
        _pool = pool ?? BatchPool.Shared;
        _directory = directory ?? Path.GetTempPath();
        _registration = _pool.WhenShort(Spill);
    }

    public override DataSchema Schema { get; }
    public override ulong Identity => _identity;

    public override int BlockCount
    {
        get
        {
            lock (_gate)
                return _blocks.Count;
        }
    }

    public override long BlockStart(int block)
    {
        lock (_gate)
            return _starts[block];
    }

    /// <summary>The bytes that have been written to disk.</summary>
    public long SpilledBytes => Interlocked.Read(ref _spilled);

    /// <summary>Adds a batch as the next block, and takes it: do not use it afterwards.</summary>
    /// <exception cref="InvalidOperationException">Rows have been read already, or the columns differ.</exception>
    public void Add(ColumnBatch batch)
    {
        bool taken = false;
        try
        {
            Schema.CheckSameColumns(batch.Schema);
            var memory = new HashSet<Block>();
            for (int c = 0; c < batch.Schema.Count; c++)
                batch[c].PoolMemory(memory);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_read)
                    throw new InvalidOperationException("Batches are added before the first one is read.");
                _blocks.Add(new() { Batch = batch, Rows = batch.Rows, Memory = memory.Sum(b => (long)b.Size) });
                _starts.Add(_starts[^1] + batch.Rows);
                taken = true;
            }
        }
        finally
        {
            if (!taken)
                batch.Dispose();
        }
    }

    /// <summary>
    /// Writes batches to disk, the first ones first, until about this many bytes of pool memory are given up. Gives how
    /// many were.
    /// </summary>
    // The pool asks this too, from any thread. Waiting for the lock is safe there: nothing asks the pool while holding it.
    public long Spill(long bytes = long.MaxValue)
    {
        lock (_gate)
            return Write(bytes);
    }

    private long Write(long bytes)
    {
        if (_disposed)
            return 0;
        long given = 0;
        for (; _oldest < _blocks.Count && given < bytes; _oldest++)
        {
            var block = _blocks[_oldest];
            // Memory that is not the pool's, such as a table's, is not given back by writing it.
            if (block.Batch is not { } batch || block.Memory == 0)
                continue;
            _file ??= Create();
            _file.Position = _file.Length;
            var columns = new (long At, int Length)[Schema.Count];
            using (var record = new MemoryStream())
            using (var writer = new BinaryWriter(record))
            {
                (long At, int Length) Part(Action write)
                {
                    record.SetLength(0);
                    write();
                    writer.Flush();
                    long at = _file.Position;
                    _file.Write(record.GetBuffer(), 0, (int)record.Length);
                    return (at, (int)record.Length);
                }

                var positions = Part(() => BatchSerializer.Write(batch.Sources, writer));
                for (int c = 0; c < columns.Length; c++)
                    columns[c] = Part(() => _serializer.Write(batch[c], writer));
                _file.Flush();
                (block.Positions, block.Columns) = (positions, columns);
            }
            Interlocked.Add(ref _spilled, block.Positions.Length + columns.Sum(c => (long)c.Length));
            block.Batch = null;
            batch.Dispose();
            given += block.Memory;
        }
        return given;
    }

    private FileStream Create()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new(Path.Combine(_directory, $"hpd-ml-spill-{Guid.NewGuid():N}.bin"), options);
    }

    public override ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        Held held;
        FileStream file;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _read = true;
            held = _blocks[block];
            if (held.Batch is { } batch)
                return new(new ColumnBatch(schema, [.. columns.Select(c => batch[c].Retain())], batch.Rows, block, batch.Sources));
            file = _file!;
        }

        // Outside the lock: reading rents memory, which may ask this table to write.
        RowPositions positions;
        using (var reader = Record(file, held.Positions))
            positions = BatchSerializer.ReadPositions(reader, held.Rows);
        var data = new List<ColumnData>(columns.Count);
        try
        {
            foreach (int c in columns)
                using (var reader = Record(file, held.Columns![c]))
                    data.Add(_serializer.Read(reader, Schema[c].Type, held.Rows, pool));
        }
        catch
        {
            foreach (var column in data)
                column.Dispose();
            throw;
        }
        return new(new ColumnBatch(schema, [.. data], held.Rows, block, positions));
    }

    private static BinaryReader Record(FileStream file, (long At, int Length) place)
    {
        var bytes = new byte[place.Length];
        for (int read = 0; read < bytes.Length;)
        {
            int more = RandomAccess.Read(file.SafeFileHandle, bytes.AsSpan(read), place.At + read);
            if (more == 0)
                throw new EndOfStreamException("The spill file has been cut short.");
            read += more;
        }
        return new(new MemoryStream(bytes, writable: false));
    }

    public void Dispose()
    {
        _registration.Dispose();
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var block in _blocks)
                block.Batch?.Dispose();
            _file?.Dispose();
        }
    }

    private sealed class Held
    {
        public ColumnBatch? Batch;                      // null once it is on disk
        public int Rows;
        public long Memory;
        public (long At, int Length) Positions;
        public (long At, int Length)[]? Columns;
    }
}
