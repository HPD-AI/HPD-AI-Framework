namespace HPD.ML.Serialization.Zip;

using HPD.ML.Abstractions;

using System.Text.Json.Serialization;

/// <summary>
/// manifest.json. Each component is one saved transform or parameters object, stored as
/// components/{index}.bin. A component refers to others by index, and only to earlier ones.
/// </summary>
internal sealed class Manifest
{
    public string? FormatId { get; init; }
    public int FormatVersion { get; init; }
    public DateTime SavedAtUtc { get; init; }

    /// <summary>Index of the model's transform, or null if it was not saved.</summary>
    public int? Transform { get; init; }

    /// <summary>Index of the model's learned parameters, or null if they were not saved.</summary>
    public int? Parameters { get; init; }

    public List<ManifestComponent?>? Components { get; init; }

    /// <summary>What the model takes and gives. Every archive that loads as a model has it.</summary>
    public List<ManifestOperation>? Operations { get; init; }

    /// <summary>What the training data looked like, if the model keeps it.</summary>
    public List<ManifestSummary>? Reference { get; init; }

    /// <summary>The model that this one continued from.</summary>
    public ModelOrigin? Origin { get; init; }

    public static string EntryName(int index) => $"components/{index}.bin";
}

/// <summary>The part of the manifest that every format version shares. Read first.</summary>
internal sealed class ManifestOperation
{
    public string? Name { get; init; }
    public List<ManifestColumn>? Inputs { get; init; }
    public List<ManifestColumn>? Outputs { get; init; }
    public List<ManifestSetting>? Settings { get; init; }
    public bool Stateful { get; init; }
    public List<ManifestDetail>? Details { get; init; }
}

internal sealed class ManifestDetail
{
    public string? Column { get; init; }
    public string? Kind { get; init; }
    public List<string>? Values { get; init; }
}

internal sealed class ManifestSummary
{
    public string? Column { get; init; }
    public bool Output { get; init; }
    public long Rows { get; init; }
    public double Missing { get; init; }
    public string? Of { get; init; }
    public List<double>? Edges { get; init; }
    public List<string>? Values { get; init; }
    public List<double>? Shares { get; init; }
}

internal sealed class ManifestSetting
{
    public string? Name { get; init; }
    public string? Type { get; init; }
    public string? Default { get; init; }
    public int? Min { get; init; }
    public int? Max { get; init; }
}

internal sealed class ManifestColumn
{
    public string? Name { get; init; }

    /// <summary>The name of the type of a value, or of an element where it holds several.</summary>
    public string? Type { get; init; }

    public bool Array { get; init; }
    public bool Vector { get; init; }
    public List<int>? Dimensions { get; init; }
}

internal sealed class ManifestHeader
{
    public string? FormatId { get; init; }
    public int FormatVersion { get; init; }
}

internal sealed class ManifestComponent
{
    /// <summary>"transform" or "parameters": the registry that holds the codec.</summary>
    public string? Kind { get; init; }

    /// <summary>The codec's stable id.</summary>
    public string? TypeId { get; init; }

    /// <summary>The codec's version.</summary>
    public int Version { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Manifest))]
[JsonSerializable(typeof(ManifestHeader))]
internal partial class ManifestJsonContext : JsonSerializerContext;
