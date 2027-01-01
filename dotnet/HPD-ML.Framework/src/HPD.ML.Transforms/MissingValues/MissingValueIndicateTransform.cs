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

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => inputSchema.With(Output);

    private DataField Output => new(_indicatorColumnName, DataType.Bool);

    public IDataHandle Apply(IDataHandle input)
        => input.Compute([Output], [_columnName], batch =>
        {
            var column = batch[_columnName];
            var missing = new bool[batch.Rows];
            for (int row = 0; row < missing.Length; row++)
                missing[row] = ColumnSteps.IsMissing(column, row);
            return [ColumnData.From<bool>(missing)];
        });
}
