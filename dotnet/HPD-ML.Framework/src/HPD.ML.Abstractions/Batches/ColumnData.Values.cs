using System.Buffers.Binary;
using System.Numerics;

namespace HPD.ML.Abstractions;

// Values as .NET objects, for the edges of the library: requests and answers, text files, and data built in code.
public sealed partial class ColumnData
{
    /// <summary>
    /// The value of a row as a .NET object, or null if it is missing. A vector, list or sparse vector is an array (of
    /// nullable values where some are missing), a struct a dictionary, and a large value what reading it gives. It
    /// allocates; loops over many rows read the typed views.
    /// </summary>
    public object? GetValue(int row)
    {
        CheckLive();
        if (!Validity[row])
            return null;
        switch (Type.Kind)
        {
            case DataKind.Date: return Typed<DateOnly>()[row];
            case DataKind.Time: return Typed<TimeOnly>()[row];
            case DataKind.Timestamp: return Typed<DateTime>()[row];
            case DataKind.Decimal: return Typed<decimal>()[row];
            case DataKind.Uuid: return Typed<Guid>()[row];
            case DataKind.Text or DataKind.Categorical: return Text().GetString(row);
            case DataKind.Bytes: return Utf8(row).ToArray();
            case DataKind.Large: return Large()[row]!.Read();
            case DataKind.Struct:
                var fields = new Dictionary<string, object?>(Type.Fields.Count);
                for (int i = 0; i < Children.Length; i++)
                    fields[Type.Fields[i].Name] = Children[i].GetValue(row);
                return fields;
            case DataKind.List or DataKind.Map:
                var (from, count) = List().Range(row);
                return Items(Children[0], from, count);
            case DataKind.Vector or DataKind.Sparse:
                return Type.Element!.Kind switch
                {
                    DataKind.Bool => Numbers<bool>(row),
                    DataKind.Int8 => Numbers<sbyte>(row),
                    DataKind.Int16 => Numbers<short>(row),
                    DataKind.Int32 => Numbers<int>(row),
                    DataKind.Int64 => Numbers<long>(row),
                    DataKind.UInt8 => Numbers<byte>(row),
                    DataKind.UInt16 => Numbers<ushort>(row),
                    DataKind.UInt32 => Numbers<uint>(row),
                    DataKind.UInt64 => Numbers<ulong>(row),
                    DataKind.Float16 => Numbers<Half>(row),
                    DataKind.Float32 => Numbers<float>(row),
                    DataKind.Float64 => Numbers<double>(row),
                    var kind => throw new NotSupportedException($"A vector of {kind} has no .NET array. Read its typed views.")
                };
            default:
                return Type.Kind switch
                {
                    DataKind.Bool => Fixed<bool>()[row],
                    DataKind.Int8 => Fixed<sbyte>()[row],
                    DataKind.Int16 => Fixed<short>()[row],
                    DataKind.Int32 => Fixed<int>()[row],
                    DataKind.Int64 => Fixed<long>()[row],
                    DataKind.UInt8 => Fixed<byte>()[row],
                    DataKind.UInt16 => Fixed<ushort>()[row],
                    DataKind.UInt32 => Fixed<uint>()[row],
                    DataKind.UInt64 => Fixed<ulong>()[row],
                    DataKind.Float16 => Fixed<Half>()[row],
                    DataKind.Float32 => Fixed<float>()[row],
                    _ => (object)Fixed<double>()[row]
                };
        }
    }

    private Array Numbers<T>(int row) where T : unmanaged
    {
        T[] values;
        if (Type.Kind == DataKind.Sparse)
        {
            var sparse = Sparse<T>()[row];
            values = new T[Type.Size];
            T?[]? gaps = null;
            for (int i = 0; i < sparse.Indices.Length; i++)
                values[sparse.Indices[i]] = sparse.Values[i];
            for (int i = 0; i < sparse.Indices.Length; i++)
                if (!sparse.Validity[i])
                {
                    gaps ??= [.. values.Select(v => (T?)v)];
                    gaps[sparse.Indices[i]] = null;
                }
            return (Array?)gaps ?? values;
        }

        values = Fixed<T>().Slice(row * Width, Width).ToArray();
        var valid = ElementValidity;
        int start = row * Width;
        T?[]? some = null;
        for (int i = 0; i < values.Length; i++)
            if (!valid[start + i])
            {
                some ??= [.. values.Select(v => (T?)v)];
                some[i] = null;
            }
        return (Array?)some ?? values;
    }

    // The values of one list, in an array of their own type where they have one.
    private static Array Items(ColumnData child, int from, int count)
    {
        var values = new object?[count];
        for (int i = 0; i < count; i++)
            values[i] = child.GetValue(from + i);
        bool there = !values.Contains(null);
        return child.Type.Kind switch
        {
            DataKind.Text or DataKind.Categorical => Array.ConvertAll(values, v => (string?)v),
            DataKind.Bool when there => Array.ConvertAll(values, v => (bool)v!),
            DataKind.Int32 when there => Array.ConvertAll(values, v => (int)v!),
            DataKind.Int64 when there => Array.ConvertAll(values, v => (long)v!),
            DataKind.Float32 when there => Array.ConvertAll(values, v => (float)v!),
            DataKind.Float64 when there => Array.ConvertAll(values, v => (double)v!),
            _ => values
        };
    }

    /// <summary>
    /// A column of .NET values; null is missing. The type is taken from the values unless one is given, and then numbers
    /// are converted to it, where that loses nothing but the precision of a floating number. Arrays of one length make a
    /// vector, and of several lengths a list.
    /// </summary>
    /// <exception cref="ArgumentException">A value is not of the type and cannot be converted.</exception>
    public static ColumnData FromArray(Array values, DataType? type = null, BatchPool? pool = null)
    {
        type ??= TypeOf(values);
        // Arrays that need no conversion are copied as they are. By the exact type: the runtime lets int[] pass for uint[].
        if (values.GetType() == type.Kind switch
        {
            DataKind.Bool => typeof(bool[]),
            DataKind.Int32 => typeof(int[]),
            DataKind.Int64 => typeof(long[]),
            DataKind.Float32 => typeof(float[]),
            DataKind.Float64 => typeof(double[]),
            _ => null
        })
            return values switch
            {
                bool[] v => From<bool>(v, type, pool),
                int[] v => From<int>(v, type, pool),
                long[] v => From<long>(v, type, pool),
                float[] v => From<float>(v, type, pool),
                _ => From<double>((double[])values, type, pool)
            };

        switch (type.Kind)
        {
            case DataKind.Bool: return Write<bool>(v => v is bool b ? b : throw Unfit(v, type));
            case DataKind.Int8: return Write(v => Number<sbyte>(v, type));
            case DataKind.Int16: return Write(v => Number<short>(v, type));
            case DataKind.Int32: return Write(v => Number<int>(v, type));
            case DataKind.Int64: return Write(v => Number<long>(v, type));
            case DataKind.UInt8: return Write(v => Number<byte>(v, type));
            case DataKind.UInt16: return Write(v => Number<ushort>(v, type));
            case DataKind.UInt32: return Write(v => Number<uint>(v, type));
            case DataKind.UInt64: return Write(v => Number<ulong>(v, type));
            case DataKind.Float16: return Write(v => Number<Half>(v, type));
            case DataKind.Float32: return Write(v => Number<float>(v, type));
            case DataKind.Float64: return Write(v => Number<double>(v, type));
            case DataKind.Date:
                return Write(v => v is DateOnly d ? d.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber : throw Unfit(v, type));
            case DataKind.Time:
                return Write(v => v is TimeOnly t ? InUnit(t.Ticks, type.Unit) : throw Unfit(v, type));
            case DataKind.Timestamp:
                return Write(v => v switch
                {
                    DateTime d => InUnit((d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d).Ticks - DateTime.UnixEpoch.Ticks, type.Unit),
                    DateTimeOffset d => InUnit(d.UtcTicks - DateTime.UnixEpoch.Ticks, type.Unit),
                    _ => throw Unfit(v, type)
                });
            case DataKind.Decimal:
                return Write(v => Scaled(v is decimal m ? m : Number<decimal>(v, type), type));
            case DataKind.Uuid:
                return Write<UInt128>(v =>
                {
                    if (v is not Guid id)
                        throw Unfit(v, type);
                    Span<byte> bytes = stackalloc byte[16];
                    id.TryWriteBytes(bytes, bigEndian: true, out _);
                    return BinaryPrimitives.ReadUInt128BigEndian(bytes);
                });
            case DataKind.Text or DataKind.Bytes:
                using (var text = new TextBuilder(type, pool: pool))
                {
                    foreach (var value in values)
                        if (value is null)
                            text.AppendMissing();
                        else if (value is string s && type.Kind == DataKind.Text)
                            text.Append(s);
                        else if (value is byte[] bytes)
                            text.Append((ReadOnlySpan<byte>)bytes);
                        else
                            throw Unfit(value, type);
                    return text.Finish();
                }
            case DataKind.Categorical:
                var map = type.Categories!;
                return Categorical(Write<int>(v => v is string s && map.TryGetCode(s, out int code) ? code
                    : throw new ArgumentException($"'{v}' is not one of the {map.Count} categories."), DataType.Int32), map);
            case DataKind.Vector:
                return Vectors(values, type, pool);
            case DataKind.List:
                var items = new List<object?>();
                using (var lists = new ListBuilder(pool))
                {
                    foreach (var value in values)
                        if (value is null)
                            lists.AppendMissing();
                        else if (value is Array list)
                        {
                            foreach (var item in list)
                                items.Add(item);
                            lists.Append(list.Length);
                        }
                        else
                            throw Unfit(value, type);
                    return lists.Finish(FromArray(items.ToArray(), type.Element, pool), type);
                }
            case DataKind.Large:
                var large = new LargeValue?[values.Length];
                for (int i = 0; i < large.Length; i++)
                    large[i] = values.GetValue(i) is var v && v is null or LargeValue ? (LargeValue?)v : throw Unfit(v, type);
                return Large(type.Element!, large, pool);
            default:
                throw new ArgumentException($"A column of {type} is not made from .NET values. Use its builder.");
        }

        ColumnData Write<T>(Func<object, T> convert, DataType? stored = null) where T : unmanaged
        {
            using var writer = new ColumnWriter<T>(stored ?? type, values.Length, pool);
            for (int i = 0; i < values.Length; i++)
                if (values.GetValue(i) is { } value)
                    writer.Append(convert(value));
                else
                    writer.AppendMissing();
            return writer.Finish();
        }
    }

    private static ArgumentException Unfit(object? value, DataType type)
        => new($"The {value?.GetType().Name ?? "null"} '{value}' cannot be a value of {type}.");

    private static T Number<T>(object value, DataType type) where T : INumber<T>
    {
        try
        {
            T result = value switch
            {
                bool b => b ? T.One : T.Zero,
                sbyte v => T.CreateChecked(v),
                short v => T.CreateChecked(v),
                int v => T.CreateChecked(v),
                long v => T.CreateChecked(v),
                byte v => T.CreateChecked(v),
                ushort v => T.CreateChecked(v),
                uint v => T.CreateChecked(v),
                ulong v => T.CreateChecked(v),
                Half v => T.CreateChecked(v),
                float v => T.CreateChecked(v),
                double v => T.CreateChecked(v),
                decimal v => T.CreateChecked(v),
                _ => throw Unfit(value, type)
            };
            // CreateChecked cuts the fraction off, and gives infinity for what is beyond a floating type.
            bool cut = type.Kind is >= DataKind.Int8 and <= DataKind.UInt64 && value switch
            {
                Half v => !Half.IsInteger(v),
                float v => !float.IsInteger(v),
                double v => !double.IsInteger(v),
                decimal v => !decimal.IsInteger(v),
                _ => false
            };
            bool grew = T.IsInfinity(result)
                && !(value is Half h && Half.IsInfinity(h) || value is float f && float.IsInfinity(f) || value is double d && double.IsInfinity(d));
            return cut || grew ? throw Unfit(value, type) : result;
        }
        catch (OverflowException)
        {
            throw Unfit(value, type);
        }
    }

    // What is finer than the unit is dropped, as a literal in an expression drops it: a DateTime has 100 ns.
    private static long InUnit(long ticks, TimeUnit unit)
    {
        long per = unit switch
        {
            TimeUnit.Second => TimeSpan.TicksPerSecond,
            TimeUnit.Millisecond => TimeSpan.TicksPerMillisecond,
            TimeUnit.Microsecond => TimeSpan.TicksPerMicrosecond,
            _ => 1
        };
        return unit == TimeUnit.Nanosecond ? checked(ticks * 100) : ticks / per - (ticks % per < 0 ? 1 : 0);
    }

    private static Int128 Scaled(decimal number, DataType type)
    {
        int most = Math.Min(type.Scale, 28);
        if (decimal.Round(number, most) != number)
            throw Unfit(number, type);
        number = decimal.Round(number, most);
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(number, bits);
        var mantissa = (Int128)new UInt128((uint)bits[2], ((ulong)(uint)bits[1] << 32) | (uint)bits[0]);
        for (int i = number.Scale; i < type.Scale; i++)
            mantissa = checked(mantissa * 10);
        return number < 0 ? -mantissa : mantissa;
    }

    private static ColumnData Vectors(Array values, DataType type, BatchPool? pool)
    {
        int size = type.Size, rows = values.Length;
        var items = new object?[checked(rows * size)];
        var missing = new List<int>();
        for (int row = 0; row < rows; row++)
        {
            if (values.GetValue(row) is not { } value)
            {
                missing.Add(row);
                continue;
            }
            if (value is not Array vector || vector.Length != size)
                throw new ArgumentException(
                    $"Row {row} has {(value as Array)?.Length.ToString() ?? "no"} values, but a vector of {size} is needed.");
            for (int i = 0; i < size; i++)
                items[row * size + i] = vector.GetValue(i);
        }

        var element = type.Element!;
        return element.Kind switch
        {
            DataKind.Bool => Fill<bool>(v => v is bool b ? b : throw Unfit(v, element)),
            DataKind.Int8 => Fill(v => Number<sbyte>(v, element)),
            DataKind.Int16 => Fill(v => Number<short>(v, element)),
            DataKind.Int32 => Fill(v => Number<int>(v, element)),
            DataKind.Int64 => Fill(v => Number<long>(v, element)),
            DataKind.UInt8 => Fill(v => Number<byte>(v, element)),
            DataKind.UInt16 => Fill(v => Number<ushort>(v, element)),
            DataKind.UInt32 => Fill(v => Number<uint>(v, element)),
            DataKind.UInt64 => Fill(v => Number<ulong>(v, element)),
            DataKind.Float16 => Fill(v => Number<Half>(v, element)),
            DataKind.Float32 => Fill(v => Number<float>(v, element)),
            DataKind.Float64 => Fill(v => Number<double>(v, element)),
            _ => throw new ArgumentException($"A vector of {element} is not made from .NET values. Use a ColumnWriter.")
        };

        ColumnData Fill<T>(Func<object, T> convert) where T : unmanaged
        {
            using var writer = new ColumnWriter<T>(type, rows, pool);
            int next = 0;
            for (int row = 0; row < rows; row++)
                if (next < missing.Count && missing[next] == row)
                {
                    writer.AppendMissingRow();
                    next++;
                }
                else
                    for (int i = 0; i < size; i++)
                        if (items[row * size + i] is { } item)
                            writer.Append(convert(item));
                        else
                            writer.AppendMissing();
            return writer.Finish();
        }
    }

    private static DataType TypeOf(Array values)
    {
        var element = values.GetType().GetElementType()!;
        var under = Nullable.GetUnderlyingType(element) ?? element;
        if (under == typeof(byte[]))
            return DataType.Bytes;
        if (under == typeof(decimal))
            return DataType.Decimal(38, values.Cast<decimal?>().Max(v => v?.Scale) ?? 0);
        if (under.IsArray)
        {
            var items = under.GetElementType()!;
            var lengths = values.Cast<Array?>().OfType<Array>().Select(v => v.Length).Distinct().Take(2).ToArray();
            var itemType = DataType.From(items);
            return lengths is [> 0] && itemType.ByteWidth > 0 ? DataType.Vector(itemType, lengths[0]) : DataType.List(itemType);
        }
        if (under != typeof(object))
            return DataType.From(under);

        // Boxed values say what they are; numbers of several types widen.
        DataType? type = null;
        foreach (var value in values)
        {
            if (value is null)
                continue;
            var next = value is Array array && value is not byte[] ? TypeOfArray(array) : DataType.From(value.GetType());
            if (type is null || type.Equals(next))
                type = next;
            else if (type.IsNumber && next.IsNumber && type.Kind != DataKind.Bool && next.Kind != DataKind.Bool)
                type = type.Kind >= DataKind.Float16 || next.Kind >= DataKind.Float16 ? DataType.Float64 : DataType.Int64;
            else if (type.Kind is DataKind.Vector or DataKind.List && next.Kind is DataKind.Vector or DataKind.List && type.Element!.Equals(next.Element))
                type = DataType.List(type.Element);
            else
                throw new ArgumentException($"The values are {type} and {next}. A column holds one type.");
        }
        return type ?? DataType.Text;

        static DataType TypeOfArray(Array array)
        {
            var items = DataType.From(array.GetType().GetElementType()!);
            return array.Length > 0 && items.ByteWidth > 0 ? DataType.Vector(items, array.Length) : DataType.List(items);
        }
    }
}
