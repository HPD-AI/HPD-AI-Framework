namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Copies a column under a new name. Useful for preserving original values
/// before a destructive transform.
/// </summary>
public sealed class ColumnCopyTransform : ITransform, IRequiresColumns
{
    private readonly string _sourceName;
    private readonly string _destinationName;

    public string SourceName => _sourceName;
    public string DestinationName => _destinationName;

    public ColumnCopyTransform(string sourceName, string destinationName)
    {
        _sourceName = sourceName;
        _destinationName = destinationName;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_sourceName)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var sourceCol = inputSchema.FindByName(_sourceName)
            ?? throw new InvalidOperationException($"Column '{_sourceName}' not found.");

        var newCol = new Column(_destinationName, sourceCol.Type, sourceCol.Annotations);
        var columns = inputSchema.Columns.Append(newCol).ToList();
        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            renamed: new Dictionary<string, string> { [_destinationName] = _sourceName });
}
