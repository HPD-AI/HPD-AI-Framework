namespace HPD.ML.Serialization.Zip;

using HPD.ML.Abstractions;

/// <summary>Collects a model's components in memory, each after the components it refers to.</summary>
internal sealed class ArchiveWriter(
    CodecRegistry<ITransform> transforms,
    CodecRegistry<ILearnedParameters> parameters)
{
    private readonly Dictionary<object, int> _transformIndexes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, int> _parameterIndexes = new(ReferenceEqualityComparer.Instance);

    public List<ManifestComponent?> Components { get; } = [];
    public List<MemoryStream> Payloads { get; } = [];

    public int Add(ITransform transform) => Add(transforms, _transformIndexes, transform);

    public int Add(ILearnedParameters value) => Add(parameters, _parameterIndexes, value);

    private int Add<TBase>(CodecRegistry<TBase> registry, Dictionary<object, int> indexes, TBase value)
        where TBase : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (indexes.TryGetValue(value, out int index))
            return index;

        var codec = registry.GetFor(value);
        var payload = new MemoryStream();
        using (var writer = new ModelWriter(this, payload))
            codec.Write(value, writer);

        index = Components.Count;
        Components.Add(new ManifestComponent { Kind = registry.Kind, TypeId = codec.TypeId, Version = codec.Version });
        Payloads.Add(payload);
        indexes.Add(value, index);
        return index;
    }
}
