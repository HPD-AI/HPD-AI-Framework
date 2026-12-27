using System.Text.Json;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Serialization;

namespace HPD.Graph.Base;

/// <summary>
/// The text a record keeps values as, with their types. A value that would not be read back as what it was is refused.
/// </summary>
internal static class StoredValue
{
    internal static string ToJson(IReadOnlyDictionary<string, object> values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            TypedValue.Write(writer, values as Dictionary<string, object> ?? values.ToDictionary(), exactOnly: true);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static Dictionary<string, object> FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return (Dictionary<string, object>)TypedValue.Read(document.RootElement)!;
    }

    /// <summary>Artifact versions by artifact, as pairs: a key has parts of its own.</summary>
    internal static string ToJson(IReadOnlyDictionary<ArtifactKey, string> versions) => ToJson(
        new Dictionary<string, object>
        {
            ["versions"] = versions.Select(pair => (object)new Dictionary<string, object>
            {
                ["path"] = pair.Key.Path.ToArray(),
                ["partition"] = pair.Key.Partition?.Dimensions.ToArray()!,
                ["version"] = pair.Value,
            }).ToList(),
        });

    internal static Dictionary<ArtifactKey, string> ToVersions(string json) =>
        ((List<object>)FromJson(json)["versions"]).Cast<Dictionary<string, object>>().ToDictionary(
            pair => new ArtifactKey
            {
                Path = (string[])pair["path"],
                Partition = pair["partition"] is string[] dimensions ? new PartitionKey { Dimensions = dimensions } : null,
            },
            pair => (string)pair["version"]);
}
