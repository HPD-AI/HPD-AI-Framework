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

    public DataSchema GetOutputSchema(DataSchema inputSchema)
    {
        var source = inputSchema.Find(_sourceName)
            ?? throw new InvalidOperationException($"Column '{_sourceName}' not found.");
        return new([.. inputSchema.Fields, source with { Name = _destinationName }]) { Level = inputSchema.Level };
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var schema = this.OutputSchemaFor(input.Schema);
        return new SelectNode(input, schema, [.. Enumerable.Range(0, input.Schema.Count), input.Schema.IndexOf(_sourceName)]);
    }
}
