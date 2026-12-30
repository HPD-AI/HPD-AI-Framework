namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Maps string/value columns to integer keys.
/// The inverse of KeyToValueTransform.
/// </summary>
public sealed class ValueToKeyTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly IReadOnlyDictionary<string, int> _mapping;

    public string ColumnName => _columnName;
    public string? OutputColumnName => _outputColumnName;
    public IReadOnlyDictionary<string, int> Mapping => _mapping;

    public ValueToKeyTransform(
        string columnName,
        IReadOnlyDictionary<string, int> mapping,
        string? outputColumnName = null)
    {
        _columnName = columnName;
        _outputColumnName = outputColumnName;
        _mapping = Owned.Copy(mapping);
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName) { Values = [.. _mapping.OrderBy(k => k.Value).Select(k => k.Key)] }];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var outName = _outputColumnName ?? _columnName;
        var columns = inputSchema.Columns.Select(c =>
            c.Name == _columnName && outName == _columnName
                ? new Column(outName, FieldType.Scalar<int>(), c.Annotations)
                : c).ToList();

        if (outName != _columnName)
            columns.Add(new Column(outName, FieldType.Scalar<int>()));

        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema), ComputedColumns.One(_outputColumnName ?? _columnName, _columnName,
            row => _mapping.TryGetValue(row.GetValue<object>(_columnName)?.ToString() ?? "", out int key) ? key : -1));
}
