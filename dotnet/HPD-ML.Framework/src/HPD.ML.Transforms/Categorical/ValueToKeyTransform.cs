namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Maps string/value columns to integer keys. An unknown value gives -1, and a missing one stays missing.
/// The inverse of KeyToValueTransform.
/// </summary>
public sealed class ValueToKeyTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly Dictionary<string, int> _mapping;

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

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => ColumnSteps.OutputSchema(inputSchema, _columnName, _outputColumnName, DataType.Int32);

    public IDataHandle Apply(IDataHandle input)
        => ColumnSteps.Apply(input, this.OutputSchemaFor(input.Schema), _columnName, _outputColumnName, batch =>
        {
            var column = batch[_columnName];
            using var keys = new ColumnWriter<int>(capacity: batch.Rows);
            for (int row = 0; row < batch.Rows; row++)
                if (column.IsMissing(row))
                    keys.AppendMissing();
                else
                    keys.Append(ColumnSteps.Key(_mapping, column, row));
            return keys.Finish();
        });
}
