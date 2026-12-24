namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Row backed by columnar arrays at a specific row index.
/// </summary>
public sealed class Row : IRow
{
    private readonly Dictionary<string, Array> _columns;
    private long _rowIndex;

    public Row(ISchema schema, Dictionary<string, Array> columns, long rowIndex)
    {
        Schema = schema;
        _columns = columns;
        _rowIndex = rowIndex;
    }

    public ISchema Schema { get; }

    /// <summary>Makes it another row. Only for code that lets nobody keep it.</summary>
    internal void MoveTo(long rowIndex) => _rowIndex = rowIndex;

    public T GetValue<T>(string columnName) where T : allows ref struct
    {
        if (!_columns.TryGetValue(columnName, out var column))
            throw RowValue.MissingColumn(columnName);
        return RowValue.TryRead<T>(column, _rowIndex, out var value)
            ? value
            : throw RowValue.Incompatible<T>(columnName, column.GetValue(_rowIndex));
    }

    public bool TryGetValue<T>(string columnName, out T value) where T : allows ref struct
    {
        if (_columns.TryGetValue(columnName, out var column))
            return RowValue.TryRead(column, _rowIndex, out value);
        value = default!;
        return false;
    }
}
