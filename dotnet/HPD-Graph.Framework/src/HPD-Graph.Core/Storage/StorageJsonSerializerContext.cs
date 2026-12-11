using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Execution;

namespace HPD.Graph.Core.Storage;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Default,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(HashSet<string>))]
internal partial class StorageJsonSerializerContext : JsonSerializerContext
{
}

