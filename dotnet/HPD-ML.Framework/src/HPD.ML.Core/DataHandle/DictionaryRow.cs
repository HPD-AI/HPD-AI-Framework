namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Simple IRow backed by a dictionary. Used by transforms to produce output rows.
/// </summary>
public sealed class DictionaryRow : IRow
{
    private readonly Dictionary<string, object> _values;

    public DictionaryRow(ISchema schema, Dictionary<string, object> values)
    {
        Schema = schema;
        _values = values;
    }

    public ISchema Schema { get; }

    public T GetValue<T>(string columnName) where T : allows ref struct
        => _values.TryGetValue(columnName, out var stored)
            ? RowValue.Convert<T>(stored, columnName)
            : throw RowValue.MissingColumn(columnName);

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
    {
        if (_values.TryGetValue(columnName, out var stored))
            return RowValue.TryConvert(stored, out value);
        value = default!;
        return false;
    }
}
