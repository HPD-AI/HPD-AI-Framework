namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Sequential composition of transforms. Produced by TransformComposer.Compose().
/// Schema propagation runs eagerly; data transformation runs lazily.
/// </summary>
public sealed class ComposedTransform : ITransform
{
    private readonly ITransform[] _transforms;

    /// <summary>The child transforms in pipeline order.</summary>
    public IReadOnlyList<ITransform> Transforms => _transforms;

    public ComposedTransform(ITransform[] transforms)
    {
        _transforms = transforms;
        Properties = new TransformProperties
        {
            IsStateful = transforms.Any(t => t.Properties.IsStateful),
            RequiresOrdering = transforms.Any(t => t.Properties.RequiresOrdering),
            PreservesRowCount = transforms.All(t => t.Properties.PreservesRowCount),
            RowsIndependent = transforms.All(t => t.Properties.RowsIndependent),
            DevicePreference = transforms
                .Select(t => t.Properties.DevicePreference)
                .LastOrDefault(d => d is not null),
            Resources = Combine(transforms.Select(t => t.Properties.Resources).OfType<ResourceRequirements>().ToArray()),
        };
    }

    /// <summary>All steps are in memory together, and the strictest one limits the parallelism.</summary>
    private static ResourceRequirements? Combine(ResourceRequirements[] steps)
        => steps.Length == 0 ? null : new ResourceRequirements(
            steps.Any(r => r.EstimatedMemoryBytes is not null) ? steps.Sum(r => r.EstimatedMemoryBytes) : null,
            steps.Min(r => r.MaxDegreeOfParallelism));

    public TransformProperties Properties { get; }

    public DataSchema GetOutputSchema(DataSchema inputSchema)
    {
        var schema = inputSchema;
        foreach (var t in _transforms)
            schema = t.GetOutputSchema(schema);
        return schema;
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var data = input;
        foreach (var t in _transforms)
            data = t.Apply(data);
        return data;
    }
}
