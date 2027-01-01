namespace HPD.ML.DataSources;

using System.Buffers;
using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// A text file of records, read in blocks of <see cref="BlockRows"/> records. Opening it passes over it once, to find
/// where the blocks start and to tell its content apart from others.
/// </summary>
public abstract class TextFileSource : ScanNode
{
    internal const int BlockRows = 4096;

    private readonly string _path;
    private readonly byte[]? _content;                  // the file as UTF-8 in memory, where it cannot be read in place
    private readonly (long Length, DateTime Written) _opened;
    private readonly ulong _hash;

    private protected TextFileSource(string path, Encoding encoding, bool keep)
    {
        _path = path;
        _opened = Stamp();
        var start = new byte[2];
        using (var file = File.OpenRead(path))
            file.ReadAtLeast(start, 2, throwOnEndOfStream: false);
        bool utf16 = start is [0xFF, 0xFE] or [0xFE, 0xFF];
        if (utf16 || encoding.CodePage != Encoding.UTF8.CodePage)
        {
            using var reader = new StreamReader(path, encoding, detectEncodingFromByteOrderMarks: true);
            _content = Encoding.UTF8.GetBytes(reader.ReadToEnd());
        }
        else if (keep)
            _content = File.ReadAllBytes(path);
        _hash = Hash();
    }

    /// <summary>Where each block starts in the bytes, and where the last ends. Set on opening.</summary>
    private protected long[] Offsets { get; set; } = [0];
    private protected long Records { get; set; }

    public override int BlockCount => Offsets.Length - 1;
    public override long BlockStart(int block) => Math.Min((long)block * BlockRows, Records);
    public override ulong Identity => SeededRandom.Key(_hash, (ulong)Records);

    private protected string Path => _path;

    /// <summary>The options that change what the file's bytes are read as, as text.</summary>
    internal abstract string Settings { get; }

    private protected Stream Open() => _content is null ? File.OpenRead(_path) : new MemoryStream(_content, writable: false);

    private (long, DateTime) Stamp()
    {
        var file = new FileInfo(_path);
        return (file.Length, file.LastWriteTimeUtc);
    }

    private ulong Hash()
    {
        using var stream = Open();
        var buffer = new byte[1 << 20];
        ulong hash = 14695981039346656037;
        int read;
        while ((read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)) > 0)
        {
            int i = 0;
            for (; i + 8 <= read; i += 8)
                hash = (hash ^ BitConverter.ToUInt64(buffer, i)) * 1099511628211;
            for (; i < read; i++)
                hash = (hash ^ buffer[i]) * 1099511628211;
            hash ^= hash >> 31;
        }
        return hash;
    }

    /// <summary>The bytes of a block, in a rented array that the caller returns.</summary>
    private protected (byte[] Buffer, int Length) ReadBytes(int block)
    {
        if (_content is null && Stamp() != _opened)
            throw new IOException($"'{_path}' changed since it was opened. Open it again.");
        int length = checked((int)(Offsets[block + 1] - Offsets[block]));
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        using var stream = Open();
        stream.Position = Offsets[block];
        stream.ReadExactly(buffer, 0, length);
        return (buffer, length);
    }

    private protected int RowsOf(int block) => (int)(BlockStart(block + 1) - BlockStart(block));

    public override ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var builders = new FieldColumn[columns.Count];
        var data = new ColumnData[columns.Count];
        try
        {
            for (int i = 0; i < builders.Length; i++)
                builders[i] = FieldColumn.For(Schema[columns[i]].Type, pool);
            Decode(block, columns, builders);
            for (int i = 0; i < builders.Length; i++)
                data[i] = builders[i].Finish();
        }
        catch
        {
            foreach (var column in data)
                column?.Dispose();
            throw;
        }
        finally
        {
            foreach (var builder in builders)
                builder?.Dispose();
        }
        var schema = new DataSchema(columns.Select(c => Schema[c]));
        return new(new ColumnBatch(schema, data, RowsOf(block), block, RowPositions.Range(0, BlockStart(block), RowsOf(block))));
    }

    /// <summary>Adds the fields of a block's records to the builders of the columns asked for.</summary>
    private protected abstract void Decode(int block, IReadOnlyList<int> columns, FieldColumn[] builders);
}
