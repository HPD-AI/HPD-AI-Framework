using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Routes run-configuration JSON through the provider composition, as the server's HTTP options do.</summary>
internal sealed class RemoteRunConfigJsonConverter(ProviderComposition composition) : JsonConverter<AgentRunConfig>
{
    public override AgentRunConfig? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return HpdAgentConfigSerializer.DeserializeRunConfig(document.RootElement.GetRawText(), composition);
    }

    public override void Write(Utf8JsonWriter writer, AgentRunConfig value, JsonSerializerOptions options)
    {
        using var document = JsonDocument.Parse(HpdAgentConfigSerializer.Serialize(value, composition));
        document.RootElement.WriteTo(writer);
    }
}
