using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Source-generated metadata for the raw JSON the streaming routes answer, which is decoded by hand.</summary>
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class RemoteJsonContext : JsonSerializerContext
{
}
