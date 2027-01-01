namespace HPD.ML.DataSources;

using System.Runtime.ExceptionServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Writes data as an Apache Parquet file. Rows are gathered until they make a row group, which is then written column by
/// column, so the memory it takes is bounded by one row group however large the data is. It writes into a file beside
/// the one named, and renames that once all is written: a file of the name is only ever replaced by a whole one.
/// </summary>
/// <remarks>
/// <para>Every type that the Parquet reader gives is written and read back as it was, including missing values at any
/// depth, vectors with their shape and timestamps with their time zone (which others read as UTC). Categorical columns
/// are written as text, which is how they are read back.</para>
/// <para>Refused: sparse columns (the format has none), large values (references that are not followed), times and
/// timestamps in seconds (the format has no such unit), structs without fields, maps with a missing key, decimals with
/// more digits than their type says, and data without columns. Hidden columns and annotations, such as roles, are not
/// written.</para>
/// </remarks>
public static class ParquetWriter
{
    public static void Write(IDataHandle data, string path, ParquetWriteOptions? options = null, CancellationToken ct = default)
        => Write(data, path, options, ct, null);

    internal static void Write(IDataHandle data, string path, ParquetWriteOptions? options, CancellationToken ct,
        IReadOnlyDictionary<string, string>? values)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrEmpty(path);
        options ??= new();
        options.Check();

        var fields = data.Schema.Fields.Where(f => !f.IsHidden).ToArray();
        Check(fields);
        var notes = new List<Note>();
        var columns = fields.Select((f, i) => WriteNode.Build(f, notes, i)).ToArray();

        string full = Path.GetFullPath(path);
        string temporary = $"{full}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                using var writing = new Writing(file, columns, options);
                writing.Data(data, fields, ct);
                var metadata = values is null ? new Dictionary<string, string>() : new(values);
                if (notes.Count > 0)
                    metadata[Note.Key] = Note.Write(notes);
                writing.Finish(metadata);
                file.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, full, overwrite: true);
        }
        finally
        {
            // There only where writing did not finish.
            File.Delete(temporary);
        }
    }

    /// <summary>Throws if a column cannot be written.</summary>
    internal static void Check(IReadOnlyList<DataField> fields)
    {
        if (fields.Count == 0)
            throw new NotSupportedException("Data without columns cannot be written to Parquet.");
        if (fields.Select(f => f.Name).Distinct().Count() != fields.Count)
            throw new NotSupportedException("Two columns have the same name, which Parquet readers do not tell apart. Rename one.");
        for (int i = 0; i < fields.Count; i++)
            WriteNode.Build(fields[i], [], i);
    }

    /// <summary>One file being written.</summary>
    private sealed class Writing : IDisposable
    {
        private readonly Stream _file;
        private readonly WriteNode[] _columns;
        private readonly ParquetWriteOptions _options;
        // One for each thread that encodes, and with more than one, a place for each leaf's chunk until it is written.
        private readonly ChunkWriter[] _chunks;
        private readonly MemoryStream[] _held;
        private readonly (LeafBuffer Leaf, string[] Path, DataType Type)[] _leaves;
        private readonly MemoryReservation _reservation;
        private readonly List<(List<WrittenChunk> Chunks, int Rows)> _groups = [];
        private int _rows;
        private long _bytes, _total;

        public Writing(Stream file, WriteNode[] columns, ParquetWriteOptions options)
        {
            (_file, _columns, _options) = (file, columns, options);
            _leaves = [.. columns.SelectMany(LeavesOf)];
            _chunks = new ChunkWriter[Math.Min(options.Threads ?? Environment.ProcessorCount, _leaves.Length)];
            for (int i = 0; i < _chunks.Length; i++)
                _chunks[i] = new(options);
            _held = new MemoryStream[_chunks.Length > 1 ? _leaves.Length : 0];
            for (int i = 0; i < _held.Length; i++)
                _held[i] = new();
            _reservation = (options.Pool ?? BatchPool.Shared).Reserve();
            _file.Write("PAR1"u8);
        }

        public void Data(IDataHandle data, DataField[] fields, CancellationToken ct)
        {
            // Names are unique, so asking for them gives the visible columns in their order.
            var read = new ReadOptions { Columns = [.. fields.Select(f => f.Name)], Pool = _options.Pool, Threads = _options.Threads };
            foreach (var batch in data.Batches(read, ct))
                using (batch)
                {
                    int start = 0;
                    while (start < batch.Rows)
                    {
                        ct.ThrowIfCancellationRequested();
                        // The rows that still go into this row group, and at least one into an empty one.
                        // Mostly all the rest do, which is found column by column rather than row by row.
                        int end = start;
                        int most = Math.Min(batch.Rows - start, _options.RowGroupRows - _rows);
                        long all = 0;
                        for (int c = 0; c < _columns.Length; c++)
                            all += _columns[c].RangeBytes(batch[c], start, most);
                        if (_bytes + all <= _options.RowGroupBytes)
                        {
                            _bytes += all;
                            end += most;
                        }
                        else
                        while (end < batch.Rows && _rows + (end - start) < _options.RowGroupRows)
                        {
                            long bytes = 0;
                            for (int c = 0; c < _columns.Length; c++)
                                bytes += _columns[c].RowBytes(batch[c], end);
                            if (_bytes + bytes > _options.RowGroupBytes && _rows + (end - start) > 0)
                                break;
                            _bytes += bytes;
                            end++;
                        }
                        for (int c = 0; c < _columns.Length; c++)
                        {
                            var column = batch[c];
                            var node = _columns[c];
                            node.AddRows(column, start, end - start);
                        }
                        _rows += end - start;
                        Reserve();
                        if (end < batch.Rows || _rows >= _options.RowGroupRows)
                            Group(ct);
                        start = end;
                    }
                }
            if (_rows > 0)
                Group(ct);
        }

        // What the buffers hold counts against the pool's budget.
        private void Reserve()
        {
            long held = 0;
            foreach (var chunks in _chunks)
                held += chunks.Memory;
            foreach (var chunk in _held)
                held += chunk.Capacity;
            foreach (var column in _columns)
                foreach (var leaf in column.Leaves)
                    held += leaf.Memory;
            if (held > _reservation.Bytes)
                _reservation.Grow(held - _reservation.Bytes);
        }

        private void Group(CancellationToken ct)
        {
            var chunks = Chunks(ct);
            _groups.Add((chunks, _rows));
            _total += _rows;
            Reserve();
            foreach (var column in _columns)
                foreach (var leaf in column.Leaves)
                    leaf.Clear();
            (_rows, _bytes) = (0, 0);
        }

        private static IEnumerable<(LeafBuffer, string[], DataType)> LeavesOf(WriteNode node)
            => node.Leaf is { } leaf ? [(leaf, node.LeafPath, node.Type)] : node.Children.SelectMany(LeavesOf);

        // Writes the row group's chunks in the columns' order, whichever way they are encoded.
        private List<WrittenChunk> Chunks(CancellationToken ct)
        {
            var chunks = new WrittenChunk[_leaves.Length];
            // What encoding at once takes beside the gathered rows, at most: each chunk held compressed, and buffers for
            // each thread. Where the pool's budget has no room for it, one column is done after another, which needs less.
            using var extra = (_options.Pool ?? BatchPool.Shared).Reserve();
            bool together = _chunks.Length > 1 && extra.TryGrow(2 * _bytes + _chunks.Length
                * (8L * _rows + 4 * Math.Min(_options.PageBytes, _bytes) + 6 * Math.Min(_options.DictionaryBytes, _bytes)));
            // A row that is over the limit on its own may give chunks that only a file holds.
            if (!together || _bytes > _options.RowGroupBytes)
            {
                for (int i = 0; i < chunks.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (leaf, path, type) = _leaves[i];
                    chunks[i] = _chunks[0].Write(leaf, path, type, _rows, _file);
                }
                return [.. chunks];
            }
            int next = -1;
            try
            {
                Parallel.For(0, _chunks.Length, new ParallelOptions { MaxDegreeOfParallelism = _chunks.Length, CancellationToken = ct }, worker =>
                {
                    for (int i; (i = Interlocked.Increment(ref next)) < _leaves.Length;)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (leaf, path, type) = _leaves[i];
                        _held[i].SetLength(0);
                        chunks[i] = _chunks[worker].Write(leaf, path, type, _rows, _held[i]);
                    }
                });
            }
            catch (AggregateException errors)
            {
                ExceptionDispatchInfo.Throw(errors.InnerExceptions[0]);
            }
            // What is held now is counted as it is, in place of the estimate.
            extra.Dispose();
            Reserve();
            for (int i = 0; i < chunks.Length; i++)
            {
                chunks[i].Move(_file.Position);
                _file.Write(_held[i].GetBuffer(), 0, (int)_held[i].Length);
            }
            return [.. chunks];
        }

        public void Finish(IReadOnlyDictionary<string, string> values)
        {
            var t = new ThriftWriter();
            var places = _options.PageIndex ? PageIndex(t) : null;
            Footer.Write(t, _columns, _groups, _total, places, Compression.CodecOf(_options.Compression), values);
            _file.Write(t.Written);
            Span<byte> end = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(end, t.Written.Length);
            "PAR1"u8.CopyTo(end[4..]);
            _file.Write(end);
        }

        // All column indexes, then all offset indexes, between the row groups and the footer.
        private Dictionary<WrittenChunk, Footer.IndexPlace> PageIndex(ThriftWriter t)
        {
            var places = new Dictionary<WrittenChunk, Footer.IndexPlace>(ReferenceEqualityComparer.Instance);
            foreach (var chunk in _groups.SelectMany(g => g.Chunks))
            {
                var place = places[chunk] = new();
                if (chunk.Index is not { Count: > 0 } pages)
                    continue;
                t.Clear();
                Footer.ColumnIndex(t, pages, chunk.Leaf.Floating);
                (place.ColumnOffset, place.ColumnLength) = (_file.Position, t.Written.Length);
                _file.Write(t.Written);
            }
            foreach (var chunk in _groups.SelectMany(g => g.Chunks))
            {
                var place = places[chunk];
                t.Clear();
                Footer.OffsetIndex(t, chunk.Pages);
                (place.OffsetOffset, place.OffsetLength) = (_file.Position, t.Written.Length);
                _file.Write(t.Written);
            }
            t.Clear();
            return places;
        }

        public void Dispose()
        {
            foreach (var chunks in _chunks)
                chunks.Dispose();
            _reservation.Dispose();
        }
    }
}
