namespace HPD.ML.Serialization.Zip;

using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Saves and loads IModel as ZIP archives. HPD.ML's own transforms and learned parameters work as they are;
/// register a codec for each type of your own.
/// </summary>
public sealed class ZipSerializer : ISerializer
{
    internal CodecRegistry<ITransform> Transforms { get; } = new("transform", nameof(RegisterTransformCodec));
    internal CodecRegistry<ILearnedParameters> Parameters { get; } = new("parameters", nameof(RegisterParameterCodec));

    public ZipSerializer()
    {
        CoreCodecs.Register(this);
        TransformsCodecs.Register(this);
        LinearCodecs.Register(this);
        MulticlassCodecs.Register(this);
        ClusteringCodecs.Register(this);
        AnomalyDetectionCodecs.Register(this);
        RecommendationCodecs.Register(this);
        TimeSeriesCodecs.Register(this);
        NeuralNetworkCodecs.Register(this);
        LightGbmCodecs.Register(this);
        PackageCodecs.Register(this);
    }

    /// <summary>Registers a codec for a transform type. Throws if its id or type already has one.</summary>
    public void RegisterTransformCodec<T>(IModelCodec<T> codec) where T : class, ITransform
        => Transforms.Register(codec);

    /// <summary>Registers a codec for a learned parameters type. Throws if its id or type already has one.</summary>
    public void RegisterParameterCodec<T>(IModelCodec<T> codec) where T : class, ILearnedParameters
        => Parameters.Register(codec);

    public void Save(SaveRequest request)
    {
        CheckFormat(request.Format);
        if (!request.Format.SupportsContent(request.Content))
            throw new ArgumentException(
                $"Format '{request.Format.FormatId}' cannot save content '{request.Content}'.", nameof(request));

        // Everything is encoded in memory first, so that a failure leaves the destination untouched.
        var components = new ArchiveWriter(Transforms, Parameters);
        int? transform = request.Content.HasFlag(SaveContent.PipelineTopology)
            ? components.Add(request.Model.Transform) : null;
        int? parameters = request.Content.HasFlag(SaveContent.LearnedParameters)
            ? components.Add(request.Model.Parameters) : null;

        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var stream = archive.CreateEntry("manifest.json").Open())
                JsonSerializer.Serialize(stream, new Manifest
                {
                    FormatId = ZipFormat.Id,
                    FormatVersion = ZipFormat.Version,
                    SavedAtUtc = DateTime.UtcNow,
                    Transform = transform,
                    Parameters = parameters,
                    Components = components.Components,
                    Operations = transform is null || parameters is null ? null : ManifestContract.Write(request.Model.Contract),
                    Reference = transform is null || parameters is null ? null : ManifestContract.WriteReference(request.Model.Contract),
                    Origin = transform is null || parameters is null ? null : request.Model.Contract?.Origin
                }, ManifestJsonContext.Default.Manifest);

            for (int i = 0; i < components.Payloads.Count; i++)
            {
                using var stream = archive.CreateEntry(Manifest.EntryName(i)).Open();
                components.Payloads[i].WriteTo(stream);
            }
        }

        request.Destination.Write(zipStream.GetBuffer().AsSpan(0, (int)zipStream.Length));
    }

    public IModel Load(LoadRequest request)
        => Read<IModel>(request, archive => new Model(
            RootTransform(archive), RootParameters(archive), ManifestContract.Read(archive.Manifest.Operations, archive.Manifest.Reference) with { Origin = archive.Manifest.Origin }));

    public ITransform LoadTransform(LoadRequest request) => Read(request, RootTransform);

    public ILearnedParameters LoadParameters(LoadRequest request) => Read(request, RootParameters);

    private T Read<T>(LoadRequest request, Func<ArchiveReader, T> read)
    {
        CheckFormat(request.Format);
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(new MemoryStream(request.Source.ToArray()), ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException($"The data is not a ZIP archive: {ex.Message}", ex);
        }

        using (archive)
            return read(new ArchiveReader(archive, Transforms, Parameters));
    }

    private static ITransform RootTransform(ArchiveReader archive)
        => archive.ReadTransform(archive.Manifest.Transform ?? throw new InvalidOperationException(
            $"The archive was saved without the model's transform, so it cannot predict. " +
            $"Save it with {nameof(SaveContent)}.{nameof(SaveContent.All)}, or read what it holds with {nameof(LoadParameters)}."));

    private static ILearnedParameters RootParameters(ArchiveReader archive)
        => archive.ReadParameters(archive.Manifest.Parameters ?? throw new InvalidOperationException(
            $"The archive was saved without the model's learned parameters. " +
            $"Save it with {nameof(SaveContent)}.{nameof(SaveContent.All)}, or read what it holds with {nameof(LoadTransform)}."));

    private static void CheckFormat(ISerializationFormat format)
    {
        if (format.FormatId != ZipFormat.Id)
            throw new ArgumentException(
                $"{nameof(ZipSerializer)} handles format '{ZipFormat.Id}', not '{format.FormatId}'.", nameof(format));
    }
}
