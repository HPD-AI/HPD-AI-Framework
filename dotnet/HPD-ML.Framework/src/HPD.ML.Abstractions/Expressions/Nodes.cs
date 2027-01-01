using System.Numerics;
using System.Numerics.Tensors;
using System.Text;

namespace HPD.ML.Abstractions;

/// <summary>Moving values between columns and .NET types for expressions.</summary>
internal static class Values
{
    public static DataType TypeOf<T>(T value) => value switch
    {
        bool => DataType.Bool,
        sbyte => DataType.Int8,
        short => DataType.Int16,
        int => DataType.Int32,
        long => DataType.Int64,
        byte => DataType.UInt8,
        ushort => DataType.UInt16,
        uint => DataType.UInt32,
        ulong => DataType.UInt64,
        Half => DataType.Float16,
        float => DataType.Float32,
        double => DataType.Float64,
        string => DataType.Text,
        byte[] => DataType.Bytes,
        DateTime => DataType.Timestamp(TimeUnit.Microsecond),
        DateOnly => DataType.Date,
        TimeOnly => DataType.Time(TimeUnit.Microsecond),
        decimal m => DataType.Decimal(38, m.Scale),
        Guid => DataType.Uuid,
        _ => throw new InvalidOperationException($"A {typeof(T).Name} cannot be written into an expression.")
    };

    public static ColumnData Repeat<T>(T value, int rows, BatchPool pool)
    {
        switch (value)
        {
            case bool v: return Fill(v, DataType.Bool);
            case sbyte v: return Fill(v, DataType.Int8);
            case short v: return Fill(v, DataType.Int16);
            case int v: return Fill(v, DataType.Int32);
            case long v: return Fill(v, DataType.Int64);
            case byte v: return Fill(v, DataType.UInt8);
            case ushort v: return Fill(v, DataType.UInt16);
            case uint v: return Fill(v, DataType.UInt32);
            case ulong v: return Fill(v, DataType.UInt64);
            case Half v: return Fill(v, DataType.Float16);
            case float v: return Fill(v, DataType.Float32);
            case double v: return Fill(v, DataType.Float64);
            case DateTime v: return Fill((v.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond, TypeOf(v));
            case DateOnly v: return Fill(v.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber, DataType.Date);
            case TimeOnly v: return Fill(v.Ticks / TimeSpan.TicksPerMicrosecond, TypeOf(v));
            case decimal v:
                Span<int> bits = stackalloc int[4];
                decimal.GetBits(v, bits);
                var number = (Int128)new UInt128((uint)bits[2], ((ulong)(uint)bits[1] << 32) | (uint)bits[0]);
                return Fill(v < 0 ? -number : number, TypeOf(v));
            case Guid v:
                Span<byte> bytes = stackalloc byte[16];
                v.TryWriteBytes(bytes, bigEndian: true, out _);
                return Fill(System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes), DataType.Uuid);
            default:
                using (var text = new TextBuilder(TypeOf(value), pool: pool))
                {
                    for (int i = 0; i < rows; i++)
                    {
                        if (value is string s)
                            text.Append(s);
                        else
                            text.Append((byte[])(object)value!);
                    }
                    return text.Finish();
                }
        }

        ColumnData Fill<TStored>(TStored stored, DataType type) where TStored : unmanaged
        {
            using var writer = new ColumnWriter<TStored>(type, rows, pool);
            writer.AppendSpan(rows).Fill(stored);
            return writer.Finish();
        }
    }

    /// <summary>The values of a result as T: the column's own memory where it stores T, else converted into an array.</summary>
    public static ReadOnlySpan<T> Of<T>(ColumnData column)
    {
        if (column.Type.Storage == typeof(T))
            return Cast<T>.Stored(column);
        var converted = new T[column.Length];
        for (int row = 0; row < converted.Length; row++)
            if (!column.IsMissing(row))
                converted[row] = Cast<T>.Read(column, row);
        return converted;
    }

    // T is not constrained to unmanaged where expressions are declared, so it is spelled out here.
    private static class Cast<T>
    {
        public static ReadOnlySpan<T> Stored(ColumnData column)
        {
            if (typeof(T) == typeof(bool)) return Span<bool>(column);
            if (typeof(T) == typeof(sbyte)) return Span<sbyte>(column);
            if (typeof(T) == typeof(short)) return Span<short>(column);
            if (typeof(T) == typeof(int)) return Span<int>(column);
            if (typeof(T) == typeof(long)) return Span<long>(column);
            if (typeof(T) == typeof(byte)) return Span<byte>(column);
            if (typeof(T) == typeof(ushort)) return Span<ushort>(column);
            if (typeof(T) == typeof(uint)) return Span<uint>(column);
            if (typeof(T) == typeof(ulong)) return Span<ulong>(column);
            if (typeof(T) == typeof(Half)) return Span<Half>(column);
            if (typeof(T) == typeof(float)) return Span<float>(column);
            return Span<double>(column);
        }

        private static ReadOnlySpan<T> Span<TStored>(ColumnData column) where TStored : unmanaged
        {
            var stored = column.Fixed<TStored>();
            return System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(
                ref System.Runtime.CompilerServices.Unsafe.As<TStored, T>(
                    ref System.Runtime.InteropServices.MemoryMarshal.GetReference(stored)), stored.Length);
        }

        public static T Read(ColumnData column, int row)
        {
            if (typeof(T) == typeof(DateTime)) return (T)(object)column.Read<DateTime>(row);
            if (typeof(T) == typeof(DateOnly)) return (T)(object)column.Read<DateOnly>(row);
            if (typeof(T) == typeof(TimeOnly)) return (T)(object)column.Read<TimeOnly>(row);
            if (typeof(T) == typeof(decimal)) return (T)(object)column.Read<decimal>(row);
            return (T)(object)column.Read<Guid>(row);
        }
    }

    /// <summary>The bits of the rows where both are there, or null if all are.</summary>
    public static Block? Both(ColumnData left, ColumnData? right, BatchPool pool)
    {
        var a = left.Validity;
        var b = right is null ? default : right.Validity;
        if (a.AllValid && (right is null || b.AllValid))
            return null;
        using var bits = new BitBuilder(pool);
        for (int row = 0; row < left.Length; row++)
            bits.Add(a[row] && (right is null || b[row]));
        return bits.Take();
    }

    /// <summary>Memory for results. The validity bits are given up if there is none.</summary>
    public static Block Rent(long bytes, Block? valid, BatchPool pool)
    {
        try
        {
            return pool.Rent(bytes);
        }
        catch
        {
            valid?.Release();
            throw;
        }
    }

    /// <summary>A column of fixed-width results for the caller to fill.</summary>
    public static ColumnData Result<T>(DataType type, int rows, Block? valid, BatchPool pool, out Span<T> values) where T : unmanaged
    {
        var block = Rent((long)rows * type.ByteWidth, valid, pool);
        values = block.Span<T>()[..rows];
        return ColumnData.Made(type, rows, valid, block);
    }

    /// <summary>A block as T, which is one of the number types a column stores.</summary>
    public static Span<T> Writable<T>(Block block, int length)
        => System.Runtime.InteropServices.MemoryMarshal.CreateSpan(
            ref System.Runtime.CompilerServices.Unsafe.As<byte, T>(ref block.Span<byte>()[0]), length);

    public static void ZeroMissing<T>(ColumnData column, Span<T> values) where T : unmanaged
    {
        var valid = column.Validity;
        if (!valid.AllValid)
            for (int row = 0; row < values.Length; row++)
                if (!valid[row])
                    values[row] = default;
    }
}

internal sealed class Arithmetic<T>(ExprOp op, Expr<T> left, Expr<T> right) : Expr<T>(op, left, right)
    where T : INumber<T>
{
    public override DataType Bind(DataSchema schema)
    {
        var a = left.Bind(schema);
        right.Bind(schema);
        if (typeof(T) == typeof(decimal))
            throw new InvalidOperationException("Expressions do no arithmetic in decimal. Convert with As<double>() first.");
        return a;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = left is Literal<T> ? null : left.Run(batch, pool);
        using var b = right is Literal<T> && a is not null ? null : right.Run(batch, pool);
        var x = a is null ? default : Values.Of<T>(a);
        var y = b is null ? default : Values.Of<T>(b);
        var valid = a is null ? Values.Both(b!, null, pool) : Values.Both(a, b, pool);
        return Compute(x, y, a is null, b is null, batch.Rows, (a ?? b)!.Type, valid, pool);
    }

    private ColumnData Compute(ReadOnlySpan<T> x, ReadOnlySpan<T> y, bool literalLeft, bool literalRight, int rows,
        DataType type, Block? valid, BatchPool pool)
    {
        // Every T here is one of the number types a column stores, all unmanaged.
        T first = literalLeft ? ((Literal<T>)left).Value : default!;
        T second = literalRight ? ((Literal<T>)right).Value : default!;
        var block = Values.Rent((long)rows * type.ByteWidth, valid, pool);
        var result = ColumnData.Made(type, rows, valid, block);
        try
        {
            var to = Values.Writable<T>(block, rows);
            bool whole = T.IsInteger(T.One) && typeof(T) != typeof(Half) && typeof(T) != typeof(float) && typeof(T) != typeof(double);
            if (Op == ExprOp.Divide && whole)
            {
                var there = result.Validity;
                for (int row = 0; row < rows; row++)
                {
                    if (!there[row])
                        continue;
                    T divisor = literalRight ? second : y[row];
                    if (T.IsZero(divisor))
                        throw new DivideByZeroException($"Row {row} of the batch divides a whole number by zero in {this}. Filter such rows first, or use As<double>().");
                    to[row] = (literalLeft ? first : x[row]) / divisor;
                }
                return result;
            }

            if (literalRight)
            {
                switch (Op)
                {
                    case ExprOp.Add: TensorPrimitives.Add(x, second, to); break;
                    case ExprOp.Subtract: TensorPrimitives.Subtract(x, second, to); break;
                    case ExprOp.Multiply: TensorPrimitives.Multiply(x, second, to); break;
                    default: TensorPrimitives.Divide(x, second, to); break;
                }
            }
            else if (literalLeft)
            {
                for (int row = 0; row < rows; row++)
                    to[row] = Op switch
                    {
                        ExprOp.Add => first + y[row],
                        ExprOp.Subtract => first - y[row],
                        ExprOp.Multiply => first * y[row],
                        _ => first / y[row]
                    };
            }
            else
            {
                switch (Op)
                {
                    case ExprOp.Add: TensorPrimitives.Add(x, y, to); break;
                    case ExprOp.Subtract: TensorPrimitives.Subtract(x, y, to); break;
                    case ExprOp.Multiply: TensorPrimitives.Multiply(x, y, to); break;
                    default: TensorPrimitives.Divide(x, y, to); break;
                }
            }

            var present = result.Validity;
            if (!present.AllValid)
                for (int row = 0; row < rows; row++)
                    if (!present[row])
                        to[row] = default!;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    public override string ToString()
        => $"({left} {Op switch { ExprOp.Add => "+", ExprOp.Subtract => "-", ExprOp.Multiply => "*", _ => "/" }} {right})";
}

internal sealed class Numeric<T>(ExprOp op, Expr<T> left, Expr<T> right) : Comparison<T>(op, left, right)
    where T : IComparisonOperators<T, T, bool>
{
    // The operators, not CompareTo, which would order NaN.
    protected override bool Holds(T a, T b) => Op switch
    {
        ExprOp.Less => a < b,
        ExprOp.LessOrEqual => a <= b,
        ExprOp.Greater => a > b,
        _ => a >= b
    };
}

/// <summary>Dates and times, which have the operators but not the interface that says so.</summary>
internal sealed class Chronological<T>(ExprOp op, Expr<T> left, Expr<T> right) : Comparison<T>(op, left, right)
    where T : IComparable<T>
{
    protected override bool Holds(T a, T b) => Op switch
    {
        ExprOp.Less => a.CompareTo(b) < 0,
        ExprOp.LessOrEqual => a.CompareTo(b) <= 0,
        ExprOp.Greater => a.CompareTo(b) > 0,
        _ => a.CompareTo(b) >= 0
    };
}

internal abstract class Comparison<T>(ExprOp op, Expr<T> left, Expr<T> right) : Expr<bool>(op, left, right)
{
    protected abstract bool Holds(T a, T b);

    public override DataType Bind(DataSchema schema)
    {
        left.Bind(schema);
        right.Bind(schema);
        return DataType.Bool;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = left is Literal<T> ? null : left.Run(batch, pool);
        using var b = right is Literal<T> && a is not null ? null : right.Run(batch, pool);
        var x = a is null ? default : Values.Of<T>(a);
        var y = b is null ? default : Values.Of<T>(b);
        var valid = a is null ? Values.Both(b!, null, pool) : Values.Both(a, b, pool);
        var result = Values.Result<bool>(DataType.Bool, batch.Rows, valid, pool, out var to);
        T first = a is null ? ((Literal<T>)left).Value : default!;
        T second = b is null ? ((Literal<T>)right).Value : default!;
        var there = result.Validity;
        for (int row = 0; row < to.Length; row++)
            to[row] = there[row] && Holds(a is null ? first : x[row], b is null ? second : y[row]);
        return result;
    }
}

internal sealed class Equality<T>(ExprOp op, Expr<T> left, Expr<T> right) : Expr<bool>(op, left, right)
{
    public override DataType Bind(DataSchema schema)
    {
        var a = left.Bind(schema);
        var b = right.Bind(schema);
        if (a.Kind is DataKind.Vector or DataKind.Sparse)
            throw new InvalidOperationException($"Is and IsNot compare single values, not {a}.");
        if (typeof(T) == typeof(Category) && !a.Equals(b))
            throw new InvalidOperationException("Categorical columns of different categories cannot be compared. Compare them as text.");
        return DataType.Bool;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = left.Run(batch, pool);
        // A text written into the expression is compared as it is, not made into a column of copies.
        byte[]? text = right is Literal<T> literal ? literal.Value as byte[] ?? (literal.Value is string s ? Encoding.UTF8.GetBytes(s) : null) : null;
        using var b = text is null ? right.Run(batch, pool) : null;
        var result = Values.Result<bool>(DataType.Bool, batch.Rows, Values.Both(a, b, pool), pool, out var to);
        bool wanted = Op == ExprOp.Is;
        var valid = result.Validity;

        if (a.Type.Kind is DataKind.Text or DataKind.Bytes or DataKind.Categorical)
        {
            for (int row = 0; row < to.Length; row++)
                to[row] = valid[row] && a.Utf8(row).SequenceEqual(b is null ? text : b.Utf8(row)) == wanted;
        }
        else
        {
            var x = Values.Of<T>(a);
            var y = Values.Of<T>(b!);
            var comparer = EqualityComparer<T>.Default;
            bool floating = typeof(T) == typeof(float) || typeof(T) == typeof(double) || typeof(T) == typeof(Half);
            for (int row = 0; row < to.Length; row++)
            {
                if (!valid[row])
                    continue;
                // Equals says that NaN equals NaN, which a condition does not.
                bool equal = comparer.Equals(x[row], y[row]) && !(floating && IsNaN(x[row]));
                to[row] = equal == wanted;
            }
        }
        return result;
    }

    private static bool IsNaN(T value) => value switch
    {
        float f => float.IsNaN(f),
        double d => double.IsNaN(d),
        Half h => Half.IsNaN(h),
        _ => false
    };
}

internal sealed class CategoryEquality(ExprOp op, Expr<Category> left, string value) : Expr<bool>(op, left, new Literal<string>(value))
{
    public override DataType Bind(DataSchema schema)
    {
        left.Bind(schema);
        return DataType.Bool;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = left.Run(batch, pool);
        var result = Values.Result<bool>(DataType.Bool, batch.Rows, Values.Both(a, null, pool), pool, out var to);
        var codes = a.Fixed<int>();
        int wanted = a.Type.Categories!.TryGetCode(value, out int code) ? code : -1;
        var valid = result.Validity;
        for (int row = 0; row < to.Length; row++)
            to[row] = valid[row] && (codes[row] == wanted) == (Op == ExprOp.Is);
        return result;
    }
}

internal sealed class Missing(Expr operand) : Expr<bool>(ExprOp.IsMissing, operand)
{
    public override DataType Bind(DataSchema schema)
    {
        operand.Bind(schema);
        return DataType.Bool;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = operand.Run(batch, pool);
        var result = Values.Result<bool>(DataType.Bool, batch.Rows, null, pool, out var to);
        var valid = a.Validity;
        for (int row = 0; row < to.Length; row++)
            to[row] = !valid[row];
        return result;
    }
}

internal sealed class Logical(ExprOp op, Expr<bool> left, Expr<bool> right) : Expr<bool>(op, left, right)
{
    public override DataType Bind(DataSchema schema)
    {
        left.Bind(schema);
        right.Bind(schema);
        return DataType.Bool;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = left.Run(batch, pool);
        using var b = right.Run(batch, pool);
        var x = a.Fixed<bool>();
        var y = b.Fixed<bool>();
        var xv = a.Validity;
        var yv = b.Validity;
        bool settles = Op == ExprOp.Or;     // true settles "or", false settles "and", whatever the other side is

        Block? valid = null;
        if (!xv.AllValid || !yv.AllValid)
        {
            using var bits = new BitBuilder(pool);
            for (int row = 0; row < x.Length; row++)
                bits.Add((xv[row] && yv[row]) || (xv[row] && x[row] == settles) || (yv[row] && y[row] == settles));
            valid = bits.Take();
        }
        var result = Values.Result<bool>(DataType.Bool, batch.Rows, valid, pool, out var to);
        // A missing value is stored as false, which is the right operand in every row that has an answer.
        for (int row = 0; row < to.Length; row++)
            to[row] = Op == ExprOp.Or ? x[row] | y[row] : x[row] & y[row];
        Values.ZeroMissing(result, to);
        return result;
    }
}

internal sealed class Negation(Expr<bool> operand) : Expr<bool>(ExprOp.Not, operand)
{
    public override DataType Bind(DataSchema schema)
    {
        operand.Bind(schema);
        return DataType.Bool;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = operand.Run(batch, pool);
        var result = Values.Result<bool>(DataType.Bool, batch.Rows, Values.Both(a, null, pool), pool, out var to);
        var x = a.Fixed<bool>();
        for (int row = 0; row < to.Length; row++)
            to[row] = !x[row];
        Values.ZeroMissing(result, to);
        return result;
    }
}

internal sealed class Negate<T>(Expr<T> operand) : Expr<T>(ExprOp.Negate, operand)
    where T : INumber<T>
{
    public override DataType Bind(DataSchema schema)
    {
        var type = operand.Bind(schema);
        if (typeof(T) == typeof(decimal))
            throw new InvalidOperationException("Expressions do no arithmetic in decimal. Convert with As<double>() first.");
        return type;
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = operand.Run(batch, pool);
        var x = Values.Of<T>(a);
        var valid = Values.Both(a, null, pool);
        var block = Values.Rent((long)batch.Rows * a.Type.ByteWidth, valid, pool);
        var result = ColumnData.Made(a.Type, batch.Rows, valid, block);
        var to = Values.Writable<T>(block, batch.Rows);
        var there = result.Validity;
        // A missing value stays 0, not -0.
        for (int row = 0; row < to.Length; row++)
            to[row] = there[row] ? -x[row] : default!;
        return result;
    }
}

internal sealed class Conversion<TFrom, TTo>(Expr<TFrom> operand) : Expr<TTo>(ExprOp.Convert, operand)
    where TTo : unmanaged, INumber<TTo>
{
    public override DataType Bind(DataSchema schema)
    {
        var type = operand.Bind(schema);
        if (type.Kind is not (>= DataKind.Bool and <= DataKind.Float64 or DataKind.Decimal))
            throw new InvalidOperationException($"As converts numbers and yes or no, not {type}.");
        return DataType.Of<TTo>();
    }

    internal override ColumnData Run(ColumnBatch batch, BatchPool pool)
    {
        using var a = operand.Run(batch, pool);
        var result = Values.Result<TTo>(DataType.Of<TTo>(), batch.Rows, Values.Both(a, null, pool), pool, out var to);
        try
        {
            var x = Values.Of<TFrom>(a);
            var valid = result.Validity;
            for (int row = 0; row < to.Length; row++)
                to[row] = valid[row] ? Convert(x[row], row) : default;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private TTo Convert(TFrom value, int row)
    {
        try
        {
            return value switch
            {
                bool v => v ? TTo.One : TTo.Zero,
                sbyte v => TTo.CreateChecked(v),
                short v => TTo.CreateChecked(v),
                int v => TTo.CreateChecked(v),
                long v => TTo.CreateChecked(v),
                byte v => TTo.CreateChecked(v),
                ushort v => TTo.CreateChecked(v),
                uint v => TTo.CreateChecked(v),
                ulong v => TTo.CreateChecked(v),
                Half v => Number(v),
                float v => Number(v),
                double v => Number(v),
                decimal v => TTo.CreateChecked(v),
                _ => throw new InvalidOperationException($"As converts numbers, not {typeof(TFrom).Name}.")
            };
        }
        catch (OverflowException)
        {
            throw new OverflowException($"Row {row} of the batch is {value}, which does not fit {typeof(TTo).Name}. Filter or limit it first.");
        }
    }

    // CreateChecked turns NaN into a whole number's 0, which would be a silent wrong value.
    private static TTo Number<TNumber>(TNumber value) where TNumber : INumber<TNumber>
        => TNumber.IsNaN(value) && !TTo.IsNaN(TTo.CreateSaturating(double.NaN)) ? throw new OverflowException() : TTo.CreateChecked(value);
}
