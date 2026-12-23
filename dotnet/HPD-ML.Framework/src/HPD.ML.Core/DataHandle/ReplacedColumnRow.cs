namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>A row with one column added or replaced. The value may be a <see cref="LateValue"/>.</summary>
internal sealed class ReplacedColumnRow(IRow inner, ISchema schema, string column, object value) : IRow
{
    public ISchema Schema => schema;

    public T GetValue<T>(string columnName) where T : allows ref struct
        => columnName == column ? RowValue.Convert<T>(value, columnName) : inner.GetValue<T>(columnName);

    public bool TryGetValue<T>(string columnName, out T result) where T : allows ref struct
        => columnName == column ? RowValue.TryConvert(value, out result) : inner.TryGetValue(columnName, out result);
}
