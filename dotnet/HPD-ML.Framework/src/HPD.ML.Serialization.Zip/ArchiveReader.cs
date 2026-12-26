namespace HPD.ML.Serialization.Zip;

using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.ML.Abstractions;

/// <summary>Reads a validated manifest, then only the components that are asked for.</summary>
internal sealed class ArchiveReader
{
    private const string ManifestName = "manifest.json";

    private readonly CodecRegistry<ITransform> _transforms;
    private readonly CodecRegistry<ILearnedParameters> _parameters;
    private readonly ZipArchive _archive;
    private readonly List<ManifestComponent?> _components;
    private readonly object?[] _values;

    public Manifest Manifest { get; }

    public ArchiveReader(
        ZipArchive archive,
        CodecRegistry<ITransform> transforms,
        CodecRegistry<ILearnedParameters> parameters)
    {
        _archive = archive;
        _transforms = transforms;
        _parameters = parameters;

        byte[] json = ReadEntry(ManifestName);
        var header = Parse(json, ManifestJsonContext.Default.ManifestHeader);
        if (header.FormatId != ZipFormat.Id || header.FormatVersion != ZipFormat.Version)
            throw new InvalidOperationException(
                $"Unsupported format '{header.FormatId}' version {header.FormatVersion}. " +
                $"Expected '{ZipFormat.Id}' version {ZipFormat.Version}.");

        Manifest = Parse(json, ManifestJsonContext.Default.Manifest);
        _components = Manifest.Components
            ?? throw new InvalidOperationException($"{ManifestName} is malformed: it lists no components.");
        _values = new object?[_components.Count];
    }

    public ITransform ReadTransform(int index) => Read(_transforms, index);

    public ILearnedParameters ReadParameters(int index) => Read(_parameters, index);

    private TBase Read<TBase>(CodecRegistry<TBase> registry, int index) where TBase : class
    {
        if (index < 0 || index >= _components.Count)
            throw new InvalidOperationException($"{ManifestName} is malformed: there is no component {index}.");
        if (_components[index] is not { TypeId: { } typeId } component || component.Kind != registry.Kind)
            throw new InvalidOperationException(
                $"{ManifestName} is malformed: component {index} does not describe a {registry.Kind} component.");

        if (_values[index] is { } value)
            return (TBase)value;

        if (!registry.TryGet(typeId, out var codec))
            throw new InvalidOperationException(registry.MissingIdMessage(typeId));
        if (codec.Version != component.Version)
            throw new InvalidOperationException(
                $"The archive holds version {component.Version} of '{typeId}', but the registered codec reads version {codec.Version}.");

        string entryName = Manifest.EntryName(index);
        using var reader = new ModelReader(this, index, ReadEntry(entryName));
        try
        {
            var result = codec.Read(reader);
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("There is unread data at the end.");
            _values[index] = result;
            return result;
        }
        catch (Exception ex) when (ex is not InvalidOperationException) // those already say what is wrong
        {
            throw new InvalidOperationException($"{entryName} ('{typeId}') is malformed: {ex.Message}", ex);
        }
    }

    private byte[] ReadEntry(string name)
    {
        var entry = _archive.GetEntry(name)
            ?? throw new InvalidOperationException($"The archive is missing {name}.");
        try
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException($"{name} is malformed: {ex.Message}", ex);
        }
    }

    private static T Parse<T>(byte[] json, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(json, type)
                ?? throw new InvalidOperationException($"{ManifestName} is malformed: it is null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{ManifestName} is malformed: {ex.Message}", ex);
        }
    }
}
