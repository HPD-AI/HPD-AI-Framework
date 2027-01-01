namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Maps integer keys back to original string values. A key that has none gives an empty text, and a missing key
/// stays missing. The inverse of ValueToKeyTransform.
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

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => ColumnSteps.OutputSchema(inputSchema, _columnName, _outputColumnName, DataType.Text);

    public IDataHandle Apply(IDataHandle input)
        => ColumnSteps.Apply(input, this.OutputSchemaFor(input.Schema), _columnName, _outputColumnName, batch =>
        {
            var keys = batch.ReadDoubles(_columnName, MissingNumbers.NaN);
            var column = batch[_columnName];
            using var values = new TextBuilder();
            for (int row = 0; row < keys.Length; row++)
                if (column.IsMissing(row))
                    values.AppendMissing();
                else
                    values.Append(keys[row] >= 0 && keys[row] < _keyValues.Count ? _keyValues[(int)keys[row]] : "");
            return values.Finish();
        });
}
