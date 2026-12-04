using System.Text.Json.Serialization;
using HPD.Base;

namespace HPD.Agent.Workflows.HpdBase;

[BaseCollection(
    "hpd.agent.workflows",
    typeof(HpdWorkflowStoreJsonContext),
    Name = "HPD Agent workflows")]
public sealed partial record HpdBaseWorkflowDefinition
{
    [BaseField(
        "workflow-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string WorkflowId { get; init; }

    [BaseField("workflow-version")]
    public required string Version { get; init; }

    [BaseField("workflow-payload")]
    public required string Payload { get; init; }

    [BaseField("workflow-updated-at")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset UpdatedAt { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(HpdBaseWorkflowDefinition))]
[JsonSerializable(typeof(HpdBaseWorkflowRun))]
[JsonSerializable(typeof(HpdBaseWorkflowJob))]
[JsonSerializable(typeof(QueuedWorkflowRun))]
[JsonSerializable(typeof(HPD.Graph.Abstractions.Storage.GraphExecutionRecord))]
internal sealed partial class HpdWorkflowStoreJsonContext : JsonSerializerContext;
