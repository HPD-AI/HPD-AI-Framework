namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Maps integer keys back to original string values.
/// The inverse of ValueToKeyTransform.
/// </summary>
public sealed class KeyToValueTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly IReadOnlyList<string> _keyValues;

    public string ColumnName => _columnName;
    public string? OutputColumnName => _outputColumnName;
    public IReadOnlyList<string> KeyValues => _keyValues;

    public KeyToValueTransform(
        string columnName,
        IReadOnlyList<string> keyValues,
        string? outputColumnName = null)
    {
        _columnName = columnName;
        _outputColumnName = outputColumnName;
        _keyValues = [.. keyValues];
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Number)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var outName = _outputColumnName ?? _columnName;
        var columns = inputSchema.Columns.Select(c =>
            c.Name == _columnName && outName == _columnName
                ? new Column(outName, FieldType.Scalar<string>(), c.Annotations)
                : c).ToList();

        if (outName != _columnName)
            columns.Add(new Column(outName, FieldType.Scalar<string>()));

        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema), ComputedColumns.One(_outputColumnName ?? _columnName, _columnName, row =>
        {
            int key = row.GetValue<int>(_columnName);
            return key >= 0 && key < _keyValues.Count ? _keyValues[key] : "";
        }));
}
