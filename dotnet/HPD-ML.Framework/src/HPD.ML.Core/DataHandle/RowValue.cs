namespace HPD.ML.Core;

using System.Numerics;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>
/// The one conversion policy behind <see cref="IRow.GetValue{T}"/> and <see cref="IRow.TryGetValue{T}"/>.
/// The conversion table is documented on <see cref="IRow"/>.
/// </summary>
public static class RowValue
{
    /// <summary>Reads a stored value as <typeparamref name="T"/>, or returns false if they are incompatible.</summary>
    public static bool TryConvert<T>(object? stored, out T value) where T : allows ref struct
    {
        if (stored is LateValue late && typeof(T) != typeof(LateValue))
            stored = late.Read();

        if (typeof(T).IsValueType)
        {
            if (stored is null)
            {
                value = default!;
                return false;
            }

            if (stored.GetType() == typeof(T))
            {
                // Same type, so this is an ordinary unboxing. C# cannot spell it, because T may be a
                // ref struct (which is never the type of a boxed object).
                value = Unsafe.As<byte, T>(ref Unsafe.As<Box>(stored).FirstByte);
                return true;
            }

            return TryConvertNumber(stored, out value);
        }

        // The runtime lets int[] pass for uint[] or IReadOnlyList<uint>, so arrays need their exact type.
        bool readable = typeof(T) == typeof(object)
            || (stored is null
                ? typeof(T) == typeof(string)
                : stored.GetType() == typeof(T) || (stored is T && stored is not Array));

        value = readable ? Unsafe.As<object?, T>(ref stored) : default!;
        return readable;
    }

    /// <summary>Reads a stored value as <typeparamref name="T"/>, or throws <see cref="InvalidCastException"/>.</summary>
    public static T Convert<T>(object? stored, string columnName) where T : allows ref struct
        => TryConvert<T>(stored, out var value) ? value : throw Incompatible<T>(columnName, stored);

    /// <summary>The error for a column the row does not have.</summary>
    public static KeyNotFoundException MissingColumn(string columnName)
        => new($"Column '{columnName}' not found.");

    /// <summary>Reads one element of a column array. An exact type match on a common scalar or on a reference type does not box.</summary>
    internal static bool TryRead<T>(Array column, long index, out T value) where T : allows ref struct
    {
        if (typeof(T).IsValueType)
        {
            if (typeof(T) == typeof(float) && column.GetType() == typeof(float[]))
                return Exact(ref ((float[])column)[index], out value);
            if (typeof(T) == typeof(double) && column.GetType() == typeof(double[]))
                return Exact(ref ((double[])column)[index], out value);
            if (typeof(T) == typeof(int) && column.GetType() == typeof(int[]))
                return Exact(ref ((int[])column)[index], out value);
            if (typeof(T) == typeof(long) && column.GetType() == typeof(long[]))
                return Exact(ref ((long[])column)[index], out value);
            if (typeof(T) == typeof(uint) && column.GetType() == typeof(uint[]))
                return Exact(ref ((uint[])column)[index], out value);
            if (typeof(T) == typeof(bool) && column.GetType() == typeof(bool[]))
                return Exact(ref ((bool[])column)[index], out value);
        }
        else if (column is object?[] references)
        {
            return TryConvert(references[index], out value);
        }
        else if (typeof(T) == typeof(LateValue))
        {
            value = default!; // a column of plain numbers has none, so do not box one to find out
            return false;
        }

        return TryConvert(column.GetValue(index), out value);
    }

    /// <summary>The error for a value that cannot be read as <typeparamref name="T"/>.</summary>
    internal static InvalidCastException Incompatible<T>(string columnName, object? stored) where T : allows ref struct
        => new(stored is null
            ? $"Column '{columnName}' holds null, which cannot be read as {typeof(T).Name}."
            : $"Column '{columnName}' holds {Describe(stored)}, which cannot be read as {typeof(T).Name}.");

    private static string Describe(object stored)
        => stored.GetType().IsPrimitive || stored is decimal
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"the {stored.GetType().Name} {stored}")
            : $"a {stored.GetType().Name}";

    private static bool TryConvertNumber<T>(object stored, out T value) where T : allows ref struct
    {
        if (typeof(T) == typeof(float)) return Result(TryToSingle(stored, out var v), v, out value);
        if (typeof(T) == typeof(double)) return Result(TryToDouble(stored, out var v), v, out value);
        if (typeof(T) == typeof(int)) return Result(TryToInteger<int>(stored, out var v), v, out value);
        if (typeof(T) == typeof(long)) return Result(TryToInteger<long>(stored, out var v), v, out value);
        if (typeof(T) == typeof(uint)) return Result(TryToInteger<uint>(stored, out var v), v, out value);
        if (typeof(T) == typeof(ulong)) return Result(TryToInteger<ulong>(stored, out var v), v, out value);
        if (typeof(T) == typeof(short)) return Result(TryToInteger<short>(stored, out var v), v, out value);
        if (typeof(T) == typeof(ushort)) return Result(TryToInteger<ushort>(stored, out var v), v, out value);
        if (typeof(T) == typeof(byte)) return Result(TryToInteger<byte>(stored, out var v), v, out value);
        if (typeof(T) == typeof(sbyte)) return Result(TryToInteger<sbyte>(stored, out var v), v, out value);

        value = default!;
        return false;
    }

    private static bool TryToSingle(object stored, out float value)
    {
        switch (stored)
        {
            case double d:
                value = (float)d;
                return !float.IsInfinity(value) || double.IsInfinity(d);
            case int i: value = i; return true;
            case long l: value = l; return true;
            case uint u: value = u; return true;
            case ulong u: value = u; return true;
            case short s: value = s; return true;
            case ushort u: value = u; return true;
            case byte b: value = b; return true;
            case sbyte s: value = s; return true;
            case decimal m: value = (float)m; return true;
            case bool b: value = b ? 1 : 0; return true;
            default: value = 0; return false;
        }
    }

    private static bool TryToDouble(object stored, out double value)
    {
        switch (stored)
        {
            case float f: value = f; return true;
            case int i: value = i; return true;
            case long l: value = l; return true;
            case uint u: value = u; return true;
            case ulong u: value = u; return true;
            case short s: value = s; return true;
            case ushort u: value = u; return true;
            case byte b: value = b; return true;
            case sbyte s: value = s; return true;
            case decimal m: value = (double)m; return true;
            case bool b: value = b ? 1 : 0; return true;
            default: value = 0; return false;
        }
    }

    private static bool TryToInteger<TInteger>(object stored, out TInteger value)
        where TInteger : struct, IBinaryInteger<TInteger>, IMinMaxValue<TInteger>
    {
        const double beyondEveryInteger = 18446744073709551616.0; // 2^64

        // Int128 holds every value of every type in the table.
        Int128 whole;
        switch (stored)
        {
            case float f when float.IsInteger(f) && MathF.Abs(f) < beyondEveryInteger: whole = (Int128)f; break;
            case double d when double.IsInteger(d) && Math.Abs(d) < beyondEveryInteger: whole = (Int128)d; break;
            case decimal m when decimal.IsInteger(m): whole = (Int128)m; break;
            case int i: whole = i; break;
            case long l: whole = l; break;
            case uint u: whole = u; break;
            case ulong u: whole = u; break;
            case short s: whole = s; break;
            case ushort u: whole = u; break;
            case byte b: whole = b; break;
            case sbyte s: whole = s; break;
            case bool b: whole = b ? 1 : 0; break;
            default: value = default; return false;
        }

        if (whole < Int128.CreateTruncating(TInteger.MinValue) || whole > Int128.CreateTruncating(TInteger.MaxValue))
        {
            value = default;
            return false;
        }

        value = TInteger.CreateTruncating(whole);
        return true;
    }

    // Both helpers are called only where typeof(T) == typeof(TActual) has been checked.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Exact<TActual, T>(ref TActual element, out T value) where T : allows ref struct
    {
        value = Unsafe.As<TActual, T>(ref element);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Result<TActual, T>(bool converted, TActual number, out T value) where T : allows ref struct
    {
        value = converted ? Unsafe.As<TActual, T>(ref number) : default!;
        return converted;
    }

    /// <summary>Has its field where a boxed value has its data.</summary>
    private sealed class Box
    {
        public byte FirstByte;
    }
}
