namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A step of your own over batches. Escape hatch for one-off transformations; not serializable.
/// </summary>
/// <param name="map">
/// Gives, for a batch, a new batch of as many rows with the columns of the output schema. The batch given stays the
/// caller's: take <see cref="ColumnData.Retain"/> of a column to pass it on. Several threads may call it at once.
/// </param>
/// <param name="schemaMapper">The output schema for an input schema.</param>
public sealed class LambdaTransform(
    Func<ColumnBatch, ColumnBatch> map, Func<DataSchema, DataSchema> schemaMapper) : ITransform
{
    public TransformProperties Properties => new() { PreservesRowCount = true };

    public DataSchema GetOutputSchema(DataSchema inputSchema) => schemaMapper(inputSchema);

    public IDataHandle Apply(IDataHandle input) => new MapNode(input, GetOutputSchema(input.Schema), map);
}
