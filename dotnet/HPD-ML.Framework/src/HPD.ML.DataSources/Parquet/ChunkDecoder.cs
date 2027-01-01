namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using System.IO.Hashing;
using System.Numerics;
using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>A leaf column of the file as its pages have it.</summary>
internal sealed record Leaf(int Column, PhysicalType Physical, int TypeLength, int MaxDefinition, int MaxRepetition)
{
    /// <summary>The bytes of one stored value, or 0 for byte arrays. A boolean is decoded to a byte.</summary>
    public int Width => Physical switch
    {
        PhysicalType.Boolean => 1,
        PhysicalType.Int32 or PhysicalType.Float => 4,
        PhysicalType.Int64 or PhysicalType.Double => 8,
        PhysicalType.Int96 => 12,
        PhysicalType.FixedLenByteArray => TypeLength,
        _ => 0
    };
}

/// <summary>
/// One column chunk as levels and the values that are present, packed, for the rows that are wanted: all of them, or a
/// selection, of which the others are passed over without being decoded.
/// </summary>
internal sealed class ChunkDecoder
{
    private readonly Leaf _leaf;
    private readonly Codec _codec;
    private readonly ParquetOptions _options;
    private readonly ReadMemory _memory;

    private Growing<byte>? _page, _dictionaryBytes, _previous;
    private Growing<int>? _dictionaryEnds;
    private Growing<long>? _lengths, _suffixLengths;
    private int _dictionaryCount = -1;
    private byte[] _definitionScratch = [], _repetitionScratch = [];

    /// <param name="keepDictionary">Keep a byte array column as codes while every page uses the dictionary.</param>
    public ChunkDecoder(Leaf leaf, Codec codec, ParquetOptions options, ReadMemory memory, bool keepDictionary)
    {
        (_leaf, _codec, _options, _memory) = (leaf, codec, options, memory);
        Definitions = new(memory);
        Repetitions = new(memory);
        Fixed = new(memory);
        Data = new(memory);
        Ends = new(memory);
        if (keepDictionary && leaf.Physical == PhysicalType.ByteArray)
            Codes = new(memory);
    }

    /// <summary>One for each entry, where the column can be missing or repeated.</summary>
    public Growing<byte> Definitions { get; }
    public Growing<byte> Repetitions { get; }
    /// <summary>The entries of the rows wanted: values, missing values and empty lists.</summary>
    public int Entries { get; private set; }
    /// <summary>The values that are there.</summary>
    public int Present { get; private set; }
    /// <summary>The bytes of fixed-width values.</summary>
    public Growing<byte> Fixed { get; }
    /// <summary>The bytes of byte arrays, and where each ends.</summary>
    public Growing<byte> Data { get; }
    public Growing<int> Ends { get; }
    /// <summary>The codes of the values, if they are all in the dictionary.</summary>
    public Growing<int>? Codes { get; private set; }

    public int DictionaryCount => _dictionaryCount;
    public ReadOnlySpan<byte> Entry(int code)
    {
        var ends = _dictionaryEnds!.Written;
        int start = code == 0 ? 0 : ends[code - 1];
        return _dictionaryBytes!.Written[start..ends[code]];
    }

    /// <param name="bytes">The chunk, from its first page.</param>
    /// <param name="values">The number of entries that the footer says the chunk has.</param>
    /// <param name="selection">The rows wanted, rising; null for all.</param>
    /// <param name="start">Where the chunk is in the file, for messages.</param>
    public void Decode(ReadOnlyMemory<byte> bytes, long values, int rows, int[]? selection, long start)
    {
        if (values < rows || values > int.MaxValue || (_leaf.MaxRepetition == 0 && values != rows))
            throw Damaged($"it is said to have {values} values for {rows} rows");
        int wanted = selection?.Length ?? rows;
        if (_leaf.MaxRepetition == 0)
        {
            if (_leaf.MaxDefinition > 0)
                Definitions.Reserve(wanted);
            if (_leaf.Width > 0)
                Fixed.Reserve((long)wanted * _leaf.Width);
            else if (Codes is not null)
                Codes.Reserve(wanted);
            else
                Ends.Reserve(wanted);
        }

        int at = 0, next = 0, row = -1;       // next: the first of the selection not yet passed
        long seen = 0;
        bool chosen = false, first = true;
        for (int number = 0; seen < values; number++)
        {
            if (selection is not null && (selection.Length == 0 || row > selection[^1]))
                return;
            if (at >= bytes.Length)
                throw Damaged("its pages end before all values are read");
            PageHeader header;
            int headerLength;
            try
            {
                header = PageHeader.Parse(bytes.Span[at..], out headerLength);
            }
            catch (InvalidDataException error)
            {
                throw Damaged($"a page header cannot be read ({error.Message})");
            }
            at += headerLength;
            if (header.Compressed > bytes.Length - at)
                throw Damaged("a page is said to be longer than its column");
            var page = bytes.Slice(at, header.Compressed);
            int headerAt = at - headerLength;
            at += header.Compressed;
            int limit = header.Type == PageHeader.DictionaryPage ? _options.MaxDictionaryBytes : _options.MaxPageBytes;
            if (header.Uncompressed > limit || header.Compressed > limit)
                throw new InvalidDataException(
                    $"A page of {Math.Max(header.Uncompressed, header.Compressed):N0} bytes is over the limit of {limit:N0}. " +
                    "Raise the limit in ParquetOptions if the file is sound.");

            if (header.Type == PageHeader.IndexPage)
                continue;
            if (header.Type == PageHeader.DictionaryPage)
            {
                if (!first)
                    throw Damaged("its dictionary is not its first page");
                first = false;
                Check(header, page.Span, number, start + headerAt);
                Dictionary(header, page);
                continue;
            }
            first = false;
            if (header.Type is not (PageHeader.DataPage or PageHeader.DataPageV2))
                throw Damaged($"it has a page of kind {header.Type}");
            int n = header.Values;
            if (n > values - seen)
                throw Damaged("its pages hold more values than the footer says");
            seen += n;

            // A page of a column that does not repeat is as many rows as values, so one that nothing is wanted of is not opened.
            if (_leaf.MaxRepetition == 0 && selection is not null)
            {
                int firstRow = row + 1;
                while (next < selection.Length && selection[next] < firstRow)
                    next++;
                if (next >= selection.Length || selection[next] >= firstRow + n)
                {
                    row += n;
                    continue;
                }
            }
            Check(header, page.Span, number, start + headerAt);
            DataPage(header, page, selection, ref next, ref row, ref chosen);
        }
        if (row != rows - 1)
            throw Damaged($"it holds {row + 1} rows of {rows}");
    }

    /// <summary>
    /// A page that is about to be used against its checksum, where it has one. Before anything reads its bytes, so that
    /// damage is named as damage and not as whatever it makes the decoder trip over.
    /// </summary>
    private void Check(PageHeader header, ReadOnlySpan<byte> page, int number, long at)
    {
        if (header.Crc is { } expected && _options.VerifyPageChecksums && Crc32.HashToUInt32(page) is var found && found != expected)
            throw Damaged(
                $"page {number} (counting from 0; a {(header.Type == PageHeader.DictionaryPage ? "dictionary" : "data")} page at byte " +
                $"{at} of the file) does not match its checksum: its bytes give {found:x8}, its header says {expected:x8}");
    }

    private void Dictionary(PageHeader header, ReadOnlyMemory<byte> page)
    {
        if (header.Encoding is not (ParquetEncoding.Plain or ParquetEncoding.PlainDictionary))
            throw new NotSupportedException($"A dictionary in {header.Encoding} is not read.");
        var bytes = _codec == Codec.Uncompressed ? Same(page, header.Uncompressed) : Open(ref _dictionaryBytes, page, header.Uncompressed);
        int count = header.Values;
        _dictionaryCount = count;
        if (_leaf.Width > 0)
        {
            int length = _leaf.Physical == PhysicalType.Boolean ? throw Damaged("it has a dictionary of booleans") : _leaf.Width;
            if ((long)count * length > bytes.Length)
                throw Damaged("its dictionary is shorter than its number of entries");
            var kept = new Growing<byte>(_memory);
            kept.Append(bytes.Span[..(count * length)]);
            _dictionaryBytes = kept;
        }
        else
        {
            if ((long)count * 4 > bytes.Length)
                throw Damaged("its dictionary is shorter than its number of entries");
            var data = new Growing<byte>(_memory);
            var ends = new Growing<int>(_memory);
            data.Reserve(bytes.Length - 4L * count);
            ends.Reserve(count);
            var decoder = new PlainBinary(bytes);
            for (int i = 0; i < count; i++)
            {
                data.Append(decoder.Next());
                ends.Add(data.Count);
            }
            (_dictionaryBytes, _dictionaryEnds) = (data, ends);
        }
    }

    private ReadOnlyMemory<byte> Same(ReadOnlyMemory<byte> page, int size)
        => page.Length == size ? page : throw Damaged("an uncompressed page has two sizes");

    private ReadOnlyMemory<byte> Open(ref Growing<byte>? buffer, ReadOnlyMemory<byte> page, int size)
    {
        // Nothing, such as the values of a page of missing values, is not a stream of any codec.
        if (size == 0)
            return default;
        buffer ??= new(_memory);
        buffer.Clear();
        buffer.Reserve(size);
        var to = buffer.Extend(size);
        Compression.Decompress(_codec, page, to);
        return buffer.WrittenMemory;
    }

    private void DataPage(PageHeader header, ReadOnlyMemory<byte> page, int[]? selection, ref int next, ref int row, ref bool chosen)
    {
        int n = header.Values;
        int maxDefinition = _leaf.MaxDefinition, maxRepetition = _leaf.MaxRepetition;
        ReadOnlyMemory<byte> values;
        var definitions = Scratch(ref _definitionScratch, maxDefinition > 0 ? n : 0);
        var repetitions = Scratch(ref _repetitionScratch, maxRepetition > 0 ? n : 0);

        if (header.Type == PageHeader.DataPage)
        {
            var bytes = _codec == Codec.Uncompressed ? Same(page, header.Uncompressed) : Open(ref _page, page, header.Uncompressed);
            int at = 0;
            if (maxRepetition > 0)
                at += Levels(bytes[at..], header.RepetitionEncoding, maxRepetition, repetitions);
            if (maxDefinition > 0)
                at += Levels(bytes[at..], header.DefinitionEncoding, maxDefinition, definitions);
            values = bytes[at..];
        }
        else
        {
            int levels = header.RepetitionBytes, definition = header.DefinitionBytes;
            if (levels < 0 || definition < 0 || (long)levels + definition > Math.Min(page.Length, header.Uncompressed))
                throw Damaged("the levels of a page are longer than the page");
            if (maxRepetition > 0)
                Runs(page[..levels], maxRepetition, repetitions);
            if (maxDefinition > 0)
                Runs(page.Slice(levels, definition), maxDefinition, definitions);
            var rest = page[(levels + definition)..];
            int size = header.Uncompressed - levels - definition;
            values = _codec == Codec.Uncompressed || !header.IsCompressed ? Same(rest, size) : Open(ref _page, rest, size);
        }

        int present = maxDefinition == 0 ? n : definitions.AsSpan().Count((byte)maxDefinition);
        var decoder = Values(header.Encoding, values, present);

        // Runs of entries that are all wanted or all not.
        for (int start = 0; start < n;)
        {
            int end = start;
            bool wanted = true;
            if (selection is null)
            {
                end = n;
                if (maxRepetition == 0)
                    row += n;
                else
                    foreach (byte level in repetitions)
                        row += level == 0 ? 1 : 0;
                if (maxRepetition > 0 && row < 0)
                    throw Damaged("its first entry does not begin a row");
            }
            else
            {
                for (; end < n; end++)
                {
                    bool here = chosen;
                    if (maxRepetition == 0 || repetitions[end] == 0)
                    {
                        int number = row + 1;
                        while (next < selection.Length && selection[next] < number)
                            next++;
                        here = next < selection.Length && selection[next] == number;
                        if (end > start && here != wanted)
                            break;
                        row = number;
                        chosen = here;
                    }
                    else if (row < 0)
                        throw Damaged("its first entry does not begin a row");
                    wanted = here;
                }
            }

            int count = end - start;
            int there = maxDefinition == 0 ? count : definitions.AsSpan(start, count).Count((byte)maxDefinition);
            if (wanted)
            {
                if (maxDefinition > 0)
                    Definitions.Append(definitions.AsSpan(start, count));
                if (maxRepetition > 0)
                    Repetitions.Append(repetitions.AsSpan(start, count));
                Entries = checked(Entries + count);
                Take(decoder, header.Encoding, there);
            }
            else
                decoder.Skip(there);
            start = end;
        }
    }

    // A page header says how many levels there are, so the room for them is counted before it is taken.
    private ArraySegment<byte> Scratch(ref byte[] array, int count)
    {
        if (array.Length < count)
            array = _memory.Rent<byte>(count);
        return new(array, 0, count);
    }

    /// <summary>Levels of a page of the first kind, and how many bytes they took.</summary>
    private int Levels(ReadOnlyMemory<byte> bytes, ParquetEncoding encoding, int most, ArraySegment<byte> into)
    {
        if (encoding != ParquetEncoding.Rle)
            throw new NotSupportedException($"Levels in {encoding}, which old writers made, are not read.");
        if (bytes.Length < 4)
            throw Damaged("a page is too short for its levels");
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.Span);
        if ((uint)length > (uint)(bytes.Length - 4))
            throw Damaged("the levels of a page are longer than the page");
        Runs(bytes.Slice(4, length), most, into);
        return 4 + length;
    }

    private void Runs(ReadOnlyMemory<byte> bytes, int most, ArraySegment<byte> into)
    {
        new RleDecoder(bytes, BitOperations.Log2((uint)most) + 1).Read(into.AsSpan());
        if (into.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)most))
            throw Damaged($"a level is over {most}");
    }

    private ValueDecoder Values(ParquetEncoding encoding, ReadOnlyMemory<byte> bytes, int present)
    {
        var physical = _leaf.Physical;
        int width = _leaf.Width;
        bool binary = physical == PhysicalType.ByteArray;
        if (encoding is ParquetEncoding.RleDictionary or ParquetEncoding.PlainDictionary)
        {
            if (_dictionaryCount < 0)
                throw Damaged("a page uses a dictionary that it does not have");
            if (present == 0)
                return new PlainFixed(default, 1);
            if (bytes.Length == 0)
                throw Bits.Short();
            var codes = new RleDecoder(bytes[1..], bytes.Span[0]);
            return new DictionaryCodes(codes, this, width);
        }
        switch (encoding)
        {
            case ParquetEncoding.Plain when binary: return new PlainBinary(bytes);
            case ParquetEncoding.Plain when physical == PhysicalType.Boolean: return new PlainBoolean(bytes);
            case ParquetEncoding.Plain: return new PlainFixed(bytes, width);
            case ParquetEncoding.Rle when physical == PhysicalType.Boolean:
                if (present == 0)
                    return new PlainBoolean(default);
                if (bytes.Length < 4 || (uint)BinaryPrimitives.ReadInt32LittleEndian(bytes.Span) > (uint)(bytes.Length - 4))
                    throw Bits.Short();
                return new RleBoolean(new RleDecoder(bytes.Slice(4, BinaryPrimitives.ReadInt32LittleEndian(bytes.Span)), 1));
            case ParquetEncoding.ByteStreamSplit when !binary && physical is not PhysicalType.Boolean:
                if (bytes.Length % width != 0 || bytes.Length / width != present)
                    throw Damaged("a page of split streams has another number of bytes than its values take");
                return new SplitStreams(bytes, width);
            case ParquetEncoding.DeltaBinaryPacked when physical is PhysicalType.Int32 or PhysicalType.Int64:
                if (present == 0)
                    return new DeltaIntegers(default, width);
                Delta.Decode(bytes.Span, present, _lengths ??= new(_memory));
                return new DeltaIntegers(_lengths.WrittenMemory, width);
            case ParquetEncoding.DeltaLengthByteArray when binary:
                return present == 0 ? new PlainBinary(default) : DeltaLengths(bytes, present);
            case ParquetEncoding.DeltaByteArray when binary || physical == PhysicalType.FixedLenByteArray:
                if (present == 0)
                    return new PlainBinary(default);
                int used = Delta.Decode(bytes.Span, present, _suffixLengths ??= new(_memory));
                var prefixes = _suffixLengths.WrittenMemory;
                (_suffixLengths, _previous) = (null, new(_memory));
                var suffixes = DeltaLengths(bytes[used..], present);
                return new DeltaBinary(prefixes, suffixes, _previous);
            default:
                throw new NotSupportedException($"Values of {physical} in the {encoding} encoding are not read.");
        }
    }

    private DeltaLengthBinary DeltaLengths(ReadOnlyMemory<byte> bytes, int present)
    {
        int used = Delta.Decode(bytes.Span, present, _lengths ??= new(_memory));
        return new(_lengths.WrittenMemory, bytes[used..]);
    }

    private void Take(ValueDecoder decoder, ParquetEncoding encoding, int count)
    {
        if (count == 0)
            return;
        Present += count;
        if (decoder is DictionaryCodes dictionary)
        {
            if (Codes is not null)
                dictionary.Codes(Codes.Extend(count));
            else if (_leaf.Width > 0)
                dictionary.Read(Fixed.Extend((long)count * _leaf.Width), count);
            else
                for (int i = 0; i < count; i++)
                {
                    Data.Append(dictionary.Next());
                    Ends.Add(Data.Count);
                }
            return;
        }

        // A page that does not use the dictionary: what was kept as codes becomes bytes, and stays so.
        if (Codes is { } codes)
        {
            foreach (int code in codes.Written)
            {
                Data.Append(Entry(code));
                Ends.Add(Data.Count);
            }
            Codes = null;
        }
        if (_leaf.Physical == PhysicalType.ByteArray)
            for (int i = 0; i < count; i++)
            {
                Data.Append(decoder.Next());
                Ends.Add(Data.Count);
            }
        else if (decoder is DeltaBinary)
        {
            var into = Fixed.Extend((long)count * _leaf.Width);
            for (int i = 0; i < count; i++)
            {
                var value = decoder.Next();
                if (value.Length != _leaf.Width)
                    throw Damaged("a fixed-length value has another length");
                value.CopyTo(into[(i * _leaf.Width)..]);
            }
        }
        else
            decoder.Read(Fixed.Extend((long)count * _leaf.Width), count);
    }

    private static InvalidDataException Damaged(string what) => new($"The column chunk is damaged: {what}.");

    private sealed class DictionaryCodes(RleDecoder runs, ChunkDecoder chunk, int width) : ValueDecoder
    {
        public void Codes(Span<int> into)
        {
            runs.Read(into);
            if (MemoryMarshal.Cast<int, uint>(into).ContainsAnyExceptInRange(0u, (uint)Math.Max(chunk._dictionaryCount - 1, 0))
                || chunk._dictionaryCount == 0 && !into.IsEmpty)
                throw Damaged("a code is not in the dictionary");
        }

        public override void Read(Span<byte> into, int count)
        {
            Span<int> codes = stackalloc int[256];
            var entries = chunk._dictionaryBytes!.Written;
            for (int done = 0; done < count; done += codes.Length)
            {
                var part = codes[..Math.Min(codes.Length, count - done)];
                Codes(part);
                var to = into[(done * width)..];
                if (width == 4)
                    Gather(MemoryMarshal.Cast<byte, int>(entries), MemoryMarshal.Cast<byte, int>(to), part);
                else if (width == 8)
                    Gather(MemoryMarshal.Cast<byte, long>(entries), MemoryMarshal.Cast<byte, long>(to), part);
                else
                    for (int i = 0; i < part.Length; i++)
                        entries.Slice(part[i] * width, width).CopyTo(to[(i * width)..]);
            }

            static void Gather<T>(ReadOnlySpan<T> from, Span<T> to, ReadOnlySpan<int> codes) where T : unmanaged
            {
                for (int i = 0; i < codes.Length; i++)
                    to[i] = from[codes[i]];
            }
        }

        public override ReadOnlySpan<byte> Next()
        {
            Span<int> code = stackalloc int[1];
            Codes(code);
            return chunk.Entry(code[0]);
        }

        public override void Skip(int count) => runs.Skip(count);
    }
}
