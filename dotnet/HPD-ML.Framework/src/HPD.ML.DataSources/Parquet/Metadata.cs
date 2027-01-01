namespace HPD.ML.DataSources;

// The parts of parquet.thrift that reading needs.

internal enum PhysicalType { Boolean, Int32, Int64, Int96, Float, Double, ByteArray, FixedLenByteArray }

internal enum Repetition { Required, Optional, Repeated }

internal enum ParquetEncoding
{
    Plain = 0, PlainDictionary = 2, Rle = 3, BitPacked = 4, DeltaBinaryPacked = 5, DeltaLengthByteArray = 6,
    DeltaByteArray = 7, RleDictionary = 8, ByteStreamSplit = 9, Alp = 10
}

internal enum Codec { Uncompressed, Snappy, Gzip, Lzo, Brotli, Lz4, Zstd, Lz4Raw }

internal enum ConvertedType
{
    Utf8, Map, MapKeyValue, List, Enum, Decimal, Date, TimeMillis, TimeMicros, TimestampMillis, TimestampMicros,
    UInt8, UInt16, UInt32, UInt64, Int8, Int16, Int32, Int64, Json, Bson, Interval
}

/// <summary>The field numbers of the LogicalType union.</summary>
internal enum Logical
{
    None = 0, String = 1, Map = 2, List = 3, Enum = 4, Decimal = 5, Date = 6, Time = 7, Timestamp = 8, Integer = 10,
    Unknown = 11, Json = 12, Bson = 13, Uuid = 14, Float16 = 15, Variant = 16, Geometry = 17, Geography = 18, File = 19,
    FiniteVector = 20
}

internal sealed record LogicalType(Logical Kind)
{
    public int Scale { get; init; }
    public int Precision { get; init; }
    public bool Utc { get; init; }
    /// <summary>1 milliseconds, 2 microseconds, 3 nanoseconds.</summary>
    public int Unit { get; init; }
    public int BitWidth { get; init; }
    public bool Signed { get; init; }
    public int Elements { get; init; }
}

internal sealed record SchemaElement(
    string Name, PhysicalType? Type, int TypeLength, Repetition Repetition, int Children, ConvertedType? Converted,
    int Scale, int Precision, LogicalType? Logical);

internal sealed class Statistics
{
    public long? Nulls, Nans;
    public byte[]? Min, Max;
}

internal sealed class ChunkMetadata
{
    public PhysicalType Type;
    public Codec Codec;
    public long Values, CompressedSize, DataPage, DictionaryPage;
    public Statistics? Statistics;
    public string? ExternalFile;
    public bool Encrypted;
}

internal sealed record RowGroupMetadata(IReadOnlyList<ChunkMetadata> Columns, long Rows);

internal sealed class FileMetadata
{
    public List<SchemaElement> Schema = [];
    public List<RowGroupMetadata> RowGroups = [];
    public long Rows;
    public string CreatedBy = "";
    /// <summary>The footer's own keys and values.</summary>
    public Dictionary<string, string> Values = new(StringComparer.Ordinal);
    /// <summary>For each leaf column, the order of its statistics: 0 where the file does not say.</summary>
    public List<int> ColumnOrders = [];

    public static FileMetadata Parse(ReadOnlySpan<byte> footer)
    {
        var t = new Thrift(footer);
        var file = new FileMetadata();
        bool schema = false, groups = false;
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
            switch (id)
            {
                case 2:
                    t.Expect(type, Thrift.List);
                    for (int i = 0, n = t.Count(Thrift.Struct); i < n; i++)
                        file.Schema.Add(Element(ref t));
                    schema = true;
                    break;
                case 3:
                    t.Expect(type, Thrift.I64);
                    file.Rows = t.Long();
                    break;
                case 4:
                    t.Expect(type, Thrift.List);
                    for (int i = 0, n = t.Count(Thrift.Struct); i < n; i++)
                        file.RowGroups.Add(RowGroup(ref t));
                    groups = true;
                    break;
                case 5:
                    t.Expect(type, Thrift.List);
                    for (int i = 0, n = t.Count(Thrift.Struct); i < n; i++)
                    {
                        string key = "", value = "";
                        int field = t.Begin();
                        while (t.Next(ref field, out byte kind))
                            if (field == 1 && kind == Thrift.Binary)
                                key = t.Text();
                            else if (field == 2 && kind == Thrift.Binary && key.StartsWith("hpd.", StringComparison.Ordinal))
                                value = t.Text();
                            else
                                t.Skip(kind);
                        // Only our own keys are kept: other writers put whole schemas here.
                        if (key.StartsWith("hpd.", StringComparison.Ordinal))
                            file.Values[key] = value;
                    }
                    break;
                case 6:
                    t.Expect(type, Thrift.Binary);
                    file.CreatedBy = t.Text();
                    break;
                case 7:
                    t.Expect(type, Thrift.List);
                    for (int i = 0, n = t.Count(Thrift.Struct); i < n; i++)
                    {
                        int order = 0, field = t.Begin();
                        while (t.Next(ref field, out byte kind))
                        {
                            order = field;
                            t.Skip(kind);
                        }
                        file.ColumnOrders.Add(order);
                    }
                    break;
                case 8:
                    throw new NotSupportedException("The Parquet file is encrypted, which is not read.");
                default:
                    t.Skip(type);
                    break;
            }
        return schema && groups && file.Schema.Count > 0 ? file : throw Thrift.Bad("the footer has no schema or no list of row groups");
    }

    private static SchemaElement Element(ref Thrift t)
    {
        PhysicalType? physical = null;
        ConvertedType? converted = null;
        LogicalType? logical = null;
        string? name = null;
        int length = 0, repetition = 0, children = 0, scale = 0, precision = 0;
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
        {
            if (id is 1 or 2 or 3 or 5 or 6 or 7 or 8)
                t.Expect(type, Thrift.I32);
            switch (id)
            {
                case 1:
                    int p = t.Int();
                    physical = (uint)p <= (uint)PhysicalType.FixedLenByteArray ? (PhysicalType)p : throw Thrift.Bad($"there is no physical type {p}");
                    break;
                case 2: length = t.Int(); break;
                case 3: repetition = t.Int(); break;
                case 4:
                    t.Expect(type, Thrift.Binary);
                    name = t.Text();
                    break;
                case 5: children = t.Int(); break;
                case 6: converted = (ConvertedType)t.Int(); break;
                case 7: scale = t.Int(); break;
                case 8: precision = t.Int(); break;
                case 10:
                    t.Expect(type, Thrift.Struct);
                    logical = Union(ref t);
                    break;
                default: t.Skip(type); break;
            }
        }
        if (name is null || (uint)repetition > 2 || children < 0)
            throw Thrift.Bad("a column of the schema has no name, or an impossible repetition or number of children");
        return new(name, physical, length, (Repetition)repetition, children, converted, scale, precision, logical);
    }

    private static LogicalType? Union(ref Thrift t)
    {
        LogicalType? result = null;
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
        {
            t.Expect(type, Thrift.Struct);
            var logical = new LogicalType((Logical)id);
            int field = t.Begin();
            while (t.Next(ref field, out byte kind))
                switch (logical.Kind, field)
                {
                    case (Logical.Decimal, 1): logical = logical with { Scale = t.Int() }; break;
                    case (Logical.Decimal, 2): logical = logical with { Precision = t.Int() }; break;
                    case (Logical.Time or Logical.Timestamp, 1): logical = logical with { Utc = kind == Thrift.True }; break;
                    case (Logical.Time or Logical.Timestamp, 2):
                        t.Expect(kind, Thrift.Struct);
                        int unit = t.Begin();
                        while (t.Next(ref unit, out byte empty))
                        {
                            logical = logical with { Unit = unit };
                            t.Skip(empty);
                        }
                        break;
                    case (Logical.Integer, 1): logical = logical with { BitWidth = t.Byte() }; break;
                    case (Logical.Integer, 2): logical = logical with { Signed = kind == Thrift.True }; break;
                    case (Logical.FiniteVector, 1): logical = logical with { Elements = t.Int() }; break;
                    default: t.Skip(kind); break;
                }
            result = logical;
        }
        return result;
    }

    private static RowGroupMetadata RowGroup(ref Thrift t)
    {
        var columns = new List<ChunkMetadata>();
        long rows = -1;
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
            switch (id)
            {
                case 1:
                    t.Expect(type, Thrift.List);
                    for (int i = 0, n = t.Count(Thrift.Struct); i < n; i++)
                        columns.Add(Chunk(ref t));
                    break;
                case 3:
                    t.Expect(type, Thrift.I64);
                    rows = t.Long();
                    break;
                default: t.Skip(type); break;
            }
        return rows >= 0 && columns.Count > 0 ? new(columns, rows) : throw Thrift.Bad("a row group has no columns or no number of rows");
    }

    private static ChunkMetadata Chunk(ref Thrift t)
    {
        var chunk = new ChunkMetadata();
        bool described = false;
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
            switch (id)
            {
                case 1:
                    t.Expect(type, Thrift.Binary);
                    chunk.ExternalFile = t.Text();
                    break;
                case 3:
                    t.Expect(type, Thrift.Struct);
                    Describe(ref t, chunk);
                    described = true;
                    break;
                case 8 or 9:
                    chunk.Encrypted = true;
                    t.Skip(type);
                    break;
                default: t.Skip(type); break;
            }
        return described || chunk.Encrypted ? chunk : throw Thrift.Bad("a column chunk has no description");
    }

    private static void Describe(ref Thrift t, ChunkMetadata chunk)
    {
        int seen = 0;
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
        {
            if (id is 1 or 4)
                t.Expect(type, Thrift.I32);
            if (id is 5 or 7 or 9 or 11)
                t.Expect(type, Thrift.I64);
            switch (id)
            {
                case 1: chunk.Type = (PhysicalType)t.Int(); seen |= 1; break;
                case 4: chunk.Codec = (Codec)t.Int(); seen |= 2; break;
                case 5: chunk.Values = t.Long(); seen |= 4; break;
                case 7: chunk.CompressedSize = t.Long(); seen |= 8; break;
                case 9: chunk.DataPage = t.Long(); seen |= 16; break;
                case 11: chunk.DictionaryPage = t.Long(); break;
                case 12:
                    t.Expect(type, Thrift.Struct);
                    chunk.Statistics = Stats(ref t);
                    break;
                default: t.Skip(type); break;
            }
        }
        if (seen != 31)
            throw Thrift.Bad("a column chunk lacks its type, codec, number of values, size or place");
    }

    // Only min_value and max_value: the older min and max have no defined order.
    private static Statistics Stats(ref Thrift t)
    {
        var s = new Statistics();
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
            switch (id)
            {
                case 3: t.Expect(type, Thrift.I64); s.Nulls = t.Long(); break;
                case 5: t.Expect(type, Thrift.Binary); s.Max = t.Bytes().ToArray(); break;
                case 6: t.Expect(type, Thrift.Binary); s.Min = t.Bytes().ToArray(); break;
                case 9: t.Expect(type, Thrift.I64); s.Nans = t.Long(); break;
                default: t.Skip(type); break;
            }
        return s;
    }
}

internal sealed class PageHeader
{
    public const int DataPage = 0, IndexPage = 1, DictionaryPage = 2, DataPageV2 = 3;

    public int Type = -1, Uncompressed = -1, Compressed = -1;
    public int Values = -1, Nulls, Rows = -1, DefinitionBytes, RepetitionBytes;
    public ParquetEncoding Encoding, DefinitionEncoding = ParquetEncoding.Rle, RepetitionEncoding = ParquetEncoding.Rle;
    public bool IsCompressed = true;
    /// <summary>CRC-32 of the page's bytes as the file holds them, or null where the writer gave none.</summary>
    public uint? Crc;

    /// <summary>Reads a header from the start of <paramref name="bytes"/> and says how long it was.</summary>
    public static PageHeader Parse(ReadOnlySpan<byte> bytes, out int length)
    {
        var t = new Thrift(bytes);
        var page = new PageHeader();
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
        {
            if (id is 1 or 2 or 3 or 4)
                t.Expect(type, Thrift.I32);
            switch (id)
            {
                case 1: page.Type = t.Int(); break;
                case 2: page.Uncompressed = t.Int(); break;
                case 3: page.Compressed = t.Int(); break;
                case 4: page.Crc = (uint)t.Int(); break;
                case 5 or 7 or 8:
                    t.Expect(type, Thrift.Struct);
                    Inner(ref t, page, id);
                    break;
                default: t.Skip(type); break;
            }
        }
        length = t.Position;
        if (page.Uncompressed < 0 || page.Compressed < 0)
            throw Thrift.Bad("a page header lacks the page's size");
        if (page.Type is DataPage or DictionaryPage or DataPageV2 && page.Values < 0)
            throw Thrift.Bad("a page header lacks its number of values");
        return page;
    }

    private static void Inner(ref Thrift t, PageHeader page, int header)
    {
        int id = t.Begin();
        while (t.Next(ref id, out byte type))
            switch (header, id)
            {
                case (_, 1): page.Values = t.Int(); break;
                case (5, 2) or (7, 2): page.Encoding = (ParquetEncoding)t.Int(); break;
                case (5, 3): page.DefinitionEncoding = (ParquetEncoding)t.Int(); break;
                case (5, 4): page.RepetitionEncoding = (ParquetEncoding)t.Int(); break;
                case (8, 2): page.Nulls = t.Int(); break;
                case (8, 3): page.Rows = t.Int(); break;
                case (8, 4): page.Encoding = (ParquetEncoding)t.Int(); break;
                case (8, 5): page.DefinitionBytes = t.Int(); break;
                case (8, 6): page.RepetitionBytes = t.Int(); break;
                case (8, 7): page.IsCompressed = type == Thrift.True; break;
                default: t.Skip(type); break;
            }
    }
}
