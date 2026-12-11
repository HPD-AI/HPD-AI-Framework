using System.Text.Json.Serialization;

namespace HPD.Agent.Providers.TypeSafe;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(TypeSafeProviderConfig))]
internal partial class TypeSafeJsonContext : JsonSerializerContext
{
}
