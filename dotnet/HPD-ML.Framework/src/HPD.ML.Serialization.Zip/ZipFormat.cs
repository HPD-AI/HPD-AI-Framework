namespace HPD.ML.Serialization.Zip;

using HPD.ML.Abstractions;

/// <summary>
/// ZIP archive serialization format.
/// </summary>
public sealed class ZipFormat : ISerializationFormat
{
    internal const string Id = "hpd-ml-zip";
    internal const int Version = 2;

    public string FormatId => Id;

    public bool SupportsContent(SaveContent content)
        => content != 0 && (content & ~SaveContent.All) == 0;
}
