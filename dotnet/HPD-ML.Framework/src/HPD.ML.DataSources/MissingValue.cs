namespace HPD.ML.DataSources;

using System.Runtime.CompilerServices;
using HPD.ML.Core;

/// <summary>
/// What to read where a file has no value: a blank CSV field, or a JSON property that is null or absent.
/// </summary>
public enum MissingValuePolicy
{
    /// <summary>Use default(T) for value types, null for nullable/string.</summary>
    DefaultValue,
    /// <summary>
    /// Use NaN for numbers. A column of whole numbers cannot hold NaN, so if a value is missing in the rows
    /// scanned, its type is inferred as double. A type you give yourself is kept: use float or double.
    /// Columns that are not numbers read as with <see cref="DefaultValue"/>.
    /// </summary>
    NaN,
    /// <summary>Throw on missing values.</summary>
    Error
}

/// <summary>The one way to read a missing value, for every file format.</summary>
internal static class MissingValue
{
    /// <summary>The type of a column, from the type its values need (null if it has none).</summary>
    public static Type ColumnType(MissingValuePolicy policy, Type? inferred, bool hasMissing)
        => policy == MissingValuePolicy.NaN && hasMissing && (inferred == typeof(int) || inferred == typeof(long))
            ? typeof(double)
            : inferred ?? typeof(string);

    /// <summary>Reads a missing value of a column of the given type. False if the policy or T does not allow it.</summary>
    public static bool TryRead<T>(MissingValuePolicy policy, Type type, out T value) where T : allows ref struct
    {
        value = default!;
        if (policy == MissingValuePolicy.Error)
            return false;

        bool useNaN = policy == MissingValuePolicy.NaN;
        object? missing =
            useNaN && type == typeof(float) ? float.NaN
            : useNaN && type == typeof(double) ? double.NaN
            : type.IsValueType ? Activator.CreateInstance(type)
            : null;
        if (!RowValue.TryConvert(missing, out value))
            return false;

        // An integer column cannot store NaN, but a caller that reads it as float can still be told.
        if (useNaN && typeof(T) == typeof(float)) { var nan = float.NaN; value = Unsafe.As<float, T>(ref nan); }
        if (useNaN && typeof(T) == typeof(double)) { var nan = double.NaN; value = Unsafe.As<double, T>(ref nan); }
        return true;
    }

    /// <summary>The error for a missing value that <see cref="TryRead"/> refused.</summary>
    public static Exception Unreadable<T>(MissingValuePolicy policy, string columnName) where T : allows ref struct
        => policy == MissingValuePolicy.Error
            ? new InvalidOperationException($"Missing value in column '{columnName}'.")
            : new InvalidCastException($"Column '{columnName}' has a missing value, which cannot be read as {typeof(T).Name}.");
}
