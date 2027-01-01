namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using HPD.ML.Abstractions;

/// <summary>The minimum, maximum and counts of a page or a column chunk.</summary>
internal record struct Bounds
{
    public long Nulls, Nans;
    /// <summary>The numbers of the smallest and largest value, -1 where there is none that counts.</summary>
    public int Min = -1, Max = -1;

    public Bounds() { }
}

/// <summary>What the footer and the page index say of a written column chunk.</summary>
internal sealed class WrittenChunk
{
    public required LeafBuffer Leaf;
    public required string[] Path;
    public long Values, Uncompressed, Compressed, DataPage, DictionaryPage;
    public bool Dictionary;
    public long Nulls, Nans;
    public byte[]? Min, Max;
    public bool MinExact, MaxExact;
    public List<(long Offset, int Size, long FirstRow)> Pages = [];
    /// <summary>For the column index, or null where a page has values that no minimum covers.</summary>
    public List<(bool Empty, byte[] Min, byte[] Max, long Nulls, long Nans)>? Index = [];

    /// <summary>Moves the offsets by where a chunk that was written on its own comes to be.</summary>
    public void Move(long by)
    {
        if (Dictionary)
            DictionaryPage += by;
        DataPage += by;
        var pages = CollectionsMarshal.AsSpan(Pages);
        for (int i = 0; i < pages.Length; i++)
            pages[i].Offset += by;
    }
}

/// <summary>
/// Writes the buffered values of one leaf as a column chunk. The whole chunk is at hand, so whether it gets a
/// dictionary is decided once and no chunk changes its encoding on the way.
/// </summary>
internal sealed class ChunkWriter(ParquetWriteOptions options) : IDisposable
{
    private const int StatisticsBytes = 64;

    private readonly Appending<byte> _page = new();
    private readonly Appending<byte> _packed = new();
    private readonly Appending<byte> _levels = new();
    private readonly Appending<int> _codes = new();
    private readonly Appending<int> _entries = new();       // for each code, the number of the value that is its first
    private readonly ThriftWriter _header = new();
    private readonly DictionaryTable _table = new();
    private readonly PageCompressor _compressor = new(options.Compression);

    public long Memory => _page.Capacity + _packed.Capacity + _levels.Capacity + _codes.Capacity + _entries.Capacity + _table.Memory;

    public void Dispose() => _compressor.Dispose();

    private Stream _file = Stream.Null;

    /// <summary>Writes a chunk at the place where <paramref name="file"/> is, which its offsets are in.</summary>
    public WrittenChunk Write(LeafBuffer leaf, string[] path, DataType type, int rows, Stream file)
    {
        _file = file;
        var chunk = new WrittenChunk { Leaf = leaf, Path = path, Values = leaf.Definitions.Count };
        bool dictionary = Dictionary(leaf);
        chunk.Dictionary = dictionary;
        int width = dictionary ? Math.Max(1, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(_entries.Count - 1, 0))) : 0;

        if (dictionary)
        {
            chunk.DictionaryPage = file.Position;
            _page.Clear();
            foreach (int value in _entries.Written)
                leaf.Plain(value, value + 1, _page);
            Page(chunk, PageHeader.DictionaryPage, _entries.Count, ParquetEncoding.Plain);
        }
        chunk.DataPage = file.Position;

        var definitions = leaf.Definitions.Written;
        var repetitions = leaf.Repetitions.Written;
        var whole = new Bounds();
        int entry = 0, value0 = 0;
        long row = 0;
        // What a value adds to a page: the same for each, or -1 where it has to be asked.
        int size = dictionary ? (width + 7) / 8 : leaf.FixedPlain;
        while (entry < definitions.Length)
        {
            // A page ends where it is full, and only where a row ends.
            int first = entry, value = value0;
            long firstRow = row, bytes = 0;
            int pageRows = 0;
            do
            {
                do
                {
                    if (definitions[entry] == leaf.MaxDefinition)
                    {
                        bytes += size >= 0 ? size : leaf.LengthPlain(value);
                        value++;
                    }
                    entry++;
                }
                while (entry < definitions.Length && leaf.MaxRepetition > 0 && repetitions[entry] != 0);
                pageRows++;
                row++;
            }
            while (entry < definitions.Length && pageRows < options.PageRows
                && bytes + (entry - first) * (leaf.MaxRepetition > 0 ? 2 : 1) / 4 < options.PageBytes);
            var bounds = new Bounds { Nulls = entry - first - (value - value0) };
            leaf.Scan(value0, value, ref bounds);

            _page.Clear();
            if (leaf.MaxRepetition > 0)
                Levels(repetitions[first..entry], leaf.MaxRepetition);
            if (leaf.MaxDefinition > 0)
                Levels(definitions[first..entry], leaf.MaxDefinition);
            if (dictionary)
            {
                _page.Add((byte)width);
                RleWriter.Write(_codes.Written[value0..value], width, _page);
            }
            else
                leaf.Plain(value0, value, _page);

            long at = file.Position;
            Page(chunk, PageHeader.DataPage, entry - first, dictionary ? ParquetEncoding.RleDictionary : ParquetEncoding.Plain);
            chunk.Pages.Add((at, checked((int)(file.Position - at)), firstRow));
            Index(chunk, leaf, type, bounds);

            chunk.Nulls += bounds.Nulls;
            chunk.Nans += bounds.Nans;
            if (bounds.Min >= 0)
            {
                if (whole.Min < 0 || leaf.Compare(bounds.Min, whole.Min) < 0)
                    whole.Min = bounds.Min;
                if (whole.Max < 0 || leaf.Compare(bounds.Max, whole.Max) > 0)
                    whole.Max = bounds.Max;
            }
            value0 = value;
        }
        if (row != rows)
            throw new InvalidOperationException($"Column '{path[0]}' has {row} rows where the row group has {rows}.");

        if (whole.Min >= 0)
        {
            (chunk.Min, chunk.MinExact) = Bound(leaf, type, whole.Min, false);
            (chunk.Max, chunk.MaxExact) = Bound(leaf, type, whole.Max, true);
        }
        return chunk;
    }

    // V1 data pages: each kind of level after its length.
    private void Levels(ReadOnlySpan<byte> levels, int most)
    {
        _levels.Clear();
        RleWriter.Write(levels, 32 - BitOperations.LeadingZeroCount((uint)most), _levels);
        BinaryPrimitives.WriteInt32LittleEndian(_page.Extend(4), _levels.Count);
        _page.Append(_levels.Written);
    }

    /// <summary>Compresses what is in the page buffer and writes it after its header.</summary>
    private void Page(WrittenChunk chunk, int kind, int values, ParquetEncoding encoding)
    {
        var body = _page.Written;
        if (options.Compression != ParquetCompression.None)
        {
            _packed.Clear();
            var to = _packed.Extend(Compression.Bound(options.Compression, body.Length));
            body = to[.._compressor.Compress(body, to)];
        }

        _header.Clear();
        _header.I32(1, kind);
        _header.I32(2, _page.Count);
        _header.I32(3, body.Length);
        if (options.PageChecksums)
            _header.I32(4, unchecked((int)Crc32.HashToUInt32(body)));
        _header.Struct(kind == PageHeader.DictionaryPage ? 7 : 5);
        _header.I32(1, values);
        _header.I32(2, (int)encoding);
        if (kind == PageHeader.DataPage)
        {
            _header.I32(3, (int)ParquetEncoding.Rle);
            _header.I32(4, (int)ParquetEncoding.Rle);
        }
        _header.End();
        _header.Stop();

        _file.Write(_header.Written);
        _file.Write(body);
        chunk.Uncompressed += _header.Written.Length + (long)_page.Count;
        chunk.Compressed += _header.Written.Length + (long)body.Length;
    }

    private void Index(WrittenChunk chunk, LeafBuffer leaf, DataType type, Bounds bounds)
    {
        if (chunk.Index is null)
            return;
        if (bounds.Min >= 0)
            chunk.Index.Add((false, Bound(leaf, type, bounds.Min, false).Value, Bound(leaf, type, bounds.Max, true).Value, bounds.Nulls, bounds.Nans));
        else if (bounds.Nans == 0)
            chunk.Index.Add((true, [], [], bounds.Nulls, 0));
        else
            chunk.Index = null;             // only NaN, which has no minimum
    }

    /// <summary>
    /// A bound as statistics hold it. A long text is cut, and what is left of a maximum raised, so that it still is one.
    /// </summary>
    private static (byte[] Value, bool Exact) Bound(LeafBuffer leaf, DataType type, int value, bool maximum)
    {
        var bytes = leaf.Bytes(value);
        // -0 and 0 are equal, and a reader may compare either: a minimum of 0 is written as -0, a maximum of -0 as 0.
        if (leaf.Floating)
        {
            var copy = bytes.ToArray();
            if (copy.AsSpan(0, copy.Length - 1).IndexOfAnyExcept((byte)0) < 0 && copy[^1] is 0 or 0x80)
                copy[^1] = maximum ? (byte)0 : (byte)0x80;
            return (copy, true);
        }
        if (leaf.Physical != PhysicalType.ByteArray || bytes.Length <= StatisticsBytes)
            return (bytes.ToArray(), true);

        bool text = type.Kind is DataKind.Text or DataKind.Categorical;
        int length = StatisticsBytes;
        while (text && length > 0 && (bytes[length] & 0xC0) == 0x80)
            length--;
        if (!maximum)
            return (bytes[..length].ToArray(), false);
        if (!text)
        {
            int last = bytes[..length].LastIndexOfAnyExcept((byte)0xFF);
            if (last < 0)
                return (bytes.ToArray(), true);
            var raised = bytes[..(last + 1)].ToArray();
            raised[last]++;
            return (raised, false);
        }
        var prefix = Encoding.UTF8.GetString(bytes[..length]).EnumerateRunes().ToList();
        for (int i = prefix.Count - 1; i >= 0; i--)
        {
            int next = prefix[i].Value + 1;
            if (next == 0xD800)
                next = 0xE000;
            if (next > 0x10FFFF)
                continue;
            prefix[i] = new Rune(next);
            return (Encoding.UTF8.GetBytes(string.Concat(prefix.Take(i + 1))), false);
        }
        return (bytes.ToArray(), true);
    }

    /// <summary>
    /// Finds the chunk's distinct values and each value's code, and says whether a dictionary of them is allowed and
    /// makes the chunk smaller.
    /// </summary>
    private bool Dictionary(LeafBuffer leaf)
    {
        _codes.Clear();
        _entries.Clear();
        int values = leaf.Values;
        if (options.DictionaryBytes == 0 || values == 0 || leaf.Physical == PhysicalType.Boolean)
            return false;
        if (!leaf.Encode(_table, options.DictionaryBytes, _codes.Extend(values), _entries))
            return false;
        long bytes = 0;
        foreach (int value in _entries.Written)
            bytes += leaf.LengthPlain(value);
        int width = Math.Max(1, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(_entries.Count - 1, 0)));
        return bytes + ((long)values * width + 7) / 8 < leaf.PlainBytes(0, values);
    }
}
