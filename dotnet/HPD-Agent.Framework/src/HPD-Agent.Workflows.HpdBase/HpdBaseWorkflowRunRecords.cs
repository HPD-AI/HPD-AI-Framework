using System.Text.Json.Serialization;
using HPD.Base;

namespace HPD.Agent.Workflows.HpdBase;

/// <summary>An unfinished run, its latest checkpoint, and who is running it.</summary>
[BaseCollection(
    "hpd.agent.workflow-runs",
    typeof(HpdWorkflowStoreJsonContext),
    Name = "HPD Agent workflow runs")]
public sealed partial record HpdBaseWorkflowRun
{
    [BaseField(
        "workflow-run-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 512)]
    public required string RunId { get; init; }

    /// <summary>The serialized run, and null until one is saved.</summary>
    [BaseField("workflow-run-execution")]
    public required string Execution { get; init; }

    [BaseField("workflow-run-checkpoint")]
    public required string Checkpoint { get; init; }

    [BaseField("workflow-run-claimed-by")]
    public required string ClaimedBy { get; init; }

    [BaseField("workflow-run-claimed-until")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset ClaimedUntil { get; init; }
}
