namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Adds a boolean indicator column that is true where the source column is missing.
/// </summary>
public sealed class MissingValueIndicateTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string _indicatorColumnName;

    public string ColumnName => _columnName;
    public string IndicatorColumnName => _indicatorColumnName;

    public MissingValueIndicateTransform(string columnName, string? indicatorColumnName = null)
    {
        _columnName = columnName;
        _indicatorColumnName = indicatorColumnName ?? $"{columnName}_Missing";
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var columns = inputSchema.Columns.ToList();
        columns.Add(new Column(_indicatorColumnName, FieldType.Scalar<bool>()));
        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema), ComputedColumns.One(_indicatorColumnName, _columnName,
            row => MissingValueReplaceTransform.IsMissing(row.GetValue<object>(_columnName))));
}
