namespace HPD.ML.Core;

using System.Diagnostics.CodeAnalysis;
using HPD.ML.Abstractions;

/// <summary>One value of one row as the .NET type that is asked for, which must be the one that the column holds.</summary>
internal static class RowValues
{
    /// <summary>False if the value is missing, or has missing values inside that T cannot hold.</summary>
    /// <exception cref="InvalidOperationException">The column holds another type.</exception>
    public static bool TryRead<T>(ColumnData data, int row, string column, [MaybeNullWhen(false)] out T value)
    {
        var type = data.Type;
        var held = type.Kind == DataKind.Large ? type.Element! : type;
        if (!Holds(held, typeof(T)))
            throw Wrong<T>(column, type);
        value = default;
        if (data.IsMissing(row))
            return false;

        // The common numbers are read as they are stored: nothing is allocated for them.
        if (type.Kind != DataKind.Large)
        {
            if (typeof(T) == typeof(float)) { value = (T)(object)data.Column<float>()[row]; return true; }
            if (typeof(T) == typeof(double)) { value = (T)(object)data.Column<double>()[row]; return true; }
            if (typeof(T) == typeof(bool)) { value = (T)(object)data.Column<bool>()[row]; return true; }
            if (typeof(T) == typeof(int)) { value = (T)(object)data.Column<int>()[row]; return true; }
            if (typeof(T) == typeof(long)) { value = (T)(object)data.Column<long>()[row]; return true; }
            if (typeof(T) == typeof(uint)) { value = (T)(object)data.Column<uint>()[row]; return true; }
        }

        var read = type.Kind == DataKind.Large ? data.Large()[row]!.Read() : data.GetValue(row)!;
        // By the exact type: the runtime lets int[] pass for uint[].
        if (read.GetType() == typeof(T))
        {
            value = (T)read;
            return true;
        }
        // A list comes as objects where it has gaps, and an array with gaps may be asked for one without them.
        if (read is Array array && held.Element is { } element)
        {
            object? items = element.Kind switch
            {
                DataKind.Bool => Items<bool, T>(array),
                DataKind.Int8 => Items<sbyte, T>(array),
                DataKind.Int16 => Items<short, T>(array),
                DataKind.Int32 => Items<int, T>(array),
                DataKind.Int64 => Items<long, T>(array),
                DataKind.UInt8 => Items<byte, T>(array),
                DataKind.UInt16 => Items<ushort, T>(array),
                DataKind.UInt32 => Items<uint, T>(array),
                DataKind.UInt64 => Items<ulong, T>(array),
                DataKind.Float16 => Items<Half, T>(array),
                DataKind.Float32 => Items<float, T>(array),
                DataKind.Float64 => Items<double, T>(array),
                DataKind.Date => Items<DateOnly, T>(array),
                DataKind.Time => Items<TimeOnly, T>(array),
                DataKind.Timestamp => Items<DateTime, T>(array),
                DataKind.Decimal => Items<decimal, T>(array),
                DataKind.Uuid => Items<Guid, T>(array),
                DataKind.Bytes => typeof(T) == typeof(byte[][]) ? array.Cast<byte[]?>().ToArray() : null,
                _ => null
            };
            if (items is not null)
            {
                value = (T)items;
                return true;
            }
            if (Gapped(array))
                return false;
        }
        throw new InvalidOperationException(
            $"Column '{column}' holds {type}, but its value reads as {read.GetType().Name}. Take it from ToTable.");
    }

    /// <summary>Why a value that is there was not given.</summary>
    public static string Gaps(ColumnData data, string column)
    {
        var held = data.Type.Kind == DataKind.Large ? data.Type.Element! : data.Type;
        var element = Name(held.Element!)!;
        return $"Column '{column}' has missing values inside its {element}[]. Ask for {element}?[] instead.";
    }

    // The items as E[] or E?[], whichever T is; null if T is E[] and one is missing.
    private static object? Items<E, T>(Array array) where E : struct
    {
        var items = new E?[array.Length];
        for (int i = 0; i < items.Length; i++)
            items[i] = (E?)array.GetValue(i);
        if (typeof(T) == typeof(E?[]))
            return items;
        return Array.TrueForAll(items, item => item.HasValue) ? Array.ConvertAll(items, item => item!.Value) : null;
    }

    private static bool Gapped(Array array)
    {
        foreach (var item in array)
            if (item is null)
                return true;
        return false;
    }

    private static bool Holds(DataType type, Type asked) => type.Kind switch
    {
        DataKind.Bool => asked == typeof(bool),
        DataKind.Int8 => asked == typeof(sbyte),
        DataKind.Int16 => asked == typeof(short),
        DataKind.Int32 => asked == typeof(int),
        DataKind.Int64 => asked == typeof(long),
        DataKind.UInt8 => asked == typeof(byte),
        DataKind.UInt16 => asked == typeof(ushort),
        DataKind.UInt32 => asked == typeof(uint),
        DataKind.UInt64 => asked == typeof(ulong),
        DataKind.Float16 => asked == typeof(Half),
        DataKind.Float32 => asked == typeof(float),
        DataKind.Float64 => asked == typeof(double),
        DataKind.Date => asked == typeof(DateOnly),
        DataKind.Time => asked == typeof(TimeOnly),
        DataKind.Timestamp => asked == typeof(DateTime),
        DataKind.Decimal => asked == typeof(decimal),
        DataKind.Uuid => asked == typeof(Guid),
        DataKind.Text or DataKind.Categorical => asked == typeof(string),
        DataKind.Bytes => asked == typeof(byte[]),
        DataKind.Struct => asked == typeof(Dictionary<string, object?>),
        DataKind.Map => asked == typeof(object[]),
        DataKind.Large => Holds(type.Element!, asked),
        _ => type.Element!.Kind switch
        {
            DataKind.Bool => asked == typeof(bool[]) || asked == typeof(bool?[]),
            DataKind.Int8 => asked == typeof(sbyte[]) || asked == typeof(sbyte?[]),
            DataKind.Int16 => asked == typeof(short[]) || asked == typeof(short?[]),
            DataKind.Int32 => asked == typeof(int[]) || asked == typeof(int?[]),
            DataKind.Int64 => asked == typeof(long[]) || asked == typeof(long?[]),
            DataKind.UInt8 => asked == typeof(byte[]) || asked == typeof(byte?[]),
            DataKind.UInt16 => asked == typeof(ushort[]) || asked == typeof(ushort?[]),
            DataKind.UInt32 => asked == typeof(uint[]) || asked == typeof(uint?[]),
            DataKind.UInt64 => asked == typeof(ulong[]) || asked == typeof(ulong?[]),
            DataKind.Float16 => asked == typeof(Half[]) || asked == typeof(Half?[]),
            DataKind.Float32 => asked == typeof(float[]) || asked == typeof(float?[]),
            DataKind.Float64 => asked == typeof(double[]) || asked == typeof(double?[]),
            // Vectors of other values have no .NET array.
            _ when type.Kind != DataKind.List => false,
            DataKind.Date => asked == typeof(DateOnly[]) || asked == typeof(DateOnly?[]),
            DataKind.Time => asked == typeof(TimeOnly[]) || asked == typeof(TimeOnly?[]),
            DataKind.Timestamp => asked == typeof(DateTime[]) || asked == typeof(DateTime?[]),
            DataKind.Decimal => asked == typeof(decimal[]) || asked == typeof(decimal?[]),
            DataKind.Uuid => asked == typeof(Guid[]) || asked == typeof(Guid?[]),
            DataKind.Text or DataKind.Categorical => asked == typeof(string[]),
            DataKind.Bytes => asked == typeof(byte[][]),
            _ => asked == typeof(object[])
        }
    };

    // The type to ask for, as C# writes it; null if there is none.
    private static string? Name(DataType type) => type.Kind switch
    {
        DataKind.Bool => "bool",
        DataKind.Int8 => "sbyte",
        DataKind.Int16 => "short",
        DataKind.Int32 => "int",
        DataKind.Int64 => "long",
        DataKind.UInt8 => "byte",
        DataKind.UInt16 => "ushort",
        DataKind.UInt32 => "uint",
        DataKind.UInt64 => "ulong",
        DataKind.Float16 => "Half",
        DataKind.Float32 => "float",
        DataKind.Float64 => "double",
        DataKind.Date => "DateOnly",
        DataKind.Time => "TimeOnly",
        DataKind.Timestamp => "DateTime",
        DataKind.Decimal => "decimal",
        DataKind.Uuid => "Guid",
        DataKind.Text or DataKind.Categorical => "string",
        DataKind.Bytes => "byte[]",
        DataKind.Struct => "Dictionary<string, object?>",
        DataKind.Map => "object[]",
        DataKind.Large => Name(type.Element!),
        DataKind.List => type.Element!.Kind is DataKind.List or DataKind.Vector or DataKind.Sparse or DataKind.Struct or DataKind.Map or DataKind.Large
            ? "object[]" : $"{Name(type.Element)}[]",
        _ => type.Element!.Kind <= DataKind.Float64 ? $"{Name(type.Element)}[]" : null
    };

    private static InvalidOperationException Wrong<T>(string column, DataType type) => new(
        Name(type) is { } name
            ? $"Column '{column}' holds {type}, not {Shown(typeof(T))}. Ask for it with Get<{name}>."
            : $"Column '{column}' holds {type}, which has no .NET array. Take it from ToTable and read its typed views.");

    // A .NET type as C# writes it.
    private static string Shown(Type type)
        => Nullable.GetUnderlyingType(type) is { } under ? $"{Shown(under)}?"
        : type.IsArray ? $"{Shown(type.GetElementType()!)}[]"
        : type == typeof(float) ? "float"
        : type == typeof(double) ? "double"
        : type == typeof(bool) ? "bool"
        : type == typeof(sbyte) ? "sbyte"
        : type == typeof(byte) ? "byte"
        : type == typeof(short) ? "short"
        : type == typeof(ushort) ? "ushort"
        : type == typeof(int) ? "int"
        : type == typeof(uint) ? "uint"
        : type == typeof(long) ? "long"
        : type == typeof(ulong) ? "ulong"
        : type == typeof(string) ? "string"
        : type == typeof(decimal) ? "decimal"
        : type == typeof(object) ? "object"
        : type.Name;
}
