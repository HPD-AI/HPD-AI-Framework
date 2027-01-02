namespace HPD.ML.DataSources;

using HPD.ML.Abstractions;

/// <summary>The footer and the page index, as parquet.thrift has them.</summary>
internal static class Footer
{
    public sealed class IndexPlace
    {
        public long ColumnOffset, OffsetOffset;
        public int ColumnLength, OffsetLength;
    }

    public static void ColumnIndex(ThriftWriter t, List<(bool Empty, byte[] Min, byte[] Max, long Nulls, long Nans)> pages, bool floating)
    {
        t.List(1, Thrift.True, pages.Count);
        foreach (var page in pages)
            t.Value(page.Empty);
        t.List(2, Thrift.Binary, pages.Count);
        foreach (var page in pages)
            t.Value(page.Min);
        t.List(3, Thrift.Binary, pages.Count);
        foreach (var page in pages)
            t.Value(page.Max);
        t.I32(4, 0);                                     // unordered
        t.List(5, Thrift.I64, pages.Count);
        foreach (var page in pages)
            t.Value(page.Nulls);
        if (floating)
        {
            t.List(8, Thrift.I64, pages.Count);
            foreach (var page in pages)
                t.Value(page.Nans);
        }
        t.Stop();
    }

    public static void OffsetIndex(ThriftWriter t, List<(long Offset, int Size, long FirstRow)> pages)
    {
        t.List(1, Thrift.Struct, pages.Count);
        foreach (var page in pages)
        {
            t.Begin();
            t.I64(1, page.Offset);
            t.I32(2, page.Size);
            t.I64(3, page.FirstRow);
            t.End();
        }
        t.Stop();
    }

    public static void Write(ThriftWriter t, WriteNode[] columns, List<(List<WrittenChunk> Chunks, int Rows)> groups, long rows,
        Dictionary<WrittenChunk, IndexPlace>? places, Codec codec, IReadOnlyDictionary<string, string> values)
    {
        t.Clear();
        t.I32(1, 2);
        t.List(2, Thrift.Struct, 1 + columns.Sum(Elements));
        t.Begin();
        t.Text(4, "schema");
        t.I32(5, columns.Length);
        t.End();
        foreach (var column in columns)
            Element(t, column);
        t.I64(3, rows);
        t.List(4, Thrift.Struct, groups.Count);
        foreach (var (chunks, count) in groups)
        {
            t.Begin();
            t.List(1, Thrift.Struct, chunks.Count);
            foreach (var chunk in chunks)
                Chunk(t, chunk, places?[chunk], codec);
            t.I64(2, chunks.Sum(c => c.Uncompressed));
            t.I64(3, count);
            t.I64(6, chunks.Sum(c => c.Compressed));
            t.End();
        }
        if (values.Count > 0)
        {
            t.List(5, Thrift.Struct, values.Count);
            foreach (var (key, value) in values.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                t.Begin();
                t.Text(1, key);
                t.Text(2, value);
                t.End();
            }
        }
        t.Text(6, "hpd-ml");
        int leaves = columns.Sum(c => c.Leaves.Length);
        t.List(7, Thrift.Struct, leaves);
        for (int i = 0; i < leaves; i++)
        {
            t.Begin();
            t.Struct(1);                                 // in the order of the type
            t.End();
            t.End();
        }
        t.Stop();
    }

    private static int Elements(WriteNode node) => node.Kind switch
    {
        NodeKind.Leaf => 1,
        NodeKind.Struct => 1 + node.Children.Sum(Elements),
        NodeKind.List => 2 + Elements(node.Children[0]),
        _ => 2 + node.Children[0].Children.Sum(Elements)
    };

    private static void Element(ThriftWriter t, WriteNode node)
    {
        var repetition = node.Optional ? Repetition.Optional : Repetition.Required;
        switch (node.Kind)
        {
            case NodeKind.Leaf:
                Leaf(t, node, repetition);
                break;
            case NodeKind.Struct:
                Group(t, node.Name, repetition, node.Children.Length, null, null);
                foreach (var child in node.Children)
                    Element(t, child);
                break;
            case NodeKind.List:
                Group(t, node.Name, repetition, 1, ConvertedType.List, Logical.List);
                Group(t, "list", Repetition.Repeated, 1, null, null);
                Element(t, node.Children[0]);
                break;
            default:
                Group(t, node.Name, repetition, 1, ConvertedType.Map, Logical.Map);
                Group(t, "key_value", Repetition.Repeated, 2, null, null);
                foreach (var child in node.Children[0].Children)
                    Element(t, child);
                break;
        }
    }

    private static void Group(ThriftWriter t, string name, Repetition repetition, int children, ConvertedType? converted, Logical? logical)
    {
        t.Begin();
        t.I32(3, (int)repetition);
        t.Text(4, name);
        t.I32(5, children);
        if (converted is { } c)
            t.I32(6, (int)c);
        if (logical is { } kind)
        {
            t.Struct(10);
            t.Struct((int)kind);
            t.End();
            t.End();
        }
        t.End();
    }

    private static void Leaf(ThriftWriter t, WriteNode node, Repetition repetition)
    {
        var type = node.Type;
        var leaf = node.Leaf!;
        var (logical, converted) = type.Kind switch
        {
            DataKind.Int8 => (Logical.Integer, ConvertedType.Int8),
            DataKind.Int16 => (Logical.Integer, ConvertedType.Int16),
            DataKind.UInt8 => (Logical.Integer, ConvertedType.UInt8),
            DataKind.UInt16 => (Logical.Integer, ConvertedType.UInt16),
            DataKind.UInt32 => (Logical.Integer, ConvertedType.UInt32),
            DataKind.UInt64 => (Logical.Integer, ConvertedType.UInt64),
            DataKind.Text or DataKind.Categorical => (Logical.String, ConvertedType.Utf8),
            DataKind.Date => (Logical.Date, ConvertedType.Date),
            DataKind.Decimal => (Logical.Decimal, ConvertedType.Decimal),
            DataKind.Time => (Logical.Time, type.Unit switch
            {
                TimeUnit.Millisecond => ConvertedType.TimeMillis,
                TimeUnit.Microsecond => ConvertedType.TimeMicros,
                _ => (ConvertedType?)null
            }),
            DataKind.Timestamp => (Logical.Timestamp, type.Unit switch
            {
                TimeUnit.Millisecond => ConvertedType.TimestampMillis,
                TimeUnit.Microsecond => ConvertedType.TimestampMicros,
                _ => (ConvertedType?)null
            }),
            DataKind.Uuid => (Logical.Uuid, null),
            DataKind.Float16 => (Logical.Float16, null),
            _ => (Logical.None, (ConvertedType?)null)
        };

        t.Begin();
        t.I32(1, (int)leaf.Physical);
        if (leaf.Physical == PhysicalType.FixedLenByteArray)
            t.I32(2, leaf.TypeLength);
        t.I32(3, (int)repetition);
        t.Text(4, node.Name);
        if (converted is { } c)
            t.I32(6, (int)c);
        if (type.Kind == DataKind.Decimal)
        {
            t.I32(7, type.Scale);
            t.I32(8, type.Precision);
        }
        if (logical != Logical.None)
        {
            t.Struct(10);
            t.Struct((int)logical);
            switch (logical)
            {
                case Logical.Integer:
                    t.I8(1, (sbyte)(type.Kind is DataKind.Int8 or DataKind.UInt8 ? 8 : type.Kind is DataKind.Int16 or DataKind.UInt16 ? 16
                        : type.Kind == DataKind.UInt32 ? 32 : 64));
                    t.Bool(2, type.Kind is DataKind.Int8 or DataKind.Int16);
                    break;
                case Logical.Decimal:
                    t.I32(1, type.Scale);
                    t.I32(2, type.Precision);
                    break;
                case Logical.Time or Logical.Timestamp:
                    // A timestamp with a zone is an instant; a time of day and a time without a zone are not.
                    t.Bool(1, type.TimeZone is not null);
                    t.Struct(2);
                    t.Struct(type.Unit == TimeUnit.Millisecond ? 1 : type.Unit == TimeUnit.Microsecond ? 2 : 3);
                    t.End();
                    t.End();
                    break;
            }
            t.End();
            t.End();
        }
        t.End();
    }

    private static void Chunk(ThriftWriter t, WrittenChunk chunk, IndexPlace? place, Codec codec)
    {
        t.Begin();
        t.I64(2, 0);
        t.Struct(3);
        t.I32(1, (int)chunk.Leaf.Physical);
        t.List(2, Thrift.I32, chunk.Dictionary ? 3 : 2);
        t.Value((long)ParquetEncoding.Plain);
        t.Value((long)ParquetEncoding.Rle);
        if (chunk.Dictionary)
            t.Value((long)ParquetEncoding.RleDictionary);
        t.List(3, Thrift.Binary, chunk.Path.Length);
        foreach (var part in chunk.Path)
            t.Value(part);
        t.I32(4, (int)codec);
        t.I64(5, chunk.Values);
        t.I64(6, chunk.Uncompressed);
        t.I64(7, chunk.Compressed);
        t.I64(9, chunk.DataPage);
        if (chunk.Dictionary)
            t.I64(11, chunk.DictionaryPage);
        t.Struct(12);
        t.I64(3, chunk.Nulls);
        if (chunk.Max is not null)
            t.Binary(5, chunk.Max);
        if (chunk.Min is not null)
            t.Binary(6, chunk.Min);
        if (chunk.Max is not null)
            t.Bool(7, chunk.MaxExact);
        if (chunk.Min is not null)
            t.Bool(8, chunk.MinExact);
        if (chunk.Leaf.Floating)
            t.I64(9, chunk.Nans);
        t.End();
        t.End();
        if (place is not null)
        {
            t.I64(4, place.OffsetOffset);
            t.I32(5, place.OffsetLength);
            if (place.ColumnLength > 0)
            {
                t.I64(6, place.ColumnOffset);
                t.I32(7, place.ColumnLength);
            }
        }
        t.End();
    }
}
