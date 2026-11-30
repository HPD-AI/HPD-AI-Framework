using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Config;

namespace HPD.Graph.Abstractions.Serialization;

// The members of a GraphConfig as they are, without the document form. GraphConfigJsonConverter reads and writes
// through this, and nothing else should.
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Default,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(GraphConfig))]
[JsonSerializable(typeof(NodeConfig))]
[JsonSerializable(typeof(EdgeConfig))]
[JsonSerializable(typeof(StaticPartitionDefinition))]
[JsonSerializable(typeof(TimePartitionDefinition))]
[JsonSerializable(typeof(MultiPartitionDefinition))]
[JsonSerializable(typeof(JsonElement))]
internal partial class GraphConfigShapeContext : JsonSerializerContext;
