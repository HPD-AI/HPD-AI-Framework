namespace HPD.ML.Serialization.Zip;

using System.Diagnostics.CodeAnalysis;

/// <summary>Codecs for one kind of component, found by runtime type on save and by id on load.</summary>
internal sealed class CodecRegistry<TBase>(string kind, string registerMethod) where TBase : class
{
    internal sealed record Entry(
        string TypeId,
        int Version,
        Type Type,
        Action<TBase, ModelWriter> Write,
        Func<ModelReader, TBase> Read);

    private readonly Dictionary<string, Entry> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, Entry> _byType = [];

    public string Kind => kind;

    public IReadOnlyCollection<Entry> Entries => _byId.Values;

    public void Register<T>(IModelCodec<T> codec) where T : class, TBase
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentException.ThrowIfNullOrWhiteSpace(codec.TypeId);

        if (_byId.TryGetValue(codec.TypeId, out var sameId))
            throw new InvalidOperationException(
                $"A {kind} codec with id '{codec.TypeId}' is already registered, for '{sameId.Type}'.");
        if (_byType.TryGetValue(typeof(T), out var sameType))
            throw new InvalidOperationException(
                $"A {kind} codec for '{typeof(T)}' is already registered, with id '{sameType.TypeId}'.");

        var entry = new Entry(
            codec.TypeId, codec.Version, typeof(T),
            (value, writer) => codec.Write((T)value, writer),
            codec.Read);
        _byId.Add(entry.TypeId, entry);
        _byType.Add(entry.Type, entry);
    }

    public bool TryGet(string typeId, [NotNullWhen(true)] out Entry? entry) => _byId.TryGetValue(typeId, out entry);

    public Entry GetFor(TBase value)
        => _byType.TryGetValue(value.GetType(), out var entry)
            ? entry
            : throw new InvalidOperationException(value is Core.LambdaTransform
                ? $"Cannot save '{value.GetType()}': it runs arbitrary delegates, which cannot be stored. " +
                  "Replace it with a transform type that has a codec."
                : $"Cannot save '{value.GetType()}': no {kind} codec is registered for it. " +
                  $"Register one with {nameof(ZipSerializer)}.{registerMethod}.");

    public string MissingIdMessage(string typeId)
        => PackageCodecs.PackageOf(typeId) is { } package
            ? $"This model has a step ('{typeId}') from the package {package}, which this program does not have. " +
              $"Add it with: dotnet add package {package}"
            : $"The archive needs the {kind} codec '{typeId}', which is not registered. " +
           $"Register it with {nameof(ZipSerializer)}.{registerMethod} before loading.";
}
