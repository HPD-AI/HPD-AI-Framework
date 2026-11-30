using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Workflows.AspNetCore.EndpointMapping;

namespace HPD.Agent.Workflows.AspNetCore.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(MultiAgentWorkflowListResponse))]
[JsonSerializable(typeof(MultiAgentWorkflowSummaryDto))]
[JsonSerializable(typeof(List<MultiAgentWorkflowSummaryDto>))]
[JsonSerializable(typeof(MultiAgentRunRequest))]
[JsonSerializable(typeof(MultiAgentRunAcceptedResult))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(JsonElement))]
internal partial class HPDMultiAgentAspNetCoreJsonSerializerContext : JsonSerializerContext
{
}
