using System.Text.Json.Serialization;
using HPD.Base;

namespace HPD.Agent.Workflows.HpdBase;

/// <summary>A queued run and who is running it, or what an idempotency key was used for.</summary>
[BaseCollection(
    "hpd.agent.workflow-jobs",
    typeof(HpdWorkflowStoreJsonContext),
    Name = "HPD Agent workflow jobs")]
public sealed partial record HpdBaseWorkflowJob
{
    [BaseField(
        "workflow-job-id",
        Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required,
        Nullability = BaseFieldNullability.NonNullable,
        MinimumUtf8Bytes = 1,
        MaximumUtf8Bytes = 600)]
    public required string JobId { get; init; }

    /// <summary><c>waiting</c>, <c>cancelled</c>, or <c>key</c> for an idempotency key's record.</summary>
    [BaseField("workflow-job-state")]
    public required string State { get; init; }

    [BaseField("workflow-job-run")]
    public required string Run { get; init; }

    [BaseField("workflow-job-due-at")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset DueAt { get; init; }

    [BaseField("workflow-job-claimed-by")]
    public required string ClaimedBy { get; init; }

    [BaseField("workflow-job-claimed-until")]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public required DateTimeOffset ClaimedUntil { get; init; }
}
