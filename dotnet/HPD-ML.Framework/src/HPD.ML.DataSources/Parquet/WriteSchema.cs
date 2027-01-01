namespace HPD.ML.DataSources;

using System.Buffers.Binary;
using HPD.ML.Abstractions;

/// <summary>A column or a part of one as it is written: its place in the footer's schema, and its values.</summary>
internal sealed class WriteNode
{
    private const int MaxDepth = 32;

    public required NodeKind Kind;
    public required string Name;
    public required DataType Type;
    public bool Optional = true;
    /// <summary>The definition level from which it is there.</summary>
    public int Definition;
    /// <summary>For a list or map, the repetition level of its elements.</summary>
    public int Repetition;
    public WriteNode[] Children = [];
    public LeafBuffer? Leaf;
    /// <summary>The leaves below it, itself for a leaf.</summary>
    public LeafBuffer[] Leaves = [];
    public string[] LeafPath = [];

    /// <summary>The tree of a column, or a refusal that says why the format or the reader has no place for it.</summary>
    public static WriteNode Build(DataField field, List<Note> notes, int index)
        => Build(field.Name, field.Name, field.Type, true, 0, 0, [index], [field.Name], notes);

    private static NotSupportedException Refuse(string column, DataType type, string why)
        => new($"Column '{column}' cannot be written to Parquet: it is or holds {type}, {why}");

    private static WriteNode Build(string column, string name, DataType type, bool optional, int definition, int repetition,
        int[] place, string[] path, List<Note> notes)
    {
        if (place.Length > MaxDepth)
            throw new NotSupportedException($"Column '{column}' cannot be written to Parquet: it nests more than {MaxDepth} deep.");
        int there = definition + (optional ? 1 : 0);
        var node = new WriteNode { Kind = NodeKind.Leaf, Name = name, Type = type, Optional = optional, Definition = there };
        switch (type.Kind)
        {
            case DataKind.Struct:
                if (type.Fields.Count == 0)
                    throw Refuse(column, type, "and a Parquet group has at least one field.");
                node.Kind = NodeKind.Struct;
                node.Children = [.. type.Fields.Select((f, i) => Build(column, f.Name, f.Type, true, there, repetition,
                    [.. place, i], [.. path, f.Name], notes))];
                break;
            case DataKind.List:
                node.Kind = NodeKind.List;
                node.Repetition = repetition + 1;
                node.Children = [Build(column, "element", type.Element!, true, there + 1, repetition + 1,
                    [.. place, 0], [.. path, "list", "element"], notes)];
                break;
            case DataKind.Vector:
                node.Kind = NodeKind.List;
                node.Repetition = repetition + 1;
                node.Children = [Build(column, "element", type.Element!, true, there + 1, repetition + 1,
                    [.. place, 0], [.. path, "list", "element"], notes)];
                notes.Add(new(place, [.. type.Shape], null));
                break;
            case DataKind.Map:
                node.Kind = NodeKind.Map;
                node.Repetition = repetition + 1;
                var key = type.Element!.Fields[0];
                var value = type.Element.Fields[1];
                // Keys are required, and are never missing.
                var entry = new WriteNode
                {
                    Kind = NodeKind.Struct, Name = "key_value", Type = type.Element, Optional = false, Definition = there + 1,
                    Children =
                    [
                        Build(column, "key", key.Type, false, there + 1, repetition + 1, [.. place, 0, 0], [.. path, "key_value", "key"], notes),
                        Build(column, "value", value.Type, true, there + 1, repetition + 1, [.. place, 0, 1], [.. path, "key_value", "value"], notes)
                    ]
                };
                entry.Leaves = [.. entry.Children.SelectMany(c => c.Leaves)];
                node.Children = [entry];
                break;
            default:
                node.Leaf = MakeLeaf(column, type, there, repetition);
                node.LeafPath = path;
                if (type is { Kind: DataKind.Timestamp, TimeZone: { } zone } && zone != "UTC")
                    notes.Add(new(place, null, zone));
                break;
        }
        node.Leaves = node.Leaf is { } leaf ? [leaf] : [.. node.Children.SelectMany(c => c.Leaves)];
        return node;
    }

    /// <summary>The bytes of a decimal of this many digits as a fixed-length byte array.</summary>
    public static int DecimalBytes(int precision)
    {
        System.Numerics.BigInteger most = System.Numerics.BigInteger.Pow(10, precision) - 1;
        return most.GetByteCount();
    }

    private static LeafBuffer MakeLeaf(string column, DataType type, int definition, int repetition)
    {
        // "Unchanged": the value is stored as the column holds it, so a run of values is copied.
        LeafBuffer Fixed<TFrom, T, TOrder>(PhysicalType physical, Func<TFrom, T> convert, int length = 0, bool unchanged = false)
            where TFrom : unmanaged where T : unmanaged where TOrder : struct, ILeafOrder<T>
            => new FixedLeaf<TFrom, T, TOrder>(convert, unchanged)
            {
                MaxDefinition = definition, MaxRepetition = repetition, Physical = physical, TypeLength = length
            };
        LeafBuffer Same<T>(PhysicalType physical) where T : unmanaged, IComparable<T>
            => Fixed<T, T, Natural<T>>(physical, v => v, unchanged: true);
        LeafBuffer Int<TFrom>(Func<TFrom, int> convert) where TFrom : unmanaged
            => Fixed<TFrom, int, Natural<int>>(PhysicalType.Int32, convert);

        switch (type.Kind)
        {
            case DataKind.Bool: return Same<bool>(PhysicalType.Boolean);
            case DataKind.Int8: return Int<sbyte>(v => v);
            case DataKind.Int16: return Int<short>(v => v);
            case DataKind.Int32 or DataKind.Date: return Same<int>(PhysicalType.Int32);
            case DataKind.UInt8: return Int<byte>(v => v);
            case DataKind.UInt16: return Int<ushort>(v => v);
            // Unsigned numbers are stored with the same bits, and ordered as unsigned.
            case DataKind.UInt32: return Fixed<uint, int, Unsigned32>(PhysicalType.Int32, v => unchecked((int)v));
            case DataKind.Int64: return Same<long>(PhysicalType.Int64);
            case DataKind.UInt64: return Fixed<ulong, long, Unsigned64>(PhysicalType.Int64, v => unchecked((long)v));
            case DataKind.Float16: return Fixed<Half, Half, Natural<Half>>(PhysicalType.FixedLenByteArray, v => v, 2, unchanged: true);
            case DataKind.Float32: return Same<float>(PhysicalType.Float);
            case DataKind.Float64: return Same<double>(PhysicalType.Double);
            case DataKind.Time or DataKind.Timestamp when type.Unit == TimeUnit.Second:
                throw Refuse(column, type, "and Parquet has no times in seconds. Compute it in milliseconds first.");
            case DataKind.Time when type.Unit == TimeUnit.Millisecond:
                return Int<long>(v => checked((int)v));
            case DataKind.Time or DataKind.Timestamp: return Same<long>(PhysicalType.Int64);
            case DataKind.Decimal:
            {
                Int128 most = 1;
                for (int i = 0; i < type.Precision; i++)
                    most *= 10;
                Int128 Checked(Int128 v) => v > -most && v < most ? v
                    : throw new InvalidOperationException($"Column '{column}' holds {v}, which has more than its {type.Precision} digits.");
                if (type.Precision <= 9)
                    return Fixed<Int128, int, Natural<int>>(PhysicalType.Int32, v => (int)Checked(v));
                if (type.Precision <= 18)
                    return Fixed<Int128, long, Natural<long>>(PhysicalType.Int64, v => (long)Checked(v));
                // Big-endian, and no longer than the digits need.
                return Fixed<Int128, Int128, ReversedDecimal>(PhysicalType.FixedLenByteArray, v => BinaryPrimitives.ReverseEndianness(Checked(v)),
                    DecimalBytes(type.Precision));
            }
            case DataKind.Uuid:
                return Fixed<UInt128, UInt128, ReversedUuid>(PhysicalType.FixedLenByteArray, BinaryPrimitives.ReverseEndianness, 16);
            case DataKind.Text or DataKind.Bytes or DataKind.Categorical:
                return new BytesLeaf { MaxDefinition = definition, MaxRepetition = repetition, Physical = PhysicalType.ByteArray };
            case DataKind.Sparse:
                throw Refuse(column, type, "and Parquet has no sparse vectors. Leave it out, or compute a dense vector from it.");
            case DataKind.Large:
                throw Refuse(column, type, "which are references to values elsewhere that are not written. Leave it out.");
            default:
                throw Refuse(column, type, "which is not written.");
        }
    }

    /// <summary>Some rows of a top-level column.</summary>
    public void AddRows(ColumnData column, int start, int count)
    {
        // A column that is one leaf takes its rows as a block.
        if (Leaf is not null)
            Leaf.AddRows(column, start, count);
        else
            for (int row = start; row < start + count; row++)
                Add(column, row, 0);
    }

    /// <summary>The value at a row, or no value, with what is below it.</summary>
    public void Add(ColumnData column, int row, int repetition)
    {
        if (!column.Validity[row])
        {
            Absent(repetition, Definition - 1, column);
            return;
        }
        switch (Kind)
        {
            case NodeKind.Leaf:
                Leaf!.Add(column, row, repetition);
                break;
            case NodeKind.Struct:
                var fields = column.Struct();
                for (int i = 0; i < Children.Length; i++)
                    Children[i].Add(fields[i], row, repetition);
                break;
            default:
                if (Type.Kind == DataKind.Vector)
                    AddVector(column, row, repetition);
                else
                {
                    var lists = column.List();
                    var (start, count) = lists.Range(row);
                    if (count == 0)
                        Levels(repetition, Definition);
                    var element = Children[0];
                    for (int k = 0; k < count; k++)
                        element.Add(lists.Child, start + k, k == 0 ? repetition : Repetition);
                }
                break;
        }
    }

    private void Absent(int repetition, int definition, ColumnData column)
    {
        if (!Optional)
            throw new InvalidOperationException($"A map has a missing key, which Parquet does not allow.");
        Levels(repetition, definition);
    }

    private void Levels(int repetition, int definition)
    {
        foreach (var leaf in Leaves)
            leaf.AddLevels(repetition, definition);
    }

    private void AddVector(ColumnData column, int row, int repetition)
    {
        var element = Children[0];
        var leaf = element.Leaf!;
        int width = Type.Size;
        var valid = ElementValidity(column, element.Type.Kind);
        int from = row * width;
        for (int k = 0; k < width;)
        {
            if (!valid[from + k])
            {
                leaf.AddLevels(k == 0 ? repetition : Repetition, element.Definition - 1);
                k++;
                continue;
            }
            int end = k + 1;
            while (end < width && valid[from + end])
                end++;
            leaf.AddRun(column, from + k, end - k, k == 0 ? repetition : Repetition, Repetition);
            k = end;
        }
    }

    private static Validity ElementValidity(ColumnData column, DataKind element) => element switch
    {
        DataKind.Bool => column.Column<bool>().ElementValidity,
        DataKind.Int8 => column.Column<sbyte>().ElementValidity,
        DataKind.Int16 => column.Column<short>().ElementValidity,
        DataKind.Int32 or DataKind.Date => column.Column<int>().ElementValidity,
        DataKind.Int64 or DataKind.Time or DataKind.Timestamp => column.Column<long>().ElementValidity,
        DataKind.UInt8 => column.Column<byte>().ElementValidity,
        DataKind.UInt16 => column.Column<ushort>().ElementValidity,
        DataKind.UInt32 => column.Column<uint>().ElementValidity,
        DataKind.UInt64 => column.Column<ulong>().ElementValidity,
        DataKind.Float16 => column.Column<Half>().ElementValidity,
        DataKind.Float32 => column.Column<float>().ElementValidity,
        DataKind.Float64 => column.Column<double>().ElementValidity,
        DataKind.Decimal => column.Column<Int128>().ElementValidity,
        DataKind.Uuid => column.Column<UInt128>().ElementValidity,
        _ => throw new NotSupportedException($"A vector of {element} is not written to Parquet.")
    };

    private static int ValueBytes(LeafBuffer leaf) => leaf.Physical switch
    {
        PhysicalType.Boolean => 1,
        PhysicalType.Int32 or PhysicalType.Float => 4,
        PhysicalType.FixedLenByteArray => leaf.TypeLength,
        _ => 8
    };

    /// <summary>The sum of <see cref="RowBytes"/> over some rows.</summary>
    public long RangeBytes(ColumnData column, int start, int count)
    {
        // Numbers and vectors take the same for every row that is there, and 2 for one that is not.
        int each = Kind == NodeKind.Leaf && Leaf is not BytesLeaf ? 2 + ValueBytes(Leaf!)
            : Type.Kind == DataKind.Vector ? Type.Size * (2 + ValueBytes(Children[0].Leaf!))
            : 0;
        if (each > 0)
            return (long)count * each - (long)LeafBuffer.Missing(column.Validity, start, count) * (each - 2);
        long sum = 0;
        if (Leaf is BytesLeaf)
        {
            var text = column.Text();
            var validity = column.Validity;
            for (int row = start; row < start + count; row++)
                sum += validity[row] ? 6 + text[row].Length : 2;
            return sum;
        }
        for (int row = start; row < start + count; row++)
            sum += RowBytes(column, row);
        return sum;
    }

    /// <summary>About the bytes that a row adds to the buffers: its values plain and two bytes of levels each.</summary>
    public long RowBytes(ColumnData column, int row)
    {
        if (!column.Validity[row])
            return 2L * Leaves.Length;
        switch (Kind)
        {
            case NodeKind.Leaf:
                return Leaf is BytesLeaf ? 6 + column.Text()[row].Length : 2 + ValueBytes(Leaf!);
            case NodeKind.Struct:
                var fields = column.Struct();
                long sum = 0;
                for (int i = 0; i < Children.Length; i++)
                    sum += Children[i].RowBytes(fields[i], row);
                return sum;
            default:
                if (Type.Kind == DataKind.Vector)
                    return Type.Size * (2L + ValueBytes(Children[0].Leaf!));
                var lists = column.List();
                var (start, count) = lists.Range(row);
                long bytes = count == 0 ? 2L * Leaves.Length : 0;
                for (int k = 0; k < count; k++)
                    bytes += Children[0].RowBytes(lists.Child, start + k);
                return bytes;
        }
    }
}
