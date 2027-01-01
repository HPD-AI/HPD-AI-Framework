namespace HPD.ML.Abstractions;

/// <summary>What a column holds.</summary>
public enum DataKind
{
    Bool, Int8, Int16, Int32, Int64, UInt8, UInt16, UInt32, UInt64, Float16, Float32, Float64,
    /// <summary>Days since 1970-01-01, as int.</summary>
    Date,
    /// <summary>Time of day since midnight, as long in the type's unit.</summary>
    Time,
    /// <summary>Since 1970-01-01, as long in the type's unit.</summary>
    Timestamp,
    /// <summary>The number times ten to the scale, as Int128.</summary>
    Decimal,
    /// <summary>As UInt128, whose most significant byte is the first byte of the UUID.</summary>
    Uuid,
    Text, Bytes, Categorical, Vector, Sparse, List, Struct, Map,
    /// <summary>References to values that are read when asked for.</summary>
    Large
}

public enum TimeUnit { Second, Millisecond, Microsecond, Nanosecond }

/// <summary>The type of a column: its kind and what that kind needs to be read. Compared by value.</summary>
public sealed class DataType : IEquatable<DataType>
{
    public DataKind Kind { get; }
    /// <summary>For Time and Timestamp.</summary>
    public TimeUnit Unit { get; private init; }
    /// <summary>For Timestamp: the time zone, or null for a time without one.</summary>
    public string? TimeZone { get; private init; }
    /// <summary>For Decimal.</summary>
    public int Precision { get; private init; }
    /// <summary>For Decimal.</summary>
    public int Scale { get; private init; }
    /// <summary>For Vector: the dimensions of one row.</summary>
    public IReadOnlyList<int> Shape { get; private init; } = [];
    /// <summary>For Vector the number of values in a row, for Sparse the length of the vector that a row stands for.</summary>
    public int Size { get; private init; }
    /// <summary>The type of the values of a Vector, Sparse or List, the entry of a Map, or what a Large value reads as.</summary>
    public DataType? Element { get; private init; }
    /// <summary>For Struct.</summary>
    public IReadOnlyList<DataField> Fields { get; private init; } = [];
    /// <summary>For Categorical.</summary>
    public CategoryMap? Categories { get; private init; }

    private DataType(DataKind kind) => Kind = kind;

    public static DataType Bool { get; } = new(DataKind.Bool);
    public static DataType Int8 { get; } = new(DataKind.Int8);
    public static DataType Int16 { get; } = new(DataKind.Int16);
    public static DataType Int32 { get; } = new(DataKind.Int32);
    public static DataType Int64 { get; } = new(DataKind.Int64);
    public static DataType UInt8 { get; } = new(DataKind.UInt8);
    public static DataType UInt16 { get; } = new(DataKind.UInt16);
    public static DataType UInt32 { get; } = new(DataKind.UInt32);
    public static DataType UInt64 { get; } = new(DataKind.UInt64);
    public static DataType Float16 { get; } = new(DataKind.Float16);
    public static DataType Float32 { get; } = new(DataKind.Float32);
    public static DataType Float64 { get; } = new(DataKind.Float64);
    public static DataType Date { get; } = new(DataKind.Date);
    public static DataType Uuid { get; } = new(DataKind.Uuid);
    public static DataType Text { get; } = new(DataKind.Text);
    public static DataType Bytes { get; } = new(DataKind.Bytes);

    public static DataType Time(TimeUnit unit) => new(DataKind.Time) { Unit = unit };
    public static DataType Timestamp(TimeUnit unit, string? timeZone = null) => new(DataKind.Timestamp) { Unit = unit, TimeZone = timeZone };

    public static DataType Decimal(int precision, int scale)
    {
        if (precision is < 1 or > 38 || scale < 0 || scale > precision)
            throw new ArgumentException($"A decimal has 1 to 38 digits, with a scale from 0 to that number; not {precision} and {scale}.");
        return new(DataKind.Decimal) { Precision = precision, Scale = scale };
    }

    public static DataType Vector(DataType element, params ReadOnlySpan<int> shape)
    {
        if (element.ByteWidth == 0 || element.Kind == DataKind.Categorical)
            throw new ArgumentException($"A vector holds values of a fixed width, not {element}. Use a List.");
        long size = 1;
        foreach (int length in shape)
            size = length > 0 && size * length <= int.MaxValue ? size * length
                : throw new ArgumentException($"A vector's dimensions are positive and their product fits an int; {length} does not.");
        if (shape.IsEmpty)
            throw new ArgumentException("A vector needs at least one dimension.");
        return new(DataKind.Vector) { Element = element, Shape = shape.ToArray(), Size = (int)size };
    }

    public static DataType Sparse(DataType element, int size)
    {
        if (element.Kind is < DataKind.Bool or > DataKind.Float64)
            throw new ArgumentException($"A sparse vector holds numbers or yes and no, not {element}.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        return new(DataKind.Sparse) { Element = element, Size = size };
    }

    public static DataType Categorical(CategoryMap categories) => new(DataKind.Categorical) { Categories = categories };
    public static DataType List(DataType element) => new(DataKind.List) { Element = element };
    public static DataType Struct(params ReadOnlySpan<DataField> fields) => new(DataKind.Struct) { Fields = fields.ToArray() };
    public static DataType Map(DataType key, DataType value)
        => new(DataKind.Map) { Element = Struct(new DataField("key", key), new DataField("value", value)) };
    public static DataType Large(DataType value) => new(DataKind.Large) { Element = value };

    /// <summary>The type of a column of <typeparamref name="T"/> as it is stored.</summary>
    public static DataType Of<T>() where T : unmanaged
        => typeof(T) == typeof(bool) ? Bool
        : typeof(T) == typeof(sbyte) ? Int8
        : typeof(T) == typeof(short) ? Int16
        : typeof(T) == typeof(int) ? Int32
        : typeof(T) == typeof(long) ? Int64
        : typeof(T) == typeof(byte) ? UInt8
        : typeof(T) == typeof(ushort) ? UInt16
        : typeof(T) == typeof(uint) ? UInt32
        : typeof(T) == typeof(ulong) ? UInt64
        : typeof(T) == typeof(Half) ? Float16
        : typeof(T) == typeof(float) ? Float32
        : typeof(T) == typeof(double) ? Float64
        : throw new ArgumentException($"{typeof(T).Name} is not how any column is stored by itself. Give the DataType, such as DataType.Timestamp for a long.");

    /// <summary>
    /// The type of a column that holds values of a .NET type: a number, bool, string, byte[], DateTime, DateOnly,
    /// TimeOnly, decimal or Guid.
    /// </summary>
    /// <exception cref="NotSupportedException">No column holds such a value by itself.</exception>
    public static DataType From(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(string) ? Text
            : type == typeof(byte[]) ? Bytes
            : type == typeof(bool) ? Bool
            : type == typeof(sbyte) ? Int8
            : type == typeof(short) ? Int16
            : type == typeof(int) ? Int32
            : type == typeof(long) ? Int64
            : type == typeof(byte) ? UInt8
            : type == typeof(ushort) ? UInt16
            : type == typeof(uint) ? UInt32
            : type == typeof(ulong) ? UInt64
            : type == typeof(Half) ? Float16
            : type == typeof(float) ? Float32
            : type == typeof(double) ? Float64
            : type == typeof(DateTime) ? Timestamp(TimeUnit.Microsecond)
            : type == typeof(DateTimeOffset) ? Timestamp(TimeUnit.Microsecond, "UTC")
            : type == typeof(DateOnly) ? Date
            : type == typeof(TimeOnly) ? Time(TimeUnit.Microsecond)
            : type == typeof(decimal) ? Decimal(38, 18)
            : type == typeof(Guid) ? Uuid
            : throw new NotSupportedException($"No column holds a {type.Name}. Give the DataType, or convert the values.");
    }

    /// <summary>Whether it is a whole or floating number, a decimal, or yes or no.</summary>
    public bool IsNumber => Kind is >= DataKind.Bool and <= DataKind.Float64 or DataKind.Decimal;

    /// <summary>The .NET type in which one value is stored, for kinds that store one value of a fixed width.</summary>
    internal Type? Storage => Kind switch
    {
        DataKind.Bool => typeof(bool),
        DataKind.Int8 => typeof(sbyte),
        DataKind.Int16 => typeof(short),
        DataKind.Int32 or DataKind.Date or DataKind.Categorical => typeof(int),
        DataKind.Int64 or DataKind.Time or DataKind.Timestamp => typeof(long),
        DataKind.UInt8 => typeof(byte),
        DataKind.UInt16 => typeof(ushort),
        DataKind.UInt32 => typeof(uint),
        DataKind.UInt64 => typeof(ulong),
        DataKind.Float16 => typeof(Half),
        DataKind.Float32 => typeof(float),
        DataKind.Float64 => typeof(double),
        DataKind.Decimal => typeof(Int128),
        DataKind.Uuid => typeof(UInt128),
        _ => null
    };

    /// <summary>The bytes of one stored value, or 0 for kinds without a fixed width.</summary>
    internal int ByteWidth => Kind switch
    {
        DataKind.Bool or DataKind.Int8 or DataKind.UInt8 => 1,
        DataKind.Int16 or DataKind.UInt16 or DataKind.Float16 => 2,
        DataKind.Int32 or DataKind.UInt32 or DataKind.Float32 or DataKind.Date or DataKind.Categorical => 4,
        DataKind.Int64 or DataKind.UInt64 or DataKind.Float64 or DataKind.Time or DataKind.Timestamp => 8,
        DataKind.Decimal or DataKind.Uuid => 16,
        _ => 0
    };

    public bool Equals(DataType? other)
        => ReferenceEquals(this, other) || other is not null
        && Kind == other.Kind && Unit == other.Unit && TimeZone == other.TimeZone && Precision == other.Precision
        && Scale == other.Scale && Size == other.Size && Shape.SequenceEqual(other.Shape) && Equals(Element, other.Element)
        && Fields.Count == other.Fields.Count
        && Fields.Zip(other.Fields).All(pair => pair.First.Name == pair.Second.Name && pair.First.Type.Equals(pair.Second.Type))
        && (Categories is null ? other.Categories is null : Categories.SameAs(other.Categories));

    public override bool Equals(object? obj) => Equals(obj as DataType);
    public override int GetHashCode() => HashCode.Combine(Kind, Unit, Precision, Scale, Size, Element, Fields.Count);

    public override string ToString() => Kind switch
    {
        DataKind.Time => $"Time({Unit})",
        DataKind.Timestamp => TimeZone is null ? $"Timestamp({Unit})" : $"Timestamp({Unit}, {TimeZone})",
        DataKind.Decimal => $"Decimal({Precision}, {Scale})",
        DataKind.Vector => $"Vector({Element}, {string.Join(" x ", Shape)})",
        DataKind.Sparse => $"Sparse({Element}, {Size})",
        DataKind.List => $"List({Element})",
        DataKind.Struct => $"Struct({string.Join(", ", Fields.Select(f => $"{f.Name}: {f.Type}"))})",
        DataKind.Map => $"Map({Element!.Fields[0].Type}, {Element.Fields[1].Type})",
        DataKind.Large => $"Large({Element})",
        _ => Kind.ToString()
    };
}
