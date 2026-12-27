namespace HPD.ML.Abstractions;

/// <summary>A single row with typed column access.</summary>
/// <remarks>
/// Every implementation gives the same answer for the same stored value and requested type. The
/// stored value is the one <c>GetValue&lt;object&gt;</c> returns; its CLR type is the column's schema
/// type. Rows over text (CSV, JSON) first parse the text as that schema type.
/// <list type="table">
/// <listheader><term>Requested type</term><description>Stored values it can be read from</description></listheader>
/// <item><term>object</term><description>Any; the stored value itself.</description></item>
/// <item><term>The stored type</term><description>Itself. A base class or interface also works, except for arrays, which are read only as their exact type.</description></item>
/// <item><term>float, double</term><description>Any number, rounded to the nearest value; a finite number beyond the target's range is incompatible.</description></item>
/// <item><term>Integers (8 to 64 bits)</term><description>Any number that is whole and in range.</description></item>
/// <item><term>float, double, integers</term><description>bool, as 1 or 0. There is no conversion to bool: whether 0.4 or -1 means true is the caller's decision.</description></item>
/// <item><term>string</term><description>Only text. A null value is readable as string and object, and as nothing else.</description></item>
/// </list>
/// "Number" is float, double, decimal and the 8 to 64 bit integers. Everything else is incompatible,
/// including scalar to array, text to number, and any ref struct.
/// Implementations outside this repository should convert with <c>HPD.ML.Core.RowValue</c>.
/// </remarks>
public interface IRow
{
    ISchema Schema { get; }

    /// <summary>Reads a column as <typeparamref name="T"/>, converting only as the table above allows.</summary>
    /// <exception cref="KeyNotFoundException">The row has no such column.</exception>
    /// <exception cref="InvalidCastException">The value cannot be read as <typeparamref name="T"/>.</exception>
    T GetValue<T>(string columnName) where T : allows ref struct;

    /// <summary>
    /// Like <see cref="GetValue{T}"/>, but returns false where that would throw.
    /// </summary>
    bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct;
}
