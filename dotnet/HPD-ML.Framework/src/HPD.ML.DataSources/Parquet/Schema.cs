namespace HPD.ML.DataSources;

using HPD.ML.Abstractions;

internal enum NodeKind { Leaf, Struct, List, Map }

/// <summary>A column or a part of one, with the levels that say where it is there.</summary>
internal sealed class Node
{
    public required NodeKind Kind;
    public required string Name;
    /// <summary>The definition level from which it is there, not missing.</summary>
    public required int Definition;
    public Node[] Children = [];
    /// <summary>For a list or map: its repetition level, and the definition level from which it has an element.</summary>
    public int Repetition, ElementDefinition;
    /// <summary>For a list that is read as a vector: the number of values of each row.</summary>
    public int VectorSize;
    public Leaf? Leaf;
    /// <summary>Its annotation was ignored, so the order of its statistics is not known.</summary>
    public bool NoStatistics;
    public DataType Type = DataType.Bytes;
    /// <summary>Why the column cannot be read, if it cannot.</summary>
    public string? Problem;

    public IEnumerable<Node> Leaves => Kind == NodeKind.Leaf ? [this] : Children.SelectMany(c => c.Leaves);
}

/// <summary>Builds the tree of columns from the footer's flat list, and says which type each is.</summary>
internal sealed class SchemaTree
{
    private readonly List<SchemaElement> _elements;
    private readonly int _maxDepth;
    private int _at = 1;

    public List<Node> Columns { get; } = [];
    public List<Node> Leaves { get; } = [];

    public SchemaTree(List<SchemaElement> elements, int maxDepth)
    {
        (_elements, _maxDepth) = (elements, maxDepth);
        for (int i = 0; i < elements[0].Children; i++)
            Columns.Add(Build(Take(), 0, 0, 1));
        if (_at != elements.Count)
            throw Thrift.Bad("the schema has columns that belong to nothing");
    }

    private SchemaElement Take() => _at < _elements.Count ? _elements[_at++] : throw Thrift.Bad("the schema ends before its columns do");

    /// <summary>A column or field, below a parent with these levels.</summary>
    private Node Build(SchemaElement element, int definition, int repetition, int depth)
    {
        if (element.Repetition != Repetition.Repeated)
            return Body(element, definition + (element.Repetition == Repetition.Optional ? 1 : 0), repetition, depth);
        // A repeated field that no LIST or MAP holds is a list that is never missing, of elements that are not either.
        return ListOf(element.Name, definition, repetition + 1, definition + 1, Body(element, definition + 1, repetition + 1, depth + 1));
    }

    private static Node ListOf(string name, int definition, int repetition, int elementDefinition, Node child) => new()
    {
        Kind = NodeKind.List, Name = name, Definition = definition, Repetition = repetition, ElementDefinition = elementDefinition,
        Children = [child], Type = DataType.List(child.Type), Problem = child.Problem
    };

    /// <summary>An element without regard to its own repetition.</summary>
    private Node Body(SchemaElement element, int definition, int repetition, int depth)
    {
        if (depth > _maxDepth)
            throw new InvalidDataException($"The Parquet schema nests more than {_maxDepth} deep.");
        if (element.Children == 0)
            return element.Type is null ? throw Thrift.Bad($"the group '{element.Name}' has no fields")
                : LeafOf(element, definition, repetition);

        var logical = element.Logical?.Kind ?? element.Converted switch
        {
            ConvertedType.List => Logical.List,
            ConvertedType.Map or ConvertedType.MapKeyValue => Logical.Map,
            _ => Logical.None
        };
        switch (logical)
        {
            case Logical.List or Logical.FiniteVector:
            {
                var repeated = Only(element);
                int below = definition + 1, level = repetition + 1;
                Node child;
                // The rules of LogicalTypes.md for the shapes that older writers made.
                if (repeated.Children == 0)
                    child = Body(repeated, below, level, depth + 1);
                else if (repeated.Children > 1 || repeated.Logical is { Kind: Logical.List or Logical.Map }
                    || repeated.Converted is ConvertedType.List or ConvertedType.Map
                    || repeated.Name == "array" || repeated.Name == element.Name + "_tuple"
                    || (_at < _elements.Count && _elements[_at].Repetition == Repetition.Repeated))
                    child = Body(repeated, below, level, depth + 1);
                else
                    child = Build(Take(), below, level, depth + 1);
                var list = ListOf(element.Name, definition, level, below, child);
                if (logical == Logical.FiniteVector)
                    AsVector(list, element.Logical!.Elements);
                return list;
            }
            case Logical.Map:
            {
                var repeated = Only(element);
                int below = definition + 1, level = repetition + 1;
                if (repeated.Children is not (1 or 2))
                    throw Thrift.Bad($"the map '{element.Name}' does not have a key and a value");
                var key = Build(Take(), below, level, depth + 1);
                if (repeated.Children == 1)
                    return ListOf(element.Name, definition, level, below, key);
                var value = Build(Take(), below, level, depth + 1);
                var entry = new Node
                {
                    Kind = NodeKind.Struct, Name = repeated.Name, Definition = below, Children = [key, value],
                    Type = DataType.Struct(new DataField("key", key.Type), new DataField("value", value.Type))
                };
                return new()
                {
                    Kind = NodeKind.Map, Name = element.Name, Definition = definition, Repetition = level, ElementDefinition = below,
                    Children = [entry], Type = DataType.Map(key.Type, value.Type), Problem = key.Problem ?? value.Problem
                };
            }
            default:
            {
                var children = new List<Node>();
                for (int i = 0; i < element.Children; i++)
                    children.Add(Build(Take(), definition, repetition, depth + 1));
                return new()
                {
                    Kind = NodeKind.Struct, Name = element.Name, Definition = definition, Children = [.. children],
                    Type = DataType.Struct([.. children.Select(c => new DataField(c.Name, c.Type))]),
                    Problem = element.Logical is { Kind: Logical.Variant } ? "VARIANT values are not read"
                        : children.Select(c => c.Problem).FirstOrDefault(p => p is not null)
                };
            }
        }
    }

    private SchemaElement Only(SchemaElement group)
    {
        var repeated = group.Children == 1 ? Take() : null;
        return repeated is { Repetition: Repetition.Repeated } ? repeated
            : throw Thrift.Bad($"the list or map '{group.Name}' does not hold one repeated field");
    }

    /// <summary>Reads a list of numbers or other fixed-width values as vectors, or records why it cannot be.</summary>
    public static void AsVector(Node list, int size)
    {
        if (list.Kind != NodeKind.List || list.Children[0] is not { Kind: NodeKind.Leaf } leaf
            || leaf.Type.Kind is DataKind.Text or DataKind.Bytes || size is <= 0 or > 1 << 24)
            list.Problem ??= $"a vector is a list of {size} numbers or other values of a fixed width, which this is not";
        else if (leaf.Problem is null)
            (list.VectorSize, list.Type) = (size, DataType.Vector(leaf.Type, size));
    }

    private Node LeafOf(SchemaElement element, int definition, int repetition)
    {
        var physical = element.Type!.Value;
        if (physical == PhysicalType.FixedLenByteArray && element.TypeLength is <= 0 or > 1 << 20)
            throw Thrift.Bad($"column '{element.Name}' has values of {element.TypeLength} bytes");
        var node = new Node
        {
            Kind = NodeKind.Leaf, Name = element.Name, Definition = definition,
            Leaf = new(Leaves.Count, physical, element.TypeLength, definition, repetition)
        };
        var (type, ignored) = TypeOf(element, physical);
        node.NoStatistics = ignored;
        if (type is not null)
            node.Type = type;
        else
            node.Problem = $"'{element.Name}' is {physical}{(element.Logical is { } l ? $" annotated {l.Kind}" : element.Converted is { } c ? $" annotated {c}" : "")}, which is not read";
        Leaves.Add(node);
        return node;
    }

    /// <summary>
    /// The type of a column, or null if it is not read. An annotation that is unknown, or that does not fit the physical
    /// type, is ignored as the format asks, and so are the column's statistics.
    /// </summary>
    private static (DataType? Type, bool Ignored) TypeOf(SchemaElement element, PhysicalType physical)
    {
        var logical = element.Logical;
        // Older writers say it with the converted type alone.
        logical ??= element.Converted switch
        {
            null => null,
            ConvertedType.Utf8 => new(Logical.String),
            ConvertedType.Enum => new(Logical.Enum),
            ConvertedType.Json => new(Logical.Json),
            ConvertedType.Bson => new(Logical.Bson),
            ConvertedType.Date => new(Logical.Date),
            ConvertedType.Decimal => new(Logical.Decimal) { Precision = element.Precision, Scale = element.Scale },
            ConvertedType.TimeMillis => new(Logical.Time) { Unit = 1, Utc = true },
            ConvertedType.TimeMicros => new(Logical.Time) { Unit = 2, Utc = true },
            ConvertedType.TimestampMillis => new(Logical.Timestamp) { Unit = 1, Utc = true },
            ConvertedType.TimestampMicros => new(Logical.Timestamp) { Unit = 2, Utc = true },
            >= ConvertedType.UInt8 and <= ConvertedType.Int64 and var integer => new(Logical.Integer)
            {
                Signed = integer >= ConvertedType.Int8,
                BitWidth = 8 << ((int)(integer - ConvertedType.UInt8) % 4)
            },
            _ => new((Logical)(-1))
        };

        var plain = physical switch
        {
            PhysicalType.Boolean => DataType.Bool,
            PhysicalType.Int32 => DataType.Int32,
            PhysicalType.Int64 => DataType.Int64,
            PhysicalType.Int96 => DataType.Timestamp(TimeUnit.Nanosecond),
            PhysicalType.Float => DataType.Float32,
            PhysicalType.Double => DataType.Float64,
            _ => DataType.Bytes
        };
        if (logical is null)
            return (plain, false);
        if (Annotated(element, physical, logical, plain) is { } type)
            return (type, false);
        // These mean something that is not read; their bytes alone would pass for something else.
        bool unread = logical.Kind is Logical.Decimal or Logical.Variant
            || logical.Kind == Logical.Timestamp && physical == PhysicalType.FixedLenByteArray
            || element.Logical is null && element.Converted == ConvertedType.Interval;
        return unread ? (null, false) : (plain, true);
    }

    private static DataType? Annotated(SchemaElement element, PhysicalType physical, LogicalType logical, DataType plain)
    {
        switch (logical.Kind, physical)
        {
            case (Logical.Unknown, _): return plain;        // always missing
            case (Logical.String or Logical.Enum or Logical.Json, PhysicalType.ByteArray): return DataType.Text;
            case (Logical.Bson or Logical.Geometry or Logical.Geography, PhysicalType.ByteArray): return DataType.Bytes;
            case (Logical.Date, PhysicalType.Int32): return DataType.Date;
            case (Logical.Time, PhysicalType.Int32) when logical.Unit == 1: return DataType.Time(TimeUnit.Millisecond);
            case (Logical.Time, PhysicalType.Int64) when logical.Unit is 2 or 3: return DataType.Time(Unit(logical.Unit));
            case (Logical.Timestamp, PhysicalType.Int64) when logical.Unit is >= 1 and <= 3:
                return DataType.Timestamp(Unit(logical.Unit), logical.Utc ? "UTC" : null);
            case (Logical.Integer, PhysicalType.Int32) when logical.BitWidth is 8 or 16 or 32:
                return logical.BitWidth == 8 ? logical.Signed ? DataType.Int8 : DataType.UInt8
                    : logical.BitWidth == 16 ? logical.Signed ? DataType.Int16 : DataType.UInt16
                    : logical.Signed ? DataType.Int32 : DataType.UInt32;
            case (Logical.Integer, PhysicalType.Int64) when logical.BitWidth == 64: return logical.Signed ? DataType.Int64 : DataType.UInt64;
            case (Logical.Decimal, PhysicalType.Int32 or PhysicalType.Int64 or PhysicalType.ByteArray or PhysicalType.FixedLenByteArray)
                when logical.Precision is >= 1 and <= 38 && logical.Scale >= 0 && logical.Scale <= logical.Precision:
                return DataType.Decimal(logical.Precision, logical.Scale);
            case (Logical.Uuid, PhysicalType.FixedLenByteArray) when element.TypeLength == 16: return DataType.Uuid;
            case (Logical.Float16, PhysicalType.FixedLenByteArray) when element.TypeLength == 2: return DataType.Float16;
            default: return null;
        }

        static TimeUnit Unit(int unit) => unit == 1 ? TimeUnit.Millisecond : unit == 2 ? TimeUnit.Microsecond : TimeUnit.Nanosecond;
    }

    /// <summary>The narrowest type that both widen into without loss, or null if there is none.</summary>
    public static DataType? Widen(DataType a, DataType b)
    {
        if (a.Equals(b))
            return a;
        if (a.Kind == DataKind.List && b.Kind == DataKind.List)
            return Widen(a.Element!, b.Element!) is { } element ? DataType.List(element) : null;
        if (a.Kind == DataKind.Vector && b.Kind == DataKind.Vector)
            return a.Size == b.Size && Widen(a.Element!, b.Element!) is { } element ? DataType.Vector(element, a.Size) : null;
        if (a.Kind == DataKind.Map && b.Kind == DataKind.Map)
        {
            var entry = Widen(a.Element!, b.Element!);
            return entry is null ? null : DataType.Map(entry.Fields[0].Type, entry.Fields[1].Type);
        }
        if (a.Kind == DataKind.Struct && b.Kind == DataKind.Struct)
        {
            if (!a.Fields.Select(f => f.Name).SequenceEqual(b.Fields.Select(f => f.Name)))
                return null;
            var fields = a.Fields.Zip(b.Fields, (x, y) => (x.Name, Type: Widen(x.Type, y.Type))).ToList();
            return fields.Any(f => f.Type is null) ? null : DataType.Struct([.. fields.Select(f => new DataField(f.Name, f.Type!))]);
        }
        if (a.Kind == DataKind.Decimal && b.Kind == DataKind.Decimal)
            return a.Scale == b.Scale ? DataType.Decimal(Math.Max(a.Precision, b.Precision), a.Scale) : null;
        var (kind, bits) = Number(a);
        var (other, more) = Number(b);
        if (kind == default || other == default)
            return null;

        if (kind == other)
            return bits >= more ? a : b;
        if (kind == 'f' || other == 'f')
        {
            // A whole number of 16 bits fits a float32's 24, and one of 32 bits a float64's 53.
            var (real, whole) = kind == 'f' ? (bits, more) : (more, bits);
            return whole > 32 ? null : real == 64 || whole == 32 ? DataType.Float64 : DataType.Float32;
        }
        // One signed and one not: a signed type with room for both.
        var (signed, unsigned) = kind == 'i' ? (bits, more) : (more, bits);
        return Math.Max(signed, unsigned * 2) switch
        {
            <= 16 => DataType.Int16,
            32 => DataType.Int32,
            64 => DataType.Int64,
            _ => null
        };

        static (char, int) Number(DataType type) => type.Kind switch
        {
            DataKind.Int8 => ('i', 8), DataKind.Int16 => ('i', 16), DataKind.Int32 => ('i', 32), DataKind.Int64 => ('i', 64),
            DataKind.UInt8 => ('u', 8), DataKind.UInt16 => ('u', 16), DataKind.UInt32 => ('u', 32), DataKind.UInt64 => ('u', 64),
            DataKind.Float16 => ('f', 16), DataKind.Float32 => ('f', 32), DataKind.Float64 => ('f', 64),
            _ => default
        };
    }
}
