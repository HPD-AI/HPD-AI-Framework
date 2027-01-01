namespace HPD.ML.Abstractions;

/// <summary>
/// A pure function DataHandle -> DataHandle with a schema signature. Several threads may apply one transform, and read
/// what it gave, at once; what differs from call to call belongs to the reader.
/// </summary>
public interface ITransform
{
    /// <summary>Compute output schema without touching data.</summary>
    DataSchema GetOutputSchema(DataSchema inputSchema);

    /// <summary>Apply this transform, producing a new (typically lazy) DataHandle.</summary>
    IDataHandle Apply(IDataHandle input);

    TransformProperties Properties { get; }
}
